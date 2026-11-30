import base64
import hashlib
import json
from pathlib import Path
import shutil
import socket
import subprocess
import tempfile
import time
import unittest
import urllib.error
import urllib.request
import uuid

ROOT=Path(__file__).resolve().parents[2]
MODULE=ROOT/'infra/stage/demo-module'
ORIGIN='https://moduledemo.ducinvest.com'
SCHEMAS=('demo-echo-input.schema.json','demo-echo-output.schema.json')


class DemoStageManifestTests(unittest.TestCase):
    def test_exact_release_matches_signature_scope_and_schemas(self):
        manifest_path=MODULE/'public/manifest.json'
        manifest=json.loads(manifest_path.read_bytes())
        signature=json.loads((MODULE/'public/manifest.json.sig.json').read_bytes())
        trust=json.loads((MODULE/'publisher-entry.json').read_bytes())
        self.assertEqual((signature['algorithm'],signature['keyId']),('Ed25519',trust['keyId']))
        self.assertEqual(trust['moduleId'],manifest['moduleId'])
        self.assertEqual(trust['allowedOrigins'],[ORIGIN])
        self.assertEqual(manifest['baseUrl'],ORIGIN)
        self.assertEqual(manifest['healthUrl'],ORIGIN+'/health')
        self.assertEqual(manifest['capabilities'],['automation.action','health'])
        self.assertEqual(manifest['permissions'],['demo.actions.invoke'])
        self.assertEqual(len(manifest['actions']),1)
        action=manifest['actions'][0]
        self.assertEqual((action['id'],action['entityType'],action['endpoint'],action['requiredScopes']),
                         ('demo.echo.v1','demo.member',ORIGIN+'/api/v1/actions/echo',['demo.actions.invoke']))
        for field,name in zip(('inputSchema','outputSchema'),SCHEMAS):
            content=(ROOT/'docs/contracts'/name).read_bytes()
            self.assertEqual(action[field],{'uri':ORIGIN+'/schemas/'+name,'version':'1','sha256':hashlib.sha256(content).hexdigest()})
        with tempfile.TemporaryDirectory() as tmp:
            key=Path(tmp)/'public.der'
            key.write_bytes(bytes.fromhex('302a300506032b6570032100')+base64.b64decode(trust['publicKey'],validate=True))
            sig=Path(tmp)/'signature'
            sig.write_bytes(base64.urlsafe_b64decode(signature['signature']+'=='))
            def verify(path):
                return subprocess.run(['openssl','pkeyutl','-verify','-pubin','-keyform','DER','-inkey',key,
                                       '-rawin','-in',path,'-sigfile',sig],capture_output=True).returncode
            self.assertEqual(verify(manifest_path),0)
            changed=Path(tmp)/'modified'
            changed.write_bytes(manifest_path.read_bytes()+b' ')
            self.assertNotEqual(verify(changed),0)

    @unittest.skipUnless(shutil.which('caddy'),'Caddy is required for the local route drill')
    def test_public_host_only_exposes_reviewed_bytes_and_closed_status(self):
        source=(ROOT/'infra/stage/Caddyfile').read_text()
        start=source.index('moduledemo.ducinvest.com {')
        with tempfile.TemporaryDirectory() as tmp, socket.socket() as sock:
            sock.bind(('127.0.0.1',0))
            port=sock.getsockname()[1]
            sock.close()
            root=Path(tmp)
            shutil.copytree(MODULE/'public',root/'release')
            (root/'release/schemas').mkdir()
            for name in SCHEMAS:
                shutil.copyfile(ROOT/'docs/contracts'/name,root/'release/schemas'/name)
            source=source[start:].replace('moduledemo.ducinvest.com {',f'http://moduledemo.ducinvest.com:{port} {{\n bind 127.0.0.1',1)
            config=root/'Caddyfile'
            config.write_text('{\n admin off\n}\n'+source.replace('/var/www/crm-demo-module/v1.0.0',str(root/'release')))
            process=subprocess.Popen(['caddy','run','--config',config],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
            def request(path, method='GET'):
                req=urllib.request.Request(f'http://127.0.0.1:{port}'+path,method=method,headers={'Host':'moduledemo.ducinvest.com'})
                try:
                    return urllib.request.urlopen(req,timeout=2)
                except urllib.error.HTTPError as error:
                    return error
            try:
                for attempt in range(50):
                    try:
                        with request('/manifest.json') as response:
                            self.assertEqual(response.status,200)
                        break
                    except urllib.error.URLError:
                        time.sleep(.1)
                for path in ('manifest.json','manifest.json.sig.json',*('schemas/'+name for name in SCHEMAS)):
                    with request('/'+path) as response:
                        self.assertEqual(response.read(),(root/'release'/path).read_bytes())
                ids=set()
                for path,method in (('/health','GET'),('/api/v1/actions/echo','POST'),('/.well-known/crm-installation-challenge','POST')):
                    with request(path,method) as response:
                        self.assertEqual(response.status,503)
                        self.assertEqual(response.headers.get('Cache-Control'),'no-store')
                        body=json.load(response)
                        self.assertEqual(body['reasonToken'],'DEMO_INSTALLATION_PENDING')
                        ids.add(uuid.UUID(body['correlationId']))
                self.assertEqual(len(ids),3)
                for path,method in (('/publisher-entry.json','GET'),('/manifest.json','POST'),('/api/v1/integrations/authorization-checks','POST')):
                    with request(path,method) as response:
                        self.assertEqual(response.status,404)
            finally:
                process.terminate()
                process.wait(timeout=3)
