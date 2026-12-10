"""Synthetic trading event sender with a durable local outbox."""
import contextlib
import datetime
import hashlib
import hmac
import http.client
import json
import math
import os
import re
import sqlite3
import stat
import uuid
import urllib.parse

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
        timestamp = event['time']
        match = re.fullmatch(r'[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]+)?(?:[Zz]|[+-]([0-9]{2}):([0-9]{2}))', timestamp)
        if not match or (match.group(1) is not None and (int(match.group(1)) >= 24 or int(match.group(2)) >= 60)):
            raise ValueError('invalid event time')
        stamp = datetime.datetime.fromisoformat(timestamp.replace('z', '+00:00').replace('Z', '+00:00'))
        if stamp.tzinfo is None:
            raise ValueError('invalid event time')
        data = event['data']
        if not isinstance(data, dict) or set(data) != {'email', 'lot'} or not isinstance(data['email'], str) or not EMAIL.fullmatch(data['email']):
            raise ValueError('invalid event data')
        if isinstance(data['lot'], bool) or not isinstance(data['lot'], (int, float)) or not math.isfinite(data['lot']):
            raise ValueError('invalid lot')
        return event
    except (UnicodeError, json.JSONDecodeError, TypeError, KeyError, AttributeError, OverflowError, RecursionError) as exc:
        raise ValueError('invalid event') from exc


def create_event(event_id, source, event_type, occurred_at, data):
    body = json.dumps({'specversion': '1.0', 'id': event_id, 'source': source,
                       'type': event_type, 'time': occurred_at, 'data': data},
                      ensure_ascii=False, separators=(',', ':'), allow_nan=False).encode('utf-8')
    _validate(body)
    return body


def _connect(path):
    try:
        descriptor = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY | os.O_NOFOLLOW, 0o600)
    except FileExistsError:
        pass
    else:
        os.close(descriptor)
    info = os.stat(path, follow_symlinks=False)
    if not stat.S_ISREG(info.st_mode) or info.st_mode & 0o077:
        raise PermissionError('invalid outbox permissions')
    connection = sqlite3.connect(path, timeout=20)
    try:
        connection.execute('PRAGMA journal_mode=WAL')
        connection.execute('PRAGMA synchronous=FULL')
        connection.execute('BEGIN IMMEDIATE')
        connection.execute('CREATE TABLE IF NOT EXISTS outbox (id TEXT PRIMARY KEY, body BLOB NOT NULL)')
        columns = {row[1] for row in connection.execute('PRAGMA table_info(outbox)')}
        for name, definition in (('state', "TEXT NOT NULL DEFAULT 'pending'"),
                                 ('reason', "TEXT NOT NULL DEFAULT 'QUEUED'"),
                                 ('binding', 'TEXT'), ('correlation', 'TEXT'),
                                 ('attempts', 'INTEGER NOT NULL DEFAULT 0'),
                                 ('next_attempt', 'INTEGER NOT NULL DEFAULT 0'),
                                 ('claim_token', 'TEXT'), ('claim_until', 'INTEGER NOT NULL DEFAULT 0')):
            if name not in columns:
                connection.execute(f'ALTER TABLE outbox ADD COLUMN {name} {definition}')
        connection.commit()
        return connection
    except Exception:
        connection.close()
        raise


def enqueue(path, body):
    event_id = _validate(body)['id']
    with contextlib.closing(_connect(path)) as db, db:
        db.execute('INSERT OR IGNORE INTO outbox (id, body) VALUES (?, ?)', (event_id, body))
        if db.execute('SELECT body FROM outbox WHERE id = ?', (event_id,)).fetchone()[0] != body:
            raise ValueError('event identity conflict')


def pending(path):
    with contextlib.closing(_connect(path)) as db:
        return db.execute("SELECT id, body FROM outbox WHERE state = 'pending' ORDER BY rowid").fetchall()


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


def status(path):
    with contextlib.closing(_connect(path)) as db:
        return db.execute('SELECT id, state, reason FROM outbox ORDER BY rowid').fetchall()


def _endpoint(endpoint):
    parsed = urllib.parse.urlsplit(endpoint)
    if (parsed.scheme != 'https' or not parsed.hostname or parsed.username is not None
            or parsed.password is not None or parsed.query or parsed.fragment
            or parsed.path != '/api/v1/integrations/direct-events'
            or any(ord(c) < 33 or ord(c) > 126 for c in endpoint)):
        raise ValueError('invalid HTTPS endpoint')
    try:
        if parsed.port == 0:
            raise ValueError('invalid HTTPS endpoint')
    except ValueError as exc:
        raise ValueError('invalid HTTPS endpoint') from exc
    return parsed


def https_transport(endpoint, headers, body):
    parsed = _endpoint(endpoint)
    conn = http.client.HTTPSConnection(parsed.hostname, parsed.port or 443, timeout=10)
    try:
        conn.request('POST', parsed.path, body=body, headers=headers)
        response = conn.getresponse()
        return response.status, response.read(8193) if response.status == 202 else b''
    finally:
        conn.close()


