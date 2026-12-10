"""Independent, synthetic HTTPS receiver; its durable store is never shared with CRM.

This fixture models receiver_permanent_dedup_v1. It deliberately retains rows for
its lifetime and has no TTL/purge endpoint. It is test evidence, not a receiver
implementation or proof of production backup/restore.
"""
import hashlib
import os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import sqlite3
import socket
import ssl
import sys
import time
import uuid

DB, CERT, KEY = sys.argv[1:]
with sqlite3.connect(DB) as db:
    db.execute('PRAGMA journal_mode=WAL')
    db.execute('PRAGMA synchronous=FULL')
    db.execute('CREATE TABLE IF NOT EXISTS dedup(namespace TEXT NOT NULL, action TEXT NOT NULL, method TEXT NOT NULL, path TEXT NOT NULL, digest BLOB NOT NULL, PRIMARY KEY(namespace,action))')
    db.execute('CREATE TABLE IF NOT EXISTS effects(namespace TEXT NOT NULL, action TEXT NOT NULL, PRIMARY KEY(namespace,action))')
    db.execute('CREATE TABLE IF NOT EXISTS requests(namespace TEXT NOT NULL, action TEXT NOT NULL)')

class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_): pass

    def do_POST(self):
        namespace = {'fixture-a':'tenant-a','fixture-b':'tenant-b'}.get(self.headers.get('X-API-Key'))
        if namespace is None:
            self.send_response(401); self.end_headers(); return
        action = self.headers.get('Idempotency-Key', '')
        try:
            if str(uuid.UUID(action)) != action or self.path != '/action': raise ValueError()
            size = int(self.headers.get('Content-Length', '-1'))
            if not 0 <= size <= 262144: raise ValueError()
        except (ValueError, OverflowError):
            self.send_response(400); self.end_headers(); return
        payload = self.rfile.read(size)
        digest = hashlib.sha256(payload).digest()
        try:
            with sqlite3.connect(DB,timeout=8,isolation_level=None) as db:
                db.execute('PRAGMA synchronous=FULL')
                db.execute('BEGIN IMMEDIATE')
                db.execute('INSERT INTO requests VALUES(?,?)',(namespace,action))
                prior = db.execute('SELECT method,path,digest FROM dedup WHERE namespace=? AND action=?',(namespace,action)).fetchone()
                if prior is not None:
                    status = 200 if prior == ('POST','/action',digest) else 409
                else:
                    db.execute('INSERT INTO dedup VALUES(?,?,?,?,?)',(namespace,action,'POST','/action',digest))
                    db.execute('INSERT INTO effects VALUES(?,?)',(namespace,action))
                    status = 200
                db.execute('COMMIT')
        except sqlite3.Error:
            status = 503
        if status == 200 and prior is None and os.environ.get('CRM_FIXTURE_FIRST_TIMEOUT') == '1':
            time.sleep(12)
        if status == 200 and (self.headers.get('X-Fixture-Drop-Ack') == '1' or (prior is None and os.environ.get('CRM_FIXTURE_FIRST_DROP_ACK') == '1')):
            self.connection.shutdown(socket.SHUT_RDWR)
            self.connection.close()
            return
        self.send_response(status)
        self.send_header('Content-Type','application/json')
        self.end_headers()
        self.wfile.write(b'{}')

server = ThreadingHTTPServer(('127.0.0.1',0),Handler)
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain(CERT,KEY)
server.socket = context.wrap_socket(server.socket,server_side=True)
print('READY',server.server_port,flush=True)
server.serve_forever()
