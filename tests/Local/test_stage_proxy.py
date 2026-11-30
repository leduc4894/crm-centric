import os
from pathlib import Path
import shutil
import socket
import subprocess
import tempfile
import time
import unittest
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parents[2]

@unittest.skipUnless(shutil.which('caddy'), 'Caddy is required for the stage proxy smoke test')
class StageProxyTests(unittest.TestCase):
    def test_installation_routes_require_auth_and_gate_is_not_proxied(self):
        with socket.socket() as sock:
            sock.bind(('127.0.0.1', 0)); port=sock.getsockname()[1]
        source=(ROOT/'infra/stage/Caddyfile').read_text()
        for host in ('crmdemo.ducinvest.com','authdemo.ducinvest.com','moduledemo.ducinvest.com'):
            source=source.replace(host+' {',f'http://{host}:{port} {{\n    bind 127.0.0.1',1)
        with tempfile.TemporaryDirectory() as tmp:
            config=Path(tmp)/'Caddyfile'; config.write_text('{\n    admin off\n}\n'+source)
            with open(os.devnull,'w') as sink:
                process=subprocess.Popen(['caddy','run','--config',str(config),'--adapter','caddyfile'],stdout=sink,stderr=sink)
                def status(path,method='GET'):
                    request=urllib.request.Request(f'http://127.0.0.1:{port}'+path,method=method,headers={'Host':'crmdemo.ducinvest.com'})
                    try:
                        with urllib.request.urlopen(request,timeout=3) as response: return response.status
                    except urllib.error.HTTPError as error: return error.code
                try:
                    for _ in range(50):
                        try: status('/'); break
                        except urllib.error.URLError: time.sleep(.1)
                    target='11111111-1111-4111-8111-111111111111'
                    for method,path in [('GET','/api/v1/integrations/installations'),('POST','/api/v1/integrations/installations'),
                        ('GET',f'/api/v1/integrations/installations/{target}'),('POST',f'/api/v1/integrations/installations/{target}/approvals')]:
                        with self.subTest(method=method,path=path): self.assertEqual(401,status(path,method))
                    self.assertEqual(404,status('/api/v1/integrations/authorization-checks','POST'))
                    self.assertEqual(404,status('/api/v1/integrations/installations/invalid'))
                finally:
                    process.terminate()
                    try: process.wait(timeout=5)
                    except subprocess.TimeoutExpired: process.kill(); process.wait()

if __name__ == '__main__': unittest.main()
