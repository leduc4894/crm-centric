"""Send synthetic duplicate events concurrently, reporting only receipts."""
import concurrent.futures
import http.client
import importlib.util
import json
import pathlib
import ssl
import sys
import time
import urllib.parse

script, address, connection, secret_file, ca_file = sys.argv[1:]
spec = importlib.util.spec_from_file_location('trading_sender', script)
sender = importlib.util.module_from_spec(spec)
spec.loader.exec_module(sender)
key = pathlib.Path(secret_file).read_bytes()
body = sender.create_event('concurrent-1', 'trading', 'example.trading.threshold-reached.v1', '2026-12-04T12:00:00Z', {'email': 'person@example.invalid', 'lot': 10})
url = urllib.parse.urlsplit(address)
context = ssl.create_default_context(cafile=ca_file)


def send(_, payload=body):
    now = int(time.time())
    signature = sender.sign(key, connection, 'synthetic', now, 'concurrent-1', 1, payload)
    headers = {'Content-Type': 'application/cloudevents+json', 'X-Connection-Id': connection,
               'X-Webhook-Key-Id': 'synthetic', 'X-Event-Id': 'concurrent-1',
               'X-Event-Timestamp': str(now), 'X-Event-Schema-Version': '1', 'X-Event-Signature': signature}
    conn = http.client.HTTPSConnection(url.hostname, url.port, context=context, timeout=60)
    try:
        conn.request('POST', '/api/v1/integrations/direct-events', payload, headers)
        response = conn.getresponse()
        if response.status != 202:
            return {'error': response.status, 'reason': json.loads(response.read()).get('reasonToken', 'UNKNOWN')}
        receipt = json.loads(response.read())
        return {'id': receipt['inboxId'], 'status': receipt['status']}
    finally:
        conn.close()


with concurrent.futures.ThreadPoolExecutor(max_workers=100) as pool:
    receipts = list(pool.map(send, range(100)))
changed = sender.create_event('concurrent-1', 'trading', 'example.trading.threshold-reached.v1', '2026-12-04T12:00:00Z', {'email': 'person@example.invalid', 'lot': 11})
print(json.dumps({'receipts': receipts, 'conflict': send(0, changed)}, separators=(',', ':')))
