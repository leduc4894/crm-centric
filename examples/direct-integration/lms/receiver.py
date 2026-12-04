"""Local example store; the separate checkpoint must not share its backup domain."""
import contextlib
import fcntl
import hashlib
import json
import os
import pathlib
import sqlite3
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
        db.executescript('CREATE TABLE meta (identity TEXT NOT NULL, seq INTEGER NOT NULL);'
                         'CREATE TABLE dedup (namespace TEXT NOT NULL, action TEXT NOT NULL, method TEXT NOT NULL, path TEXT NOT NULL, digest BLOB NOT NULL, PRIMARY KEY(namespace,action));'
                         'CREATE TABLE effects (namespace TEXT NOT NULL, action TEXT NOT NULL, email TEXT NOT NULL, course_id TEXT NOT NULL, PRIMARY KEY(namespace,action));')
        db.execute('INSERT INTO meta VALUES (?, 0)', (identity,))
    with contextlib.closing(_open(checkpoint)) as db, db:
        db.execute('CREATE TABLE checkpoint (identity TEXT NOT NULL, seq INTEGER NOT NULL)')
        db.execute('INSERT INTO checkpoint VALUES (?, 0)', (identity,))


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
                data = json.loads(body)
                if not isinstance(data, dict) or set(data) != {'email', 'courseId'} or not all(isinstance(data[k], str) and data[k] for k in data):
                    return 400
                # Advancing the independent fence first makes a crash fail closed.
                fence.execute('UPDATE checkpoint SET seq = seq + 1')
                fence.commit()
                db.execute('UPDATE meta SET seq = seq + 1')
                db.execute('INSERT INTO dedup VALUES (?, ?, ?, ?, ?)', (namespace, action, method, path, digest))
                db.execute('INSERT INTO effects VALUES (?, ?, ?, ?)', (namespace, action, data['email'], data['courseId']))
                db.commit()
                return 200
    except (ValueError, TypeError, UnicodeError, json.JSONDecodeError):
        return 400
    except (sqlite3.Error, OSError):
        return 503


def count_effects(store):
    with contextlib.closing(_open(store)) as db:
        return db.execute('SELECT count(*) FROM effects').fetchone()[0]
