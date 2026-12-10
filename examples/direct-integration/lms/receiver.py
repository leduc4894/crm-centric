"""Local example store; the separate checkpoint must not share its backup domain."""
import contextlib
import fcntl
import hashlib
import json
import os
import pathlib
import re
import sqlite3
import sys
import uuid


def _open(path):
    db = sqlite3.connect(pathlib.Path(path).resolve().as_uri() + '?mode=rw', uri=True, timeout=20)
    db.execute('PRAGMA synchronous=FULL')
    return db


def initialize(store, checkpoint):
    """Initialize fresh, distinct stores; never overwrite an existing store."""
    if pathlib.Path(store).resolve() == pathlib.Path(checkpoint).resolve():
        raise ValueError('checkpoint must be separate')
    for path in (store, checkpoint):
        fd = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
        os.close(fd)
    identity = str(uuid.uuid4())
    with contextlib.closing(_open(store)) as db, db:
        db.execute('PRAGMA journal_mode=WAL')
        db.executescript('CREATE TABLE meta (identity TEXT NOT NULL, seq INTEGER NOT NULL);'
                         'CREATE TABLE dedup (namespace TEXT NOT NULL, action TEXT NOT NULL, method TEXT NOT NULL, path TEXT NOT NULL, digest BLOB NOT NULL, PRIMARY KEY(namespace,action));'
                         'CREATE TABLE effects (namespace TEXT NOT NULL, action TEXT NOT NULL, email TEXT NOT NULL, course_id TEXT NOT NULL, PRIMARY KEY(namespace,action));')
        db.execute('INSERT INTO meta VALUES (?, 0)', (identity,))
    with contextlib.closing(_open(checkpoint)) as db, db:
        db.execute('PRAGMA journal_mode=WAL')
        db.execute('CREATE TABLE checkpoint (identity TEXT NOT NULL, seq INTEGER NOT NULL)')
        db.execute('INSERT INTO checkpoint VALUES (?, 0)', (identity,))


