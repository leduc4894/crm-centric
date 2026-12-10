"""TLS proxy for fault injection: drop the first committed receiver response."""
import hashlib
import json
import socket
import socketserver
import ssl
import sys
import threading

cert, key, authority, target_port, evidence, mode = sys.argv[1:]
target_port = int(target_port)
lock = threading.Lock()
requests = 0
client_context = ssl.create_default_context(cafile=authority)


class Handler(socketserver.BaseRequestHandler):
    def handle(self):
        global requests
        self.request.settimeout(20)
        data = b''
        while b'\r\n\r\n' not in data:
            data += self.request.recv(4096)
            if len(data) > 16384 or not data:
                return
        head, body = data.split(b'\r\n\r\n', 1)
        headers = {}
        for line in head.split(b'\r\n')[1:]:
            name, value = line.split(b':', 1)
            headers[name.lower()] = value.strip()
        length = int(headers[b'content-length'])
        while len(body) < length:
            chunk = self.request.recv(length - len(body))
            if not chunk:
                return
            body += chunk
        with socket.create_connection(('127.0.0.1', target_port), timeout=20) as raw:
            with client_context.wrap_socket(raw, server_hostname='demo.example.net') as destination:
                destination.sendall(head + b'\r\n\r\n' + body)
                response = b''
                while True:
                    chunk = destination.recv(4096)
                    if not chunk:
                        break
                    response += chunk
        if not response.startswith(b'HTTP/1.0 200 '):
            self.request.sendall(response)
            return
        with lock:
            requests += 1
            first = requests == 1
            with open(evidence, 'a', encoding='utf-8') as out:
                out.write(json.dumps({'id': headers[b'idempotency-key'].decode('ascii'), 'digest': hashlib.sha256(body).hexdigest()}) + '\n')
        if first and mode in ('invalid', 'accepted'):
            payload = b'{"status":"queued"}' if mode == 'invalid' else b'{"status":"granted"}'
            status = b'200 OK' if mode == 'invalid' else b'202 Accepted'
            self.request.sendall(b'HTTP/1.0 ' + status + b'\r\nContent-Type: application/json\r\nContent-Length: ' + str(len(payload)).encode('ascii') + b'\r\n\r\n' + payload)
        elif mode == 'pass' or not first:
            self.request.sendall(response)


class Server(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True


with Server(('127.0.0.1', 0), Handler) as server:
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(cert, key)
    server.socket = context.wrap_socket(server.socket, server_side=True)
    print('READY', server.server_address[1], flush=True)
    server.serve_forever()
