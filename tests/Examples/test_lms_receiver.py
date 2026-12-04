import concurrent.futures
import importlib.util
import json
import os
import sys
import http.client
import ssl
import subprocess
import threading
import pathlib
import select
import secrets
import socket
import sqlite3
import tempfile
import unittest

PATH = pathlib.Path(__file__).resolve().parents[2] / 'examples/direct-integration/lms/receiver.py'
spec = importlib.util.spec_from_file_location('lms_receiver', PATH)
receiver = importlib.util.module_from_spec(spec)
spec.loader.exec_module(receiver)


def count_effects(store):
    with sqlite3.connect(store) as db:
        return db.execute('SELECT count(*) FROM effects').fetchone()[0]


class ReceiverStoreTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.store = pathlib.Path(self.tmp.name) / 'lms.sqlite'
        self.checkpoint = pathlib.Path(self.tmp.name) / 'checkpoint.sqlite'
        receiver.initialize(self.store, self.checkpoint)
        self.action = '11111111-1111-4111-8111-111111111111'
        self.body = b'{"email":"person@example.invalid","courseId":"course-1"}'

    def test_concurrent_repeated_action_has_one_effect(self):
        with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
            results = list(pool.map(lambda _: receiver.apply(self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body), range(16)))
        self.assertEqual(results, [200] * 16)
        self.assertEqual(count_effects(self.store), 1)

    def test_changed_body_conflicts_and_namespaces_are_isolated(self):
        args = (self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant')
        self.assertEqual(receiver.apply(*args, self.body), 200)
        self.assertEqual(receiver.apply(*args, self.body + b' '), 409)
        self.assertEqual(receiver.apply(self.store, self.checkpoint, 'tenant-b', self.action, 'POST', '/actions/grant', self.body), 200)
        self.assertEqual(count_effects(self.store), 2)

    def test_same_action_changed_method_or_path_conflicts(self):
        args = (self.store, self.checkpoint, 'tenant-a', self.action)
        self.assertEqual(receiver.apply(*args, 'POST', '/actions/grant', self.body), 200)
        self.assertEqual(receiver.apply(*args, 'PUT', '/actions/grant', self.body), 409)
        self.assertEqual(receiver.apply(*args, 'POST', '/actions/other', self.body), 409)
        with sqlite3.connect(self.store) as db:
            self.assertEqual(db.execute('SELECT count(*) FROM effects').fetchone()[0], 1)
            self.assertEqual(db.execute('SELECT count(*) FROM dedup').fetchone()[0], 1)

    def test_dedup_survives_restart_without_automatic_purge(self):
        args = (self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body)
        self.assertEqual(receiver.apply(*args), 200)
        script = """import importlib.util,sys
s=importlib.util.spec_from_file_location('receiver',sys.argv[1]);m=importlib.util.module_from_spec(s);s.loader.exec_module(m)
print(m.apply(sys.argv[2],sys.argv[3],'tenant-a',sys.argv[4],'POST','/actions/grant',b'{\"email\":\"person@example.invalid\",\"courseId\":\"course-1\"}'))
"""
        result = subprocess.run([sys.executable, '-c', script, str(PATH), str(self.store), str(self.checkpoint), self.action], capture_output=True, text=True, timeout=20)
        self.assertEqual((result.returncode, result.stdout.strip()), (0, '200'))
        with sqlite3.connect(self.store) as db:
            self.assertEqual(db.execute('SELECT count(*) FROM effects').fetchone()[0], 1)
            self.assertEqual(db.execute('SELECT count(*) FROM dedup').fetchone()[0], 1)

    def test_receiver_interruption_at_checkpoint_and_effect_boundaries(self):
        script = """import importlib.util, os, signal, sys
spec = importlib.util.spec_from_file_location('receiver', sys.argv[1])
m = importlib.util.module_from_spec(spec); spec.loader.exec_module(m)
original = m._open
class Proxy:
    def __init__(self, db, is_checkpoint): self.db, self.is_checkpoint = db, is_checkpoint
    def execute(self, *args): return self.db.execute(*args)
    def close(self): return self.db.close()
    def commit(self):
        stage = sys.argv[4]
        if self.is_checkpoint and stage == 'before_checkpoint':
            print('READY', flush=True); os.kill(os.getpid(), signal.SIGSTOP)
        self.db.commit()
        if (self.is_checkpoint and stage == 'after_checkpoint') or (not self.is_checkpoint and stage == 'after_effect'):
            print('READY', flush=True); os.kill(os.getpid(), signal.SIGSTOP)
def opened(path): return Proxy(original(path), str(path) == sys.argv[3])
m._open = opened
m.apply(sys.argv[2], sys.argv[3], 'tenant-a', '11111111-1111-4111-8111-111111111111', 'POST', '/actions/grant', b'{\"email\":\"person@example.invalid\",\"courseId\":\"course-1\"}')
"""
        for stage, expected_status, expected_count in [('before_checkpoint', 200, 1), ('after_checkpoint', 503, 0), ('after_effect', 200, 1)]:
            with self.subTest(stage=stage), tempfile.TemporaryDirectory() as directory:
                store = pathlib.Path(directory) / 'store.sqlite'
                checkpoint = pathlib.Path(directory) / 'checkpoint.sqlite'
                receiver.initialize(store, checkpoint)
                process = subprocess.Popen([sys.executable, '-c', script, str(PATH), str(store), str(checkpoint), stage], stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
                try:
                    self.assertTrue(select.select([process.stdout], [], [], 10)[0], 'receiver did not reach boundary')
                    self.assertEqual(process.stdout.readline().strip(), 'READY')
                finally:
                    process.kill()
                    process.communicate(timeout=10)
                self.assertEqual(receiver.apply(store, checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body), expected_status)
                with sqlite3.connect(store) as db:
                    self.assertEqual(db.execute('SELECT count(*) FROM effects').fetchone()[0], expected_count)
                    self.assertEqual(db.execute('SELECT count(*) FROM dedup').fetchone()[0], expected_count)

    def test_old_store_backup_is_fenced_after_effect(self):
        backup = pathlib.Path(self.tmp.name) / 'old.sqlite'
        with sqlite3.connect(self.store) as source, sqlite3.connect(backup) as destination:
            source.backup(destination)
        self.assertEqual(receiver.apply(self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body), 200)
        self.assertEqual(receiver.apply(backup, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body), 503)
        self.assertEqual(count_effects(backup), 0)

    def test_restart_same_action_returns_success_without_second_effect(self):
        args = (self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body)
        self.assertEqual(receiver.apply(*args), 200)
        self.assertEqual(receiver.apply(*args), 200)
        self.assertEqual(count_effects(self.store), 1)

    def test_effect_persists_enrollment_details(self):
        self.assertEqual(receiver.apply(self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body), 200)
        with sqlite3.connect(self.store) as db:
            effect = db.execute('SELECT email, course_id FROM effects WHERE namespace=? AND action=?', ('tenant-a', self.action)).fetchone()
        self.assertEqual(effect, ('person@example.invalid', 'course-1'))

    def test_https_authenticates_before_effect_and_returns_dedup_success(self):
        cert = pathlib.Path(self.tmp.name) / 'cert.pem'
        key = pathlib.Path(self.tmp.name) / 'key.pem'
        subprocess.run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-keyout', str(key), '-out', str(cert), '-days', '1', '-subj', '/CN=localhost', '-addext', 'subjectAltName=DNS:localhost'], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        api_key = secrets.token_urlsafe(32)
        server = receiver.create_server(('127.0.0.1', 0), cert, key, self.store, self.checkpoint, {api_key: 'tenant-a'})
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(thread.join)
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        context = ssl.create_default_context(cafile=str(cert))
        def send(api_key):
            connection = http.client.HTTPSConnection('localhost', server.server_port, context=context)
            try:
                connection.request('POST', '/actions/grant', self.body, {'X-API-Key': api_key, 'Idempotency-Key': self.action, 'Content-Type': 'application/json'})
                response = connection.getresponse()
                return response.status, response.read()
            finally:
                connection.close()
        self.assertEqual(send('wrong')[0], 401)
        self.assertEqual(count_effects(self.store), 0)
        self.assertEqual(send(api_key), (200, b'{"status":"granted"}'))
        self.assertEqual(send(api_key), (200, b'{"status":"granted"}'))
        self.assertEqual(count_effects(self.store), 1)
        huge = http.client.HTTPSConnection('localhost', server.server_port, context=context)
        huge.putrequest('POST', '/actions/grant')
        huge.putheader('X-API-Key', api_key)
        huge.putheader('Idempotency-Key', self.action)
        huge.putheader('Content-Type', 'application/json')
        huge.putheader('Content-Length', '9' * 5000)
        huge.endheaders()
        response = huge.getresponse()
        self.assertEqual(response.status, 413)
        error = json.loads(response.read())
        self.assertEqual(error['reason'], 'PAYLOAD_TOO_LARGE')
        self.assertTrue(error['correlationId'])
        huge.close()
        wrong_method = http.client.HTTPSConnection('localhost', server.server_port, context=context)
        wrong_method.request('GET', '/actions/grant')
        response = wrong_method.getresponse()
        self.assertEqual(response.status, 405)
        self.assertEqual(json.loads(response.read())['reason'], 'METHOD_NOT_ALLOWED')
        wrong_method.close()
        unknown_method = http.client.HTTPSConnection('localhost', server.server_port, context=context)
        unknown_method.request('BREW', '/actions/grant')
        response = unknown_method.getresponse()
        self.assertEqual(response.status, 405)
        self.assertEqual(json.loads(response.read())['reason'], 'METHOD_NOT_ALLOWED')
        unknown_method.close()

    def test_invalid_input_does_not_apply_effect(self):
        for body in [b'{"email":"a@example.invalid","email":"b@example.invalid","courseId":"c"}',
                     b'{"email":"bad","courseId":"c"}', b'[' * 50000 + b'0' + b']' * 50000]:
            self.assertEqual(receiver.apply(self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', body), 400)
        self.assertEqual(count_effects(self.store), 0)

    def test_standalone_process_reads_protected_credential_mapping(self):
        cert = pathlib.Path(self.tmp.name) / 'cert.pem'
        key = pathlib.Path(self.tmp.name) / 'key.pem'
        subprocess.run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-keyout', str(key), '-out', str(cert), '-days', '1', '-subj', '/CN=localhost', '-addext', 'subjectAltName=DNS:localhost'], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        mapping = pathlib.Path(self.tmp.name) / 'credentials.json'
        process_key = secrets.token_urlsafe(32)
        rotated_key = secrets.token_urlsafe(32)
        mapping.write_text(json.dumps({process_key: 'tenant-a'}))
        mapping.chmod(0o600)
        config = pathlib.Path(self.tmp.name) / 'config.json'
        config.write_text(json.dumps({'store': str(self.store), 'checkpoint': str(self.checkpoint), 'certificate': str(cert), 'private_key': str(key), 'credentials_file': str(mapping), 'host': '127.0.0.1', 'port': 0}))
        process = subprocess.Popen([sys.executable, str(PATH), 'serve', '--config', str(config)], stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        self.addCleanup(lambda: process.poll() is None and process.kill())
        line = process.stdout.readline().strip()
        self.assertTrue(line.startswith('READY '), 'receiver did not become ready')
        port = int(line.split()[1])
        client = http.client.HTTPSConnection('localhost', port, context=ssl.create_default_context(cafile=str(cert)))
        client.request('POST', '/actions/grant', self.body, {'X-API-Key': process_key, 'Idempotency-Key': self.action, 'Content-Type': 'application/json'})
        response = client.getresponse()
        self.assertEqual(response.status, 200)
        response.read()
        client.close()
        raw = socket.create_connection(('127.0.0.1', port), timeout=5)
        broken = ssl.create_default_context(cafile=str(cert)).wrap_socket(raw, server_hostname='localhost')
        broken.sendall(('POST /actions/grant HTTP/1.0\r\nX-API-Key: ' + process_key + '\r\nIdempotency-Key: 11111111-1111-4111-8111-111111111111\r\nContent-Type: application/json\r\nContent-Length: 100\r\n\r\nx').encode())
        broken.shutdown(socket.SHUT_RDWR)
        broken.close()
        self.assertTrue(select.select([process.stderr], [], [], 5)[0], 'missing safe transport error')
        diagnostic = process.stderr.readline()
        self.assertEqual(json.loads(diagnostic)['reason'], 'RECEIVER_IO_ERROR')
        self.assertFalse(process_key in diagnostic, 'credential appeared in diagnostic')
        process.terminate()
        out, err = process.communicate(timeout=5)
        self.assertFalse(process_key in out + err + line, 'credential appeared in process output')
        self.assertNotIn('person@example.invalid', out + err + line)
        mapping.write_text(json.dumps({rotated_key: 'tenant-a'}))
        rotated = subprocess.Popen([sys.executable, str(PATH), 'serve', '--config', str(config)], stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        self.addCleanup(lambda: rotated.poll() is None and rotated.kill())
        line = rotated.stdout.readline().strip()
        self.assertTrue(line.startswith('READY '), 'receiver did not become ready')
        port = int(line.split()[1])
        for candidate, expected in [(process_key, 401), (rotated_key, 200)]:
            client = http.client.HTTPSConnection('localhost', port, context=ssl.create_default_context(cafile=str(cert)))
            client.request('POST', '/actions/grant', self.body, {'X-API-Key': candidate, 'Idempotency-Key': self.action, 'Content-Type': 'application/json'})
            response = client.getresponse()
            self.assertEqual(response.status, expected)
            response.read()
            client.close()
        rotated.terminate()
        out, err = rotated.communicate(timeout=5)
        self.assertFalse(rotated_key in out + err + line, 'credential appeared in process output')
        self.assertNotIn('person@example.invalid', out + err + line)
        self.assertEqual(count_effects(self.store), 1)

    def test_concurrent_processes_apply_one_effect(self):
        script = """import importlib.util,sys
s=importlib.util.spec_from_file_location('receiver',sys.argv[1]);m=importlib.util.module_from_spec(s);s.loader.exec_module(m)
print(m.apply(sys.argv[2],sys.argv[3],'tenant-a',sys.argv[4],'POST','/actions/grant',b'{\"email\":\"person@example.invalid\",\"courseId\":\"course-1\"}'))
"""
        commands = [[sys.executable, '-c', script, str(PATH), str(self.store), str(self.checkpoint), self.action] for _ in range(8)]
        processes = [subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True) for command in commands]
        outputs = [p.communicate(timeout=20) for p in processes]
        self.assertEqual([p.returncode for p in processes], [0] * 8)
        self.assertEqual([out.strip() for out, _ in outputs], ['200'] * 8)
        self.assertEqual(count_effects(self.store), 1)

    def test_checkpoint_ahead_after_crash_fails_closed(self):
        with sqlite3.connect(self.checkpoint) as db:
            db.execute('UPDATE checkpoint SET seq=seq+1')
        self.assertEqual(receiver.apply(self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body), 503)
        self.assertEqual(count_effects(self.store), 0)

    def test_example_grant_schemas(self):
        import jsonschema
        root = PATH.parents[1] / 'contracts'
        input_schema = json.loads((root / 'lms-grant-input.schema.json').read_text())
        output_schema = json.loads((root / 'lms-grant-output.schema.json').read_text())
        for schema in (input_schema, output_schema):
            jsonschema.Draft202012Validator.check_schema(schema)
        jsonschema.validate(json.loads(self.body), input_schema)
        jsonschema.validate(json.loads((root / 'lms-grant-input.fixture.json').read_text()), input_schema)
        jsonschema.validate({'status': 'granted'}, output_schema)
        with self.assertRaises(jsonschema.ValidationError):
            jsonschema.validate({'status': 'queued'}, output_schema)

    def test_store_uses_durable_wal_journal(self):
        with sqlite3.connect(self.store) as db:
            self.assertEqual(db.execute('PRAGMA journal_mode').fetchone()[0], 'wal')

    def test_corrupt_receiver_store_fails_closed(self):
        self.store.write_bytes(b'not a sqlite store')
        self.assertEqual(receiver.apply(self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body), 503)

    def test_missing_receiver_store_fails_closed(self):
        self.store.unlink()
        self.assertEqual(receiver.apply(self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body), 503)
        self.assertFalse(self.store.exists())

    def test_invalid_credential_mapping_is_rejected_before_server_start(self):
        with self.assertRaises(ValueError):
            receiver.create_server(('127.0.0.1', 0), '', '', self.store, self.checkpoint, ['not-a-mapping'])

    def test_broad_credential_file_permissions_fail_closed(self):
        mapping = pathlib.Path(self.tmp.name) / 'unsafe-mapping.json'
        private_key = secrets.token_urlsafe(32)
        mapping.write_text(json.dumps({private_key: 'tenant-a'}))
        mapping.chmod(0o644)
        config = pathlib.Path(self.tmp.name) / 'unsafe-config.json'
        config.write_text(json.dumps({'store': str(self.store), 'checkpoint': str(self.checkpoint), 'credentials_file': str(mapping)}))
        result = subprocess.run([sys.executable, str(PATH), 'serve', '--config', str(config)], capture_output=True, timeout=15)
        self.assertEqual(result.returncode, 1)
        self.assertNotIn(b'READY', result.stdout)
        self.assertFalse(private_key.encode() in result.stdout + result.stderr, 'credential appeared in process output')
        self.assertEqual(json.loads(result.stderr)['reason'], 'RECEIVER_FAILED')

    def test_missing_checkpoint_fails_closed(self):
        self.checkpoint.unlink()
        self.assertEqual(receiver.apply(self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body), 503)
        self.assertEqual(count_effects(self.store), 0)


if __name__ == '__main__':
    unittest.main()