def deliver(path, config, key, transport=https_transport, timestamp=None):
    import time
    _endpoint(config['endpoint'])
    now = int(time.time()) if timestamp is None else timestamp
    if type(now) is not int or now < 0:
        raise ValueError('invalid delivery time')
    with contextlib.closing(_connect(path)) as db:
        db.execute('BEGIN IMMEDIATE')
        row = db.execute("SELECT id, body, binding, attempts FROM outbox WHERE state = 'pending' AND next_attempt <= ? AND claim_until <= ? ORDER BY rowid LIMIT 1", (now, now)).fetchone()
        if row is None:
            waiting = db.execute("SELECT EXISTS(SELECT 1 FROM outbox WHERE state = 'pending')").fetchone()[0]
            db.commit()
            return 'waiting' if waiting else 'empty'
        event_id, body, pinned, attempts = row
        signature = sign(key, config['connection_id'], config['key_id'], now, event_id, config['schema_version'], body)
        binding = json.dumps([config['endpoint'], config['connection_id'], config['schema_version']], separators=(',', ':'))
        if pinned is not None and pinned != binding:
            raise ValueError('delivery binding changed')
        claim = str(uuid.uuid4())
        db.execute('UPDATE outbox SET binding = ?, claim_token = ?, claim_until = ?, attempts = attempts + 1 WHERE id = ?',
                   (binding, claim, now + 30, event_id))
        # Commit the immutable binding and claim before the request leaves the process.
        db.commit()
        headers = {'Content-Type': 'application/cloudevents+json', 'X-Connection-Id': config['connection_id'],
                   'X-Webhook-Key-Id': config['key_id'], 'X-Event-Id': event_id,
                   'X-Event-Timestamp': str(now), 'X-Event-Schema-Version': str(config['schema_version']),
                   'X-Event-Signature': signature}
        try:
            result = transport(config['endpoint'], headers, body)
            code, response = result if isinstance(result, tuple) and len(result) == 2 else (result, b'')
        except (OSError, TimeoutError, http.client.HTTPException):
            state, reason = 'pending', 'TRANSPORT_UNAVAILABLE'
        else:
            if code == 202:
                try:
                    if not isinstance(response, bytes) or len(response) > 8192:
                        raise ValueError('invalid receipt')
                    receipt = json.loads(response.decode('utf-8'), object_pairs_hook=_unique)
                    inbox = receipt['inboxId']
                    if str(uuid.UUID(inbox)) != inbox or receipt['status'] not in ('accepted', 'duplicate'):
                        raise ValueError('invalid receipt')
                except (ValueError, TypeError, KeyError, AttributeError, UnicodeError, RecursionError):
                    state, reason = 'pending', 'RECEIPT_INVALID'
                else:
                    state, reason = 'delivered', 'ACCEPTED'
            elif type(code) is int and (code in (408, 429) or 500 <= code <= 599):
                state, reason = 'pending', f'HTTP_{code}'
            else:
                state = 'pending' if attempts > 0 or pinned is not None else 'stopped'
                reason = 'OUTCOME_UNKNOWN' if attempts > 0 or pinned is not None else (f'HTTP_{code}' if type(code) is int and 100 <= code <= 599 else 'INVALID_RESPONSE')
        next_attempt = now + min(300, 2 ** min(attempts, 9)) if state == 'pending' else 0
        if state == 'delivered':
            # A valid durable CRM receipt is evidence even if a newer claim exists.
            updated = db.execute("UPDATE outbox SET state = 'delivered', reason = 'ACCEPTED', correlation = ?, next_attempt = 0, claim_token = NULL, claim_until = 0 WHERE id = ? AND binding = ? AND state = 'pending'",
                                 (str(uuid.uuid4()), event_id, binding)).rowcount
        else:
            updated = db.execute("UPDATE outbox SET state = ?, reason = ?, correlation = ?, next_attempt = ?, claim_token = NULL, claim_until = 0 WHERE id = ? AND state = 'pending' AND claim_token = ?",
                                 (state, reason, str(uuid.uuid4()), next_attempt, event_id, claim)).rowcount
        db.commit()
        return state if updated == 1 else 'stale'


def main(argv=None):
    import argparse
    import os
    import stat
    import sys
    parser = argparse.ArgumentParser(description='Synthetic Trading direct-event sender')
    parser.add_argument('command', choices=('enqueue', 'deliver', 'status'))
    parser.add_argument('--db', required=True)
    parser.add_argument('--config')
    args = parser.parse_args(argv)
    try:
        if args.command == 'enqueue':
            enqueue(args.db, sys.stdin.buffer.read(MAX_BODY + 1))
            result = {'state': 'queued'}
        elif args.command == 'status':
            with contextlib.closing(_connect(args.db)) as db:
                rows = db.execute('SELECT id, state, reason, correlation FROM outbox ORDER BY rowid').fetchall()
            result = [{'id': event_id, 'state': state, 'reason': reason, 'correlationId': correlation} for event_id, state, reason, correlation in rows]
        else:
            if not args.config:
                raise ValueError('missing configuration')
            with open(args.config, encoding='utf-8') as stream:
                config = json.load(stream, object_pairs_hook=_unique)
            key_path = config.pop('secret_file')
            descriptor = os.open(key_path, os.O_RDONLY | os.O_NOFOLLOW)
            with os.fdopen(descriptor, 'rb') as stream:
                file_stat = os.fstat(stream.fileno())
                if not stat.S_ISREG(file_stat.st_mode) or file_stat.st_mode & 0o077:
                    raise ValueError('invalid secret permissions')
                secret = stream.read(33)
            result = {'state': deliver(args.db, config, secret)}
        print(json.dumps(result, separators=(',', ':')))
        return 0
    except (OSError, ValueError, TypeError, KeyError, sqlite3.Error, RecursionError):
        print(json.dumps({'reason': 'SENDER_FAILED', 'correlationId': str(uuid.uuid4())}), file=sys.stderr)
        return 1


if __name__ == '__main__':
    raise SystemExit(main())
