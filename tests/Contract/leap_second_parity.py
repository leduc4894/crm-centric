"""Test-only checks for the independently maintained runtime leap-second tables."""
import datetime
import re


def _days(text, table_pattern, entry_pattern, convert):
    match = re.search(table_pattern, text, re.DOTALL)
    if not match:
        raise ValueError('leap-second table not found')
    table = match.group(1)
    entries = re.findall(entry_pattern, table)
    if re.sub(r'[\s,]', '', re.sub(entry_pattern, '', table)):
        raise ValueError('invalid leap-second table entry')
    if not entries:
        raise ValueError('empty leap-second table')
    days = []
    for entry in entries:
        day = convert(entry)
        datetime.date.fromisoformat(day)
        days.append(day)
    if len(days) != len(set(days)):
        raise ValueError('duplicate leap-second date')
    return set(days)


def parse_server_days(text):
    return _days(text, r'PositiveLeapDays\s*=\s*\[(.*?)\]\s*;', r'\b\d{8}\b',
                 lambda value: f'{value[:4]}-{value[4:6]}-{value[6:]}')


def parse_client_days(text):
    return _days(text, r'leapDays\s*=\s*new Set\(\[(.*?)\]\)', r"['\"](\d{4}-\d{2}-\d{2})['\"]", lambda value: value)


def assert_days_match(server, client):
    if not server or server != client:
        raise AssertionError(f'leap-second tables differ: server-only={sorted(server - client)}, client-only={sorted(client - server)}')
