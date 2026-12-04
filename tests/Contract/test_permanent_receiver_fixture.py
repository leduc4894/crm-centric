"""Consumer-side contract for the independent permanent-dedup receiver fixture."""
import concurrent.futures
import json
import http.client
from pathlib import Path
import ssl
import subprocess
import tempfile
import threading
import unittest
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parents[2]
FIXTURE = ROOT / 'tests/Contract/fixtures/permanent_receiver.py'

class PermanentReceiverContractTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix='crm-permanent-receiver-')
        root = Path(self.tmp.name)
        self.cert, self.key, self.db = root/'cert.pem', root/'key.pem', root/'receiver.sqlite'
        subprocess.run(['openssl','req','-x509','-newkey','rsa:2048','-nodes','-keyout',str(self.key),'-out',str(self.cert),'-days','1','-subj','/CN=localhost'],check=True,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        self.proc = None
        self.start_receiver()

    def tearDown(self):
        if self.proc is not None:
            self.proc.terminate()
            self.proc.wait(timeout=5)
            self.proc.stdout.close()
        self.tmp.cleanup()

    def start_receiver(self):
        self.proc = subprocess.Popen(['python3',str(FIXTURE),str(self.db),str(self.cert),str(self.key)],stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,text=True)
        line = self.proc.stdout.readline()
        self.assertTrue(line.startswith('READY '), 'receiver failed to start')
        self.url = f'https://127.0.0.1:{int(line.split()[1])}/action'

    def send(self, key, payload=b'{"x":1}', credential='fixture-a', drop_ack=False):
        headers={'Idempotency-Key':key,'X-API-Key':credential,'Content-Type':'application/json'}
        if drop_ack: headers['X-Fixture-Drop-Ack']='1'
        request = urllib.request.Request(self.url, data=payload, method='POST', headers=headers)
        try:
            with urllib.request.urlopen(request,context=ssl._create_unverified_context(),timeout=8) as response:
                return response.status
        except urllib.error.HTTPError as error:
            return error.code

    def test_concurrent_duplicates_and_restart_have_one_durable_effect(self):
        action = '4d22cb4b-4977-4bce-8358-943559ac8d39'
        with concurrent.futures.ThreadPoolExecutor(max_workers=12) as pool:
            self.assertEqual([200]*24, list(pool.map(lambda _: self.send(action), range(24))))
        self.proc.terminate(); self.proc.wait(timeout=5); self.proc.stdout.close(); self.proc=None
        self.start_receiver()
        self.assertEqual(200,self.send(action))
        import sqlite3
        with sqlite3.connect(self.db) as connection:
            self.assertEqual(1,connection.execute('SELECT count(*) FROM effects').fetchone()[0])
            self.assertEqual(1,connection.execute('SELECT count(*) FROM dedup').fetchone()[0])

    def test_commit_then_lost_ack_survives_receiver_restart(self):
        action = '7d22cb4b-4977-4bce-8358-943559ac8d39'
        with self.assertRaises((urllib.error.URLError, http.client.RemoteDisconnected)):
            self.send(action, drop_ack=True)
        self.proc.terminate(); self.proc.wait(timeout=5); self.proc.stdout.close(); self.proc=None
        self.start_receiver()
        self.assertEqual(200,self.send(action))
        import sqlite3
        with sqlite3.connect(self.db) as connection:
            self.assertEqual(1,connection.execute('SELECT count(*) FROM effects').fetchone()[0])
            self.assertEqual(1,connection.execute('SELECT count(*) FROM dedup').fetchone()[0])

    def test_old_sender_resuming_after_new_request_has_one_effect(self):
        action = '8d22cb4b-4977-4bce-8358-943559ac8d39'
        ready = threading.Event()
        resume = threading.Event()
        def old_sender():
            ready.set()
            if not resume.wait(timeout=5): raise TimeoutError('fixture barrier timed out')
            return self.send(action)
        with concurrent.futures.ThreadPoolExecutor(max_workers=1) as pool:
            prior = pool.submit(old_sender)
            self.assertTrue(ready.wait(timeout=5))
            self.assertEqual(200,self.send(action))
            resume.set()
            self.assertEqual(200,prior.result(timeout=5))
        import sqlite3
        with sqlite3.connect(self.db) as connection:
            self.assertEqual(1,connection.execute('SELECT count(*) FROM effects').fetchone()[0])

    def test_changed_body_rejected_without_second_effect(self):
        action = '5d22cb4b-4977-4bce-8358-943559ac8d39'
        self.assertEqual(200,self.send(action))
        self.assertEqual(409,self.send(action,b'{"x":2}'))
        import sqlite3
        with sqlite3.connect(self.db) as connection:
            self.assertEqual(1,connection.execute('SELECT count(*) FROM effects').fetchone()[0])

    def test_authenticated_binding_separates_namespaces(self):
        action = '6d22cb4b-4977-4bce-8358-943559ac8d39'
        self.assertEqual(401,self.send(action,credential='wrong'))
        self.assertEqual(200,self.send(action,credential='fixture-a'))
        self.assertEqual(200,self.send(action,credential='fixture-b'))
        import sqlite3
        with sqlite3.connect(self.db) as connection:
            self.assertEqual(2,connection.execute('SELECT count(*) FROM effects').fetchone()[0])

if __name__=='__main__': unittest.main()
