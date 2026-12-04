import pathlib
import unittest

from tests.Contract import leap_second_parity

ROOT = pathlib.Path(__file__).resolve().parents[2]


class LeapSecondParityTests(unittest.TestCase):
    def test_both_runtime_tables_match(self):
        server = (ROOT / 'src/Platform.Infrastructure/Integrations/DirectEventEnvelope.cs').read_text()
        client = (ROOT / 'apps/crm-web/src/contacts/eventTimestamp.ts').read_text()
        server_days = leap_second_parity.parse_server_days(server)
        client_days = leap_second_parity.parse_client_days(client)
        self.assertIn('2016-12-31', server_days)
        leap_second_parity.assert_days_match(server_days, client_days)

    def test_mismatch_is_rejected(self):
        with self.assertRaises(AssertionError):
            leap_second_parity.assert_days_match({'2016-12-31'}, {'2016-12-31', '2099-12-31'})

    def test_missing_duplicate_and_invalid_tables_are_rejected(self):
        for parser, text in (
            (leap_second_parity.parse_server_days, 'missing'),
            (leap_second_parity.parse_server_days, 'PositiveLeapDays = [20161231, 20161231];'),
            (leap_second_parity.parse_server_days, 'PositiveLeapDays = [20161331];'),
            (leap_second_parity.parse_server_days, 'PositiveLeapDays = [20161231, 123];'),
            (leap_second_parity.parse_client_days, 'missing'),
            (leap_second_parity.parse_client_days, "leapDays = new Set(['2016-12-31','2016-12-31']);"),
            (leap_second_parity.parse_client_days, "leapDays = new Set(['2016-13-31']);"),
            (leap_second_parity.parse_client_days, "leapDays = new Set(['2016-12-31','bad']);"),
        ):
            with self.subTest(text=text), self.assertRaises(ValueError):
                parser(text)
