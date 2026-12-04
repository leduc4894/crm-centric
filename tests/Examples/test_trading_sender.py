import importlib.util
import json
import pathlib
import tempfile
import unittest

PATH = pathlib.Path(__file__).resolve().parents[2] / 'examples/direct-integration/trading/sender.py'
spec = importlib.util.spec_from_file_location('trading_sender', PATH)
sender = importlib.util.module_from_spec(spec)
spec.loader.exec_module(sender)


class TradingSenderTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.db = pathlib.Path(self.temp.name) / 'outbox.sqlite'
        self.body = sender.create_event('event-1', 'trading', 'example.trading.threshold-reached.v1', '2026-12-04T12:00:00Z', {'email': 'person@example.invalid', 'lot': 10})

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
                sender.sign(bytes(range(32)), connection, key_id, timestamp, event_id, version, b'{}')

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
