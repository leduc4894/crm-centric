import concurrent.futures
import importlib.util
import pathlib
import sqlite3
import tempfile
import unittest

PATH = pathlib.Path(__file__).resolve().parents[2] / 'examples/direct-integration/lms/receiver.py'
spec = importlib.util.spec_from_file_location('lms_receiver', PATH)
receiver = importlib.util.module_from_spec(spec)
spec.loader.exec_module(receiver)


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
        self.assertEqual(receiver.count_effects(self.store), 1)

    def test_changed_body_conflicts_and_namespaces_are_isolated(self):
        args = (self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant')
        self.assertEqual(receiver.apply(*args, self.body), 200)
        self.assertEqual(receiver.apply(*args, self.body + b' '), 409)
        self.assertEqual(receiver.apply(self.store, self.checkpoint, 'tenant-b', self.action, 'POST', '/actions/grant', self.body), 200)
        self.assertEqual(receiver.count_effects(self.store), 2)

    def test_old_store_backup_is_fenced_after_effect(self):
        backup = pathlib.Path(self.tmp.name) / 'old.sqlite'
        with sqlite3.connect(self.store) as source, sqlite3.connect(backup) as destination:
            source.backup(destination)
        self.assertEqual(receiver.apply(self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body), 200)
        self.assertEqual(receiver.apply(backup, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body), 503)
        self.assertEqual(receiver.count_effects(backup), 0)

    def test_restart_same_action_returns_success_without_second_effect(self):
        args = (self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body)
        self.assertEqual(receiver.apply(*args), 200)
        self.assertEqual(receiver.apply(*args), 200)
        self.assertEqual(receiver.count_effects(self.store), 1)

    def test_effect_persists_enrollment_details(self):
        self.assertEqual(receiver.apply(self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body), 200)
        with sqlite3.connect(self.store) as db:
            effect = db.execute('SELECT email, course_id FROM effects WHERE namespace=? AND action=?', ('tenant-a', self.action)).fetchone()
        self.assertEqual(effect, ('person@example.invalid', 'course-1'))

    def test_missing_checkpoint_fails_closed(self):
        self.checkpoint.unlink()
        self.assertEqual(receiver.apply(self.store, self.checkpoint, 'tenant-a', self.action, 'POST', '/actions/grant', self.body), 503)
        self.assertEqual(receiver.count_effects(self.store), 0)


if __name__ == '__main__':
    unittest.main()
