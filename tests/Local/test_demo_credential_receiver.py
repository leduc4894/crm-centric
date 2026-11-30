from concurrent.futures import ThreadPoolExecutor
import hashlib
import hmac
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

RECEIVER = Path(__file__).resolve().parents[2] / 'examples/demo-module/receive-credential.py'
DOMAIN = b'crm-demo-delivery-v1\0'


class ReceiverTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.directory = Path(self.temp.name)
        self.binding = os.urandom(32)
        self.key = os.urandom(32)
        self.nonce = os.urandom(32)
        self.prefix = DOMAIN + self.binding + self.nonce

    def receive(self, frame):
        return subprocess.run([sys.executable, RECEIVER, self.directory, self.binding.hex()],
                              input=frame, capture_output=True, timeout=3)

    def test_exact_durable_repeat(self):
        expected = hmac.digest(self.key, self.prefix, hashlib.sha256)
        for _ in range(2):
            result = self.receive(self.prefix + self.key)
            self.assertEqual(result.returncode, 0)
            self.assertEqual(result.stdout, hashlib.sha256(b'ready\0' + self.prefix).digest() + expected)
        stored = self.directory / 'challenge.key'
        self.assertEqual(stored.stat().st_mode & 0o777, 0o600)
        self.assertTrue(hmac.compare_digest(stored.read_bytes(), self.key))
        self.assertNotEqual(self.receive(self.prefix + os.urandom(32)).returncode, 0)
        self.assertTrue(hmac.compare_digest(stored.read_bytes(), self.key))

    def test_wrong_binding_truncation_trailing_bytes_leave_no_copy(self):
        for frame in (DOMAIN + os.urandom(32) + self.nonce + self.key,
                      self.prefix + self.key[:-1], self.prefix + self.key + b'x'):
            result = self.receive(frame)
            self.assertNotEqual(result.returncode, 0)
            self.assertLessEqual(len(result.stdout), 32)
            self.assertEqual(list(self.directory.iterdir()), [])

    def test_interrupted_stream_exposes_no_partial_file(self):
        process = subprocess.Popen([sys.executable, RECEIVER, self.directory, self.binding.hex()],
                                   stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        try:
            process.stdin.write(self.prefix)
            process.stdin.flush()
            self.assertEqual(len(process.stdout.read(32)), 32)
            process.stdin.write(self.key[:7])
            process.stdin.flush()
        finally:
            process.kill()
            process.communicate()
        self.assertEqual(list(self.directory.iterdir()), [])
        self.assertEqual(self.receive(self.prefix + self.key).returncode, 0)

    def test_concurrent_conflicting_keys_have_exactly_one_winner(self):
        candidates = [self.key, os.urandom(32)]
        with ThreadPoolExecutor(max_workers=2) as pool:
            results = list(pool.map(self.receive, [self.prefix + key for key in candidates]))
        winners = [index for index, result in enumerate(results) if result.returncode == 0]
        self.assertEqual(len(winners), 1)
        self.assertTrue(hmac.compare_digest((self.directory / 'challenge.key').read_bytes(),
                                            candidates[winners[0]]))

    def test_destination_symlink_is_rejected(self):
        outside = self.directory / 'other'
        outside.write_bytes(self.key)
        outside.chmod(0o600)
        (self.directory / 'challenge.key').symlink_to(outside)
        result = self.receive(self.prefix + self.key)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(len(result.stdout), 32)

    def test_kill_after_link_before_directory_sync_requires_new_receipt(self):
        # Inject process death on the directory fsync. The file is already linked.
        fault = """
import os, runpy, signal, stat, sys
receive = runpy.run_path(sys.argv[1])['receive']
sync = os.fsync
def interrupt_directory(fd):
    if stat.S_ISDIR(os.fstat(fd).st_mode):
        os.kill(os.getpid(), signal.SIGKILL)
    sync(fd)
os.fsync = interrupt_directory
receive(sys.argv[2], bytes.fromhex(sys.argv[3]))
"""
        result = subprocess.run([sys.executable, '-I', '-c', fault, RECEIVER, self.directory,
                                 self.binding.hex()], input=self.prefix + self.key, capture_output=True, timeout=3)
        self.assertLess(result.returncode, 0)
        self.assertEqual(len(result.stdout), 32)
        self.assertTrue(hmac.compare_digest((self.directory / 'challenge.key').read_bytes(), self.key))
        fresh = DOMAIN + self.binding + os.urandom(32)
        retried = self.receive(fresh + self.key)
        self.assertEqual(retried.returncode, 0)
        self.assertEqual(retried.stdout[-32:], hmac.digest(self.key, fresh, hashlib.sha256))