def _unique(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError('duplicate property')
        result[key] = value
    return result


def apply(store, checkpoint, namespace, action, method, path, body):
    try:
        if not namespace or str(uuid.UUID(action)) != action or not isinstance(body, bytes) or len(body) > 262144:
            return 400
        lock_path = str(checkpoint) + '.lock'
        with open(lock_path, 'a+b') as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            with contextlib.closing(_open(store)) as db, contextlib.closing(_open(checkpoint)) as fence:
                db.execute('BEGIN IMMEDIATE')
                local = db.execute('SELECT identity, seq FROM meta').fetchone()
                remote = fence.execute('SELECT identity, seq FROM checkpoint').fetchone()
                if local is None or local != remote:
                    return 503
                digest = hashlib.sha256(body).digest()
                prior = db.execute('SELECT method, path, digest FROM dedup WHERE namespace=? AND action=?', (namespace, action)).fetchone()
                if prior is not None:
                    return 200 if prior == (method, path, digest) else 409
                if method != 'POST' or path != '/actions/grant':
                    return 400
                data = json.loads(body, object_pairs_hook=_unique)
                if (not isinstance(data, dict) or set(data) != {'email', 'courseId'}
                        or not all(isinstance(data[k], str) and data[k] for k in data)
                        or not re.fullmatch(r'[^\s@]+@[^\s@]+\.[^\s@]+', data['email'])):
                    return 400
                # Advancing the independent fence first makes a crash fail closed.
                fence.execute('UPDATE checkpoint SET seq = seq + 1')
                fence.commit()
                db.execute('UPDATE meta SET seq = seq + 1')
                db.execute('INSERT INTO dedup VALUES (?, ?, ?, ?, ?)', (namespace, action, method, path, digest))
                db.execute('INSERT INTO effects VALUES (?, ?, ?, ?)', (namespace, action, data['email'], data['courseId']))
                db.commit()
                return 200
    except (ValueError, TypeError, UnicodeError, json.JSONDecodeError, RecursionError):
        return 400
    except (sqlite3.Error, OSError):
        return 503



def create_server(address, cert, private_key, store, checkpoint, credentials):
    import hmac
    import ssl
    from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

    if not isinstance(credentials, dict) or not credentials or any(not isinstance(key, str) or not key or not isinstance(value, str) or not value for key, value in credentials.items()):
        raise ValueError('invalid credential mapping')

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def respond(self, status, reason):
            correlation = None if status == 200 else str(uuid.uuid4())
            payload = (b'{"status":"granted"}' if status == 200 else
                       json.dumps({'reason': reason, 'correlationId': correlation}, separators=(',', ':')).encode())
            try:
                self.send_response(status)
                if correlation is not None:
                    self.send_header('X-Correlation-Id', correlation)
                self.send_header('Content-Type', 'application/json')
                self.send_header('Content-Length', str(len(payload)))
                self.end_headers()
                if getattr(self, 'command', None) != 'HEAD':
                    self.wfile.write(payload)
            except OSError:
                self.io_error()

        @staticmethod
        def io_error():
            print(json.dumps({'reason': 'RECEIVER_IO_ERROR', 'correlationId': str(uuid.uuid4())}), file=sys.stderr, flush=True)

        def send_error(self, code, message=None, explain=None):
            self.respond(405 if code == 501 else code,
                         'METHOD_NOT_ALLOWED' if code == 501 else 'REQUEST_INVALID')

        def wrong_method(self):
            self.respond(405, 'METHOD_NOT_ALLOWED')

        do_GET = do_HEAD = do_PUT = do_PATCH = do_DELETE = do_OPTIONS = wrong_method

        def do_POST(self):
            keys = self.headers.get_all('X-API-Key', [])
            namespace = None
            if len(keys) == 1:
                for candidate, mapped in credentials.items():
                    if hmac.compare_digest(keys[0].encode('utf-8'), candidate.encode('utf-8')):
                        namespace = mapped
            if namespace is None:
                return self.respond(401, 'AUTH_INVALID')
            ids = self.headers.get_all('Idempotency-Key', [])
            lengths = self.headers.get_all('Content-Length', [])
            types = self.headers.get_all('Content-Type', [])
            if (len(ids) != 1 or len(lengths) != 1 or len(types) != 1 or types[0] != 'application/json'
                    or self.headers.get_all('Transfer-Encoding', []) or not lengths[0].isascii() or not lengths[0].isdigit()):
                return self.respond(400, 'REQUEST_INVALID')
            digits = lengths[0].lstrip('0') or '0'
            if len(digits) > 6:
                return self.respond(413, 'PAYLOAD_TOO_LARGE')
            size = int(digits)
            if size > 262144:
                return self.respond(413, 'PAYLOAD_TOO_LARGE')
            self.connection.settimeout(10)
            try:
                body = self.rfile.read(size)
            except OSError:
                self.io_error()
                return
            if len(body) != size:
                return self.respond(400, 'REQUEST_INVALID')
            status = apply(store, checkpoint, namespace, ids[0], 'POST', self.path, body)
            self.respond(status, {400: 'REQUEST_INVALID', 409: 'ACTION_CONFLICT', 503: 'STORE_UNAVAILABLE'}.get(status, 'ACCEPTED'))

    server = ThreadingHTTPServer(address, Handler)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(cert, private_key)
    server.socket = context.wrap_socket(server.socket, server_side=True)
    return server


def main(argv=None):
    import argparse
    import stat
    import sys
    parser = argparse.ArgumentParser(description='Synthetic LMS receiver')
    parser.add_argument('command', choices=('initialize', 'serve'))
    parser.add_argument('--config', required=True)
    args = parser.parse_args(argv)
    try:
        with open(args.config, encoding='utf-8') as stream:
            config = json.load(stream, object_pairs_hook=_unique)
        if args.command == 'initialize':
            initialize(config['store'], config['checkpoint'])
            print('INITIALIZED', flush=True)
            return 0
        descriptor = os.open(config['credentials_file'], os.O_RDONLY | os.O_NOFOLLOW)
        with os.fdopen(descriptor, 'r', encoding='utf-8') as stream:
            info = os.fstat(stream.fileno())
            if not stat.S_ISREG(info.st_mode) or info.st_mode & 0o077:
                raise ValueError('invalid credential permissions')
            credentials = json.load(stream, object_pairs_hook=_unique)
        server = create_server((config['host'], config['port']), config['certificate'], config['private_key'], config['store'], config['checkpoint'], credentials)
        print('READY', server.server_port, flush=True)
        with server:
            server.serve_forever()
        return 0
    except (OSError, ValueError, TypeError, KeyError, sqlite3.Error, RecursionError):
        print(json.dumps({'reason': 'RECEIVER_FAILED', 'correlationId': str(uuid.uuid4())}), file=sys.stderr)
        return 1


if __name__ == '__main__':
    raise SystemExit(main())
