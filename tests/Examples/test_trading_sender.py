import importlib.util
import json
import pathlib
import os
import ssl
import socket
import sqlite3
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import tempfile
import subprocess
import sys
import unittest
import uuid

PATH = pathlib.Path(__file__).resolve().parents[2] / 'examples/direct-integration/trading/sender.py'
spec = importlib.util.spec_from_file_location('trading_sender', PATH)
sender = importlib.util.module_from_spec(spec)
spec.loader.exec_module(sender)


class TradingSenderTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.db = pathlib.Path(self.temp.name) / 'outbox.sqlite'
        self.key = os.urandom(32)
        self.body = sender.create_event('event-1', 'trading', 'example.trading.threshold-reached.v1', '2026-12-04T12:00:00Z', {'email': 'person@example.invalid', 'lot': 10})

    def test_slow_transport_does_not_block_concurrent_enqueue(self):
        sender.enqueue(self.db, self.body)
        arrived, release, committed = threading.Event(), threading.Event(), threading.Event()
        config = {'endpoint': 'https://crm.invalid/api/v1/integrations/direct-events',
                  'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1}
        def transport(*_):
            arrived.set()
            release.wait(10)
            return 202, b'{"inboxId":"11111111-1111-4111-8111-111111111111","status":"accepted"}'
        worker = threading.Thread(target=sender.deliver, args=(self.db, config, self.key, transport, 100))
        worker.start()
        try:
            self.assertTrue(arrived.wait(5))
            second = sender.create_event('event-2', 'trading', 'example.trading.threshold-reached.v1', '2026-12-04T12:00:00Z', {'email': 'person@example.invalid', 'lot': 11})
            producer = threading.Thread(target=lambda: (sender.enqueue(self.db, second), committed.set()))
            producer.start()
            try:
                self.assertTrue(committed.wait(2), 'enqueue blocked by network delivery')
            finally:
                release.set()
                producer.join(10)
        finally:
            release.set()
            worker.join(10)
        self.assertEqual(sender.pending(self.db), [('event-2', second)])

    def test_slow_https_does_not_block_concurrent_enqueue(self):
        cert = pathlib.Path(self.temp.name) / 'slow-cert.pem'
        key = pathlib.Path(self.temp.name) / 'slow-key.pem'
        subprocess.run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-keyout', str(key), '-out', str(cert), '-days', '1', '-subj', '/CN=localhost', '-addext', 'subjectAltName=DNS:localhost'], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        arrived, release, committed = threading.Event(), threading.Event(), threading.Event()
        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *_): pass
            def do_POST(self):
                self.rfile.read(int(self.headers['Content-Length']))
                arrived.set(); release.wait(10)
                receipt = b'{"inboxId":"11111111-1111-4111-8111-111111111111","status":"accepted"}'
                self.send_response(202); self.send_header('Content-Length', str(len(receipt))); self.end_headers(); self.wfile.write(receipt)
        server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER); context.load_cert_chain(cert, key)
        server.socket = context.wrap_socket(server.socket, server_side=True)
        server_thread = threading.Thread(target=server.serve_forever, daemon=True); server_thread.start()
        old = os.environ.get('SSL_CERT_FILE'); os.environ['SSL_CERT_FILE'] = str(cert)
        sender.enqueue(self.db, self.body)
        config = {'endpoint': f'https://localhost:{server.server_port}/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1}
        result = []
        worker = threading.Thread(target=lambda: result.append(sender.deliver(self.db, config, self.key, timestamp=100)))
        worker.start()
        try:
            self.assertTrue(arrived.wait(5))
            body = sender.create_event('event-2', 'trading', 'example.trading.threshold-reached.v1', '2026-12-04T12:00:00Z', {'email': 'person@example.invalid', 'lot': 11})
            producer = threading.Thread(target=lambda: (sender.enqueue(self.db, body), committed.set())); producer.start()
            try: self.assertTrue(committed.wait(2), 'HTTPS blocked enqueue')
            finally: release.set(); producer.join(10)
        finally:
            release.set(); worker.join(10); server.shutdown(); server.server_close(); server_thread.join(10)
            if old is None: os.environ.pop('SSL_CERT_FILE', None)
            else: os.environ['SSL_CERT_FILE'] = old
        self.assertEqual(result, ['delivered'])
        self.assertEqual(sender.pending(self.db), [('event-2', body)])

    def test_stale_sender_cannot_overwrite_new_claim(self):
        sender.enqueue(self.db, self.body)
        arrived, release = threading.Event(), threading.Event()
        config = {'endpoint': 'https://crm.invalid/api/v1/integrations/direct-events',
                  'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1}
        def stale(*_):
            arrived.set(); release.wait(10)
            return 403
        worker = threading.Thread(target=sender.deliver, args=(self.db, config, self.key, stale, 100))
        worker.start()
        try:
            self.assertTrue(arrived.wait(5))
            receipt = b'{"inboxId":"11111111-1111-4111-8111-111111111111","status":"duplicate"}'
            self.assertEqual(sender.deliver(self.db, config, self.key, lambda *_: (202, receipt), 131), 'delivered')
        finally:
            release.set(); worker.join(10)
        self.assertEqual(sender.status(self.db), [('event-1', 'delivered', 'ACCEPTED')])

    def test_delayed_accepted_receipt_survives_new_claim_rejection(self):
        sender.enqueue(self.db, self.body)
        arrived, release = threading.Event(), threading.Event()
        config = {'endpoint': 'https://crm.invalid/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1}
        receipt = b'{"inboxId":"11111111-1111-4111-8111-111111111111","status":"accepted"}'
        def old(*_):
            arrived.set(); release.wait(10)
            return 202, receipt
        worker = threading.Thread(target=sender.deliver, args=(self.db, config, self.key, old, 100))
        worker.start()
        try:
            self.assertTrue(arrived.wait(5))
            self.assertEqual(sender.deliver(self.db, config, self.key, lambda *_: 403, 131), 'pending')
        finally:
            release.set(); worker.join(10)
        self.assertEqual(sender.status(self.db), [('event-1', 'delivered', 'ACCEPTED')])

    def test_upgraded_pinned_legacy_attempt_remains_unknown_on_rejection(self):
        sender.enqueue(self.db, self.body)
        config = {'endpoint': 'https://crm.invalid/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1}
        binding = json.dumps([config['endpoint'], config['connection_id'], 1], separators=(',', ':'))
        with sqlite3.connect(self.db) as db:
            db.execute('UPDATE outbox SET binding=?, attempts=0 WHERE id=?', (binding, 'event-1'))
        self.assertEqual(sender.deliver(self.db, config, self.key, lambda *_: 403, 100), 'pending')
        self.assertEqual(sender.status(self.db), [('event-1', 'pending', 'OUTCOME_UNKNOWN')])

    def test_crashed_sender_retries_identical_event(self):
        sender.enqueue(self.db, self.body)
        received = pathlib.Path(self.temp.name) / 'received'
        script = """import importlib.util,sys,time
s=importlib.util.spec_from_file_location('sender',sys.argv[1]);m=importlib.util.module_from_spec(s);s.loader.exec_module(m)
c={'endpoint':'https://crm.invalid/api/v1/integrations/direct-events','connection_id':'11111111-1111-1111-1111-111111111111','key_id':'key_1','schema_version':1}
def transport(endpoint,headers,body):
    open(sys.argv[3],'wb').write(body); print(headers['X-Event-Id'],flush=True); time.sleep(60)
m.deliver(sys.argv[2],c,bytes(32),transport,100)
"""
        process = subprocess.Popen([sys.executable, '-c', script, str(PATH), str(self.db), str(received)], stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        try:
            import select
            self.assertTrue(select.select([process.stdout], [], [], 10)[0])
            self.assertEqual(process.stdout.readline().strip(), 'event-1')
        finally:
            process.kill(); process.communicate(timeout=10)
        self.assertEqual(received.read_bytes(), self.body)
        config = {'endpoint': 'https://crm.invalid/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1}
        attempts = []
        def retry(endpoint, headers, body):
            attempts.append((headers['X-Event-Id'], body))
            return 202, b'{"inboxId":"11111111-1111-4111-8111-111111111111","status":"duplicate"}'
        self.assertEqual(sender.deliver(self.db, config, self.key, retry, 131), 'delivered')
        self.assertEqual(attempts, [('event-1', self.body)])

    def test_signature_matches_independent_protocol_vector(self):
        signature = sender.sign(bytes(range(32)), '11111111-1111-1111-1111-111111111111',
                                'key_1', 1700000000, 'event-1', 1, b'{}')
        self.assertEqual(signature, 'v1=a3a8b2a8b872a702344d94529176ea76ab7ffaee6d8d63fc1884a6ea71d47663')

    def test_signature_rejects_noncanonical_headers(self):
        for connection, key_id, timestamp, event_id, version in [
            ('11111111-1111-1111-1111-11111111111A', 'key_1', 1, 'event-1', 1),
            ('11111111-1111-1111-1111-111111111111', 'key\n1', 1, 'event-1', 1),
            ('11111111-1111-1111-1111-111111111111', 'key_1', -1, 'event-1', 1),
            ('11111111-1111-1111-1111-111111111111', 'key_1', 1, 'event-1', 0),
        ]:
            with self.subTest(key_id=key_id, version=version), self.assertRaises(ValueError):
                sender.sign(self.key, connection, key_id, timestamp, event_id, version, b'{}')

    def test_lost_ack_retries_same_bytes_with_new_timestamp(self):
        sender.enqueue(self.db, self.body)
        attempts = []
        def transport(endpoint, headers, body):
            attempts.append((headers, body))
            if len(attempts) == 1:
                raise TimeoutError()
            return 202, b'{"inboxId":"11111111-1111-4111-8111-111111111111","status":"duplicate"}'
        config = {'endpoint': 'https://crm.invalid/api/v1/integrations/direct-events',
                  'connection_id': '11111111-1111-1111-1111-111111111111',
                  'key_id': 'key_1', 'schema_version': 1}
        self.assertEqual(sender.deliver(self.db, config, self.key, transport, 1700000000), 'pending')
        self.assertEqual(sender.deliver(self.db, config, self.key, transport, 1700000001), 'delivered')
        self.assertEqual([body for _, body in attempts], [self.body, self.body])
        self.assertEqual([h['X-Event-Id'] for h, _ in attempts], ['event-1', 'event-1'])
        self.assertNotEqual(attempts[0][0]['X-Event-Signature'], attempts[1][0]['X-Event-Signature'])
        self.assertEqual(sender.pending(self.db), [])

    def test_permanent_rejection_stops_without_deleting(self):
        sender.enqueue(self.db, self.body)
        config = {'endpoint': 'https://crm.invalid/api/v1/integrations/direct-events',
                  'connection_id': '11111111-1111-1111-1111-111111111111',
                  'key_id': 'key_1', 'schema_version': 1}
        self.assertEqual(sender.deliver(self.db, config, self.key, lambda *_: 403, 1), 'stopped')
        self.assertEqual(sender.deliver(self.db, config, self.key, lambda *_: self.fail('sent stopped event'), 2), 'empty')
        self.assertEqual(sender.status(self.db), [('event-1', 'stopped', 'HTTP_403')])

    def test_rejects_noncanonical_or_insecure_endpoint(self):
        sender.enqueue(self.db, self.body)
        config = {'endpoint': 'http://crm.invalid/api/v1/integrations/direct-events',
                  'connection_id': '11111111-1111-1111-1111-111111111111',
                  'key_id': 'key_1', 'schema_version': 1}
        with self.assertRaises(ValueError):
            sender.deliver(self.db, config, self.key, lambda *_: self.fail('sent insecurely'), 1)

    def test_example_schemas_validate_synthetic_data(self):
        import jsonschema
        root = PATH.parents[1] / 'contracts'
        envelope = json.loads((root / 'trading-event.schema.json').read_text())
        data_schema = json.loads((root / 'trading-data.schema.json').read_text())
        jsonschema.Draft202012Validator.check_schema(envelope)
        jsonschema.Draft202012Validator.check_schema(data_schema)
        event = json.loads(self.body)
        jsonschema.validate(event, envelope)
        jsonschema.validate(event['data'], data_schema)
        fixture = json.loads((root / 'trading-event.fixture.json').read_text())
        jsonschema.validate(fixture, envelope)
        jsonschema.validate(fixture['data'], data_schema)
        with self.assertRaises(jsonschema.ValidationError):
            jsonschema.validate({'email': 'person@example.invalid', 'lot': 'ten'}, data_schema)

    def test_cli_enqueues_from_stdin_and_status_omits_private_data(self):
        result = subprocess.run([sys.executable, str(PATH), 'enqueue', '--db', str(self.db)], input=self.body, capture_output=True)
        self.assertEqual(result.returncode, 0)
        status = subprocess.run([sys.executable, str(PATH), 'status', '--db', str(self.db)], capture_output=True)
        self.assertEqual(status.returncode, 0)
        self.assertIn(b'event-1', status.stdout)
        self.assertNotIn(b'person@example.invalid', status.stdout + result.stdout + status.stderr + result.stderr)
        self.assertNotIn(b'lot', status.stdout + result.stdout + status.stderr + result.stderr)

    def test_https_transport_validates_certificate_and_keeps_pending_on_failure(self):
        cert = pathlib.Path(self.temp.name) / 'cert.pem'
        key = pathlib.Path(self.temp.name) / 'key.pem'
        subprocess.run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-keyout', str(key), '-out', str(cert), '-days', '1', '-subj', '/CN=localhost', '-addext', 'subjectAltName=DNS:localhost'], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        received = []
        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *_): pass
            def do_POST(self):
                received.append(self.rfile.read(int(self.headers['Content-Length'])))
                receipt = b'{"inboxId":"11111111-1111-4111-8111-111111111111","status":"accepted"}'
                self.send_response(202)
                self.send_header('Content-Length', str(len(receipt)))
                self.end_headers()
                self.wfile.write(receipt)
        server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(cert, key)
        server.socket = context.wrap_socket(server.socket, server_side=True)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(thread.join)
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        sender.enqueue(self.db, self.body)
        config = {'endpoint': f'https://localhost:{server.server_port}/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1}
        self.assertEqual(sender.deliver(self.db, config, self.key, timestamp=1000), 'pending')
        self.assertEqual(received, [])
        old = os.environ.get('SSL_CERT_FILE')
        self.addCleanup(lambda: os.environ.pop('SSL_CERT_FILE', None) if old is None else os.environ.__setitem__('SSL_CERT_FILE', old))
        os.environ['SSL_CERT_FILE'] = str(cert)
        self.assertEqual(sender.deliver(self.db, config, self.key, timestamp=1001), 'delivered')
        self.assertEqual(received, [self.body])

    def test_real_https_lost_ack_then_process_retry_preserves_bytes_and_id(self):
        cert = pathlib.Path(self.temp.name) / 'cert.pem'
        key = pathlib.Path(self.temp.name) / 'key.pem'
        subprocess.run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-keyout', str(key), '-out', str(cert), '-days', '1', '-subj', '/CN=localhost', '-addext', 'subjectAltName=DNS:localhost'], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        received = []
        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *_): pass
            def do_POST(self):
                received.append((self.headers['X-Event-Id'], self.headers['X-Event-Timestamp'], self.rfile.read(int(self.headers['Content-Length']))))
                if len(received) == 1:
                    self.connection.shutdown(socket.SHUT_RDWR)
                    self.connection.close()
                else:
                    receipt = b'{"inboxId":"11111111-1111-4111-8111-111111111111","status":"duplicate"}'
                    self.send_response(202)
                    self.send_header('Content-Length', str(len(receipt)))
                    self.end_headers()
                    self.wfile.write(receipt)
        server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ctx.load_cert_chain(cert, key)
        server.socket = ctx.wrap_socket(server.socket, server_side=True)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(thread.join)
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        secret = pathlib.Path(self.temp.name) / 'secret'
        secret.write_bytes(self.key)
        secret.chmod(0o600)
        config = pathlib.Path(self.temp.name) / 'sender.json'
        config.write_text(json.dumps({'endpoint': f'https://localhost:{server.server_port}/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1, 'secret_file': str(secret)}))
        sender.enqueue(self.db, self.body)
        env = dict(os.environ, SSL_CERT_FILE=str(cert))
        first = subprocess.run([sys.executable, str(PATH), 'deliver', '--db', str(self.db), '--config', str(config)], capture_output=True, env=env)
        time.sleep(1.1)
        second = subprocess.run([sys.executable, str(PATH), 'deliver', '--db', str(self.db), '--config', str(config)], capture_output=True, env=env)
        self.assertEqual((first.returncode, second.returncode), (0, 0))
        self.assertEqual([row[0] for row in received], ['event-1', 'event-1'])
        self.assertEqual([row[2] for row in received], [self.body, self.body])
        self.assertEqual(sender.status(self.db), [('event-1', 'delivered', 'ACCEPTED')])

    def test_pending_delivery_cannot_change_connection_or_schema(self):
        sender.enqueue(self.db, self.body)
        config = {'endpoint': 'https://crm.invalid/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1}
        self.assertEqual(sender.deliver(self.db, config, self.key, lambda *_: 503, 1), 'pending')
        for changed in ({'schema_version': 2}, {'connection_id': '22222222-2222-2222-2222-222222222222'}, {'endpoint': 'https://other.invalid/api/v1/integrations/direct-events'}):
            with self.subTest(changed=changed), self.assertRaises(ValueError):
                sender.deliver(self.db, {**config, **changed}, self.key, lambda *_: self.fail('sent with changed binding'), 2)
        self.assertEqual(sender.pending(self.db), [('event-1', self.body)])

    def test_invalid_rfc3339_time_is_not_enqueued(self):
        for timestamp in ['2026-12-04T12:00:00+01:30:00', '2026-12-04T12:00:00+01:75']:
            with self.subTest(timestamp=timestamp), self.assertRaises(ValueError):
                sender.create_event('bad-time', 'trading', 'example.trading.threshold-reached.v1', timestamp, {'email': 'person@example.invalid', 'lot': 10})
        self.assertEqual(sender.pending(self.db), [])

    def test_rejects_zero_port_before_sending(self):
        sender.enqueue(self.db, self.body)
        config = {'endpoint': 'https://crm.invalid:0/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1}
        with self.assertRaises(ValueError):
            sender.deliver(self.db, config, self.key, lambda *_: self.fail('sent invalid port'), 1)

    def test_failed_delivery_status_exposes_safe_correlation_id(self):
        sender.enqueue(self.db, self.body)
        config = {'endpoint': 'https://crm.invalid/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1}
        self.assertEqual(sender.deliver(self.db, config, self.key, lambda *_: 403, 1), 'stopped')
        result = subprocess.run([sys.executable, str(PATH), 'status', '--db', str(self.db)], capture_output=True, check=True)
        item = json.loads(result.stdout)[0]
        self.assertEqual(item['reason'], 'HTTP_403')
        self.assertEqual(str(uuid.UUID(item['correlationId'])), item['correlationId'])
        self.assertNotIn(b'person@example.invalid', result.stdout + result.stderr)

    def test_restart_completes_interrupted_local_schema_upgrade(self):
        with sqlite3.connect(self.db) as db:
            db.execute("CREATE TABLE outbox (id TEXT PRIMARY KEY, body BLOB NOT NULL, state TEXT NOT NULL DEFAULT 'pending')")
        self.db.chmod(0o600)
        sender.enqueue(self.db, self.body)
        self.assertEqual(sender.status(self.db), [('event-1', 'pending', 'QUEUED')])

    def test_crm_unavailable_preserves_durable_pending_event(self):
        listener = socket.socket()
        listener.bind(('127.0.0.1', 0))
        port = listener.getsockname()[1]
        listener.close()
        secret = pathlib.Path(self.temp.name) / 'offline-secret'
        secret.write_bytes(self.key)
        secret.chmod(0o600)
        config = pathlib.Path(self.temp.name) / 'offline.json'
        config.write_text(json.dumps({'endpoint': f'https://127.0.0.1:{port}/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1, 'secret_file': str(secret)}))
        sender.enqueue(self.db, self.body)
        result = subprocess.run([sys.executable, str(PATH), 'deliver', '--db', str(self.db), '--config', str(config)], capture_output=True, timeout=15)
        self.assertEqual(result.returncode, 0)
        self.assertEqual(json.loads(result.stdout)['state'], 'pending')
        self.assertEqual(sender.pending(self.db), [('event-1', self.body)])
        self.assertNotIn(b'person@example.invalid', result.stdout + result.stderr)

    def test_new_outbox_is_owner_only(self):
        sender.enqueue(self.db, self.body)
        self.assertEqual(self.db.stat().st_mode & 0o077, 0)

    def test_insecure_existing_outbox_is_not_used(self):
        sender.enqueue(self.db, self.body)
        self.db.chmod(0o644)
        with self.assertRaises(PermissionError):
            sender.pending(self.db)

    def test_malformed_202_receipt_does_not_mark_delivery_complete(self):
        sender.enqueue(self.db, self.body)
        config = {'endpoint': 'https://crm.invalid/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1}
        receipts = [b'{}', b'{\"inboxId\":\"bad\",\"status\":\"accepted\"}',
                    b'{\"inboxId\":\"11111111-1111-4111-8111-111111111111\",\"status\":\"queued\"}',
                    b' ' * 8193, b'[' * 1500 + b'0' + b']' * 1500]
        for index, receipt in enumerate(receipts):
            with self.subTest(receipt=receipt[:40]):
                self.assertEqual(sender.deliver(self.db, config, self.key, lambda *_: (202, receipt), 1 << index), 'pending')
                self.assertEqual(sender.pending(self.db), [('event-1', self.body)])

    def test_deep_json_is_rejected_without_enqueuing(self):
        body = b'{"data":' + b'[' * 50000 + b'0' + b']' * 50000 + b'}'
        with self.assertRaises(ValueError):
            sender.enqueue(self.db, body)
        self.assertEqual(sender.pending(self.db), [])

    def test_http_request_timeout_keeps_event_pending(self):
        sender.enqueue(self.db, self.body)
        config = {'endpoint': 'https://crm.invalid/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1}
        self.assertEqual(sender.deliver(self.db, config, self.key, lambda *_: 408, 1), 'pending')
        self.assertEqual(sender.pending(self.db), [('event-1', self.body)])

    def test_secret_file_with_broad_permissions_fails_closed(self):
        secret = pathlib.Path(self.temp.name) / 'unsafe-secret'
        secret.write_bytes(self.key)
        secret.chmod(0o644)
        config = pathlib.Path(self.temp.name) / 'unsafe-config.json'
        config.write_text(json.dumps({'endpoint': 'https://crm.invalid/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1, 'secret_file': str(secret)}))
        sender.enqueue(self.db, self.body)
        result = subprocess.run([sys.executable, str(PATH), 'deliver', '--db', str(self.db), '--config', str(config)], capture_output=True, timeout=15)
        self.assertEqual(result.returncode, 1)
        error = json.loads(result.stderr)
        self.assertEqual(error['reason'], 'SENDER_FAILED')
        self.assertEqual(str(uuid.UUID(error['correlationId'])), error['correlationId'])
        self.assertEqual(sender.pending(self.db), [('event-1', self.body)])
        self.assertNotIn(b'person@example.invalid', result.stdout + result.stderr)

    def test_transient_failure_persists_bounded_backoff_across_restart(self):
        sender.enqueue(self.db, self.body)
        config = {'endpoint': 'https://crm.invalid/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1}
        calls = []
        def unavailable(*_):
            calls.append(1)
            return 503
        self.assertEqual(sender.deliver(self.db, config, self.key, unavailable, 100), 'pending')
        self.assertEqual(sender.deliver(self.db, config, self.key, unavailable, 100), 'waiting')
        self.assertEqual(len(calls), 1)
        self.assertEqual(sender.deliver(self.db, config, self.key, unavailable, 101), 'pending')
        self.assertEqual(sender.deliver(self.db, config, self.key, unavailable, 102), 'waiting')
        self.assertEqual(sender.deliver(self.db, config, self.key, unavailable, 103), 'pending')
        self.assertEqual(len(calls), 3)
        self.assertEqual(sender.pending(self.db), [('event-1', self.body)])

    def test_backoff_has_a_five_minute_ceiling(self):
        sender.enqueue(self.db, self.body)
        config = {'endpoint': 'https://crm.invalid/api/v1/integrations/direct-events', 'connection_id': '11111111-1111-1111-1111-111111111111', 'key_id': 'key_1', 'schema_version': 1}
        now = 1000
        for attempt in range(10):
            self.assertEqual(sender.deliver(self.db, config, self.key, lambda *_: 503, now), 'pending')
            now += min(300, 2 ** attempt)
        self.assertEqual(sender.deliver(self.db, config, self.key, lambda *_: self.fail('sent before due'), now - 1), 'waiting')
        self.assertEqual(sender.deliver(self.db, config, self.key, lambda *_: 503, now), 'pending')

    def test_event_envelope_contains_expected_fields(self):
        self.assertEqual(json.loads(self.body), {'specversion': '1.0', 'id': 'event-1', 'source': 'trading', 'type': 'example.trading.threshold-reached.v1', 'time': '2026-12-04T12:00:00Z', 'data': {'email': 'person@example.invalid', 'lot': 10}})

    def test_restart_preserves_exact_bytes_and_rejects_changed_duplicate(self):
        sender.enqueue(self.db, self.body)
        sender.enqueue(self.db, self.body)
        self.assertEqual(sender.pending(self.db), [('event-1', self.body)])
        altered = self.body.replace(b'10', b'11')
        with self.assertRaises(ValueError):
            sender.enqueue(self.db, altered)
        self.assertEqual(sender.pending(self.db), [('event-1', self.body)])

    def test_rejects_duplicate_json_keys_and_invalid_email(self):
        with self.assertRaises(ValueError):
            sender.enqueue(self.db, self.body.replace(b'"lot":10', b'"lot":10,"lot":20'))
        with self.assertRaises(ValueError):
            sender.create_event('event-2', 'trading', 'example.trading.threshold-reached.v1', '2026-12-04T12:00:00Z', {'email': 'invalid', 'lot': 1})
        self.assertEqual(sender.pending(self.db), [])


if __name__ == '__main__':
    unittest.main()
