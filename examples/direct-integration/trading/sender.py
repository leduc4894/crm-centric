"""Synthetic trading event outbox. Delivery is not implemented yet."""
import contextlib
import datetime
import hashlib
import hmac
import json
import math
import re
import sqlite3
import uuid

MAX_BODY = 256 * 1024
EVENT_ID = re.compile(r'[A-Za-z0-9._:-]{1,128}\Z')
EMAIL = re.compile(r'[^\s@]+@[^\s@]+\.[^\s@]+\Z')


def _unique(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError('duplicate JSON property')
        result[key] = value
    return result


def _validate(body):
    if not isinstance(body, bytes) or len(body) > MAX_BODY:
        raise ValueError('invalid event size')
    try:
        event = json.loads(body.decode('utf-8'), object_pairs_hook=_unique,
                           parse_constant=lambda _: (_ for _ in ()).throw(ValueError('invalid number')))
        if set(event) != {'specversion', 'id', 'source', 'type', 'time', 'data'}:
            raise ValueError('invalid event envelope')
        if event['specversion'] != '1.0' or not isinstance(event['id'], str) or not EVENT_ID.fullmatch(event['id']):
            raise ValueError('invalid event identity')
        if not all(isinstance(event[k], str) and event[k] for k in ('source', 'type', 'time')):
            raise ValueError('invalid event metadata')
        stamp = datetime.datetime.fromisoformat(event['time'].replace('Z', '+00:00'))
        if stamp.tzinfo is None or 'T' not in event['time']:
            raise ValueError('invalid event time')
        data = event['data']
        if not isinstance(data, dict) or set(data) != {'email', 'lot'} or not isinstance(data['email'], str) or not EMAIL.fullmatch(data['email']):
            raise ValueError('invalid event data')
        if isinstance(data['lot'], bool) or not isinstance(data['lot'], (int, float)) or not math.isfinite(data['lot']):
            raise ValueError('invalid lot')
        return event
    except (UnicodeError, json.JSONDecodeError, TypeError, KeyError, AttributeError, OverflowError) as exc:
        raise ValueError('invalid event') from exc


def create_event(event_id, source, event_type, occurred_at, data):
    body = json.dumps({'specversion': '1.0', 'id': event_id, 'source': source,
                       'type': event_type, 'time': occurred_at, 'data': data},
                      ensure_ascii=False, separators=(',', ':'), allow_nan=False).encode('utf-8')
    _validate(body)
    return body


def _connect(path):
    connection = sqlite3.connect(path)
    connection.execute('PRAGMA journal_mode=WAL')
    connection.execute('PRAGMA synchronous=FULL')
    connection.execute('CREATE TABLE IF NOT EXISTS outbox (id TEXT PRIMARY KEY, body BLOB NOT NULL)')
    return connection


def enqueue(path, body):
    event_id = _validate(body)['id']
    with contextlib.closing(_connect(path)) as db, db:
        db.execute('INSERT OR IGNORE INTO outbox (id, body) VALUES (?, ?)', (event_id, body))
        if db.execute('SELECT body FROM outbox WHERE id = ?', (event_id,)).fetchone()[0] != body:
            raise ValueError('event identity conflict')


def pending(path):
    with contextlib.closing(_connect(path)) as db:
        return db.execute('SELECT id, body FROM outbox ORDER BY rowid').fetchall()


def sign(key, connection_id, key_id, timestamp, event_id, schema_version, body):
    """Sign the exact protocol framing and bytes for one delivery attempt."""
    try:
        canonical = str(uuid.UUID(connection_id)) == connection_id
    except (ValueError, AttributeError, TypeError):
        canonical = False
    if (not canonical or not isinstance(key, bytes) or len(key) != 32
            or not isinstance(key_id, str) or not re.fullmatch(r'[A-Za-z0-9_-]{1,64}', key_id)
            or type(timestamp) is not int or timestamp < 0
            or not isinstance(event_id, str) or not EVENT_ID.fullmatch(event_id)
            or type(schema_version) is not int or not 1 <= schema_version <= 999999999
            or not isinstance(body, bytes) or len(body) > MAX_BODY):
        raise ValueError('invalid signing input')
    prefix = ('crm-direct-webhook-v1\nPOST\n/api/v1/integrations/direct-events\n'
              f'{connection_id}\n{key_id}\n{timestamp}\n{event_id}\n{schema_version}\n').encode('utf-8')
    return 'v1=' + hmac.new(key, prefix + body, hashlib.sha256).hexdigest()
