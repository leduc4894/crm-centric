import json
import os
from pathlib import Path
import subprocess
import tempfile
import time
import ssl
import urllib.request
import urllib.error
import uuid
import unittest

ROOT = Path(__file__).resolve().parents[2]

class DemoModuleImageTests(unittest.TestCase):
    def test_image_builds_only_independent_module_with_locked_dependencies(self):
        dockerfile=(ROOT/'infra/docker/DemoModule.Dockerfile').read_text()
        self.assertIn('dotnet restore examples/demo-module/DemoModule.csproj --locked-mode',dockerfile)
        self.assertIn('USER 10001:10001',dockerfile)
        self.assertNotIn('src/Platform.',dockerfile)
        project=(ROOT/'examples/demo-module/DemoModule.csproj').read_text()
        self.assertNotIn('ProjectReference',project)

    @unittest.skipUnless(os.environ.get('DEMO_MODULE_IMAGE'), 'requires the locally built demo module image')
    def test_missing_credential_fails_closed(self):
        result=subprocess.run(['docker','run','--rm','--network','none',os.environ['DEMO_MODULE_IMAGE']],capture_output=True,text=True,timeout=40)
        self.assertNotEqual(0,result.returncode)
        diagnostic=json.loads(result.stderr.strip())
        self.assertEqual('DEMO_CONFIGURATION_INVALID',diagnostic['reasonToken'])
        self.assertTrue(diagnostic['correlationId'])

    @unittest.skipUnless(os.environ.get('DEMO_MODULE_IMAGE') and os.geteuid() == 0, 'requires local image and root for temporary fixture ownership')
    def test_isolated_https_module_denies_actions_without_gate(self):
        with tempfile.TemporaryDirectory() as directory:
            directory=Path(directory); os.chmod(directory,0o755)
            cert=directory/'cert.pem'; key=directory/'key.pem'; challenge=directory/'challenge'
            subprocess.run(['openssl','req','-x509','-newkey','rsa:2048','-nodes','-days','1','-subj','/CN=127.0.0.1',
                '-addext','subjectAltName=IP:127.0.0.1','-keyout',str(key),'-out',str(cert)],check=True,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,timeout=20)
            challenge.write_bytes(os.urandom(32))
            for file in (cert,key,challenge): os.chown(file,10001,10001); os.chmod(file,0o600)
            name='crm-module-test-'+uuid.uuid4().hex
            command=['docker','run','-d','--name',name,'--read-only','--tmpfs','/tmp:rw,noexec,nosuid,size=16m',
                '-p','127.0.0.1::8443','-v',f'{directory}:/run/fixture:ro',
                '-e','DemoModule__ModuleId=com.example.demo','-e','DemoModule__InstallationId='+str(uuid.uuid4()),
                '-e','DemoModule__ManifestHash='+'a'*64,'-e','DemoModule__ChallengeKeyFile=/run/fixture/challenge',
                '-e','ASPNETCORE_Kestrel__Certificates__Default__Path=/run/fixture/cert.pem',
                '-e','ASPNETCORE_Kestrel__Certificates__Default__KeyPath=/run/fixture/key.pem',os.environ['DEMO_MODULE_IMAGE']]
            try:
                subprocess.run(command,check=True,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,timeout=30)
                endpoint=subprocess.run(['docker','port',name,'8443/tcp'],check=True,capture_output=True,text=True,timeout=10).stdout.strip()
                port=int(endpoint.rsplit(':',1)[1]); context=ssl.create_default_context(cafile=str(cert))
                for attempt in range(60):
                    try:
                        with urllib.request.urlopen(f'https://127.0.0.1:{port}/health',context=context,timeout=3) as response:
                            self.assertEqual({'status':'ok'},json.load(response))
                        break
                    except (urllib.error.URLError,ConnectionError): time.sleep(.2)
                else: self.fail('HTTPS module did not become ready')
                request=urllib.request.Request(f'https://127.0.0.1:{port}/api/v1/actions/echo',data=b'{}',method='POST')
                with self.assertRaises(urllib.error.HTTPError) as error: urllib.request.urlopen(request,context=context,timeout=5)
                self.assertEqual(503,error.exception.code)
                self.assertEqual('INTEGRATION_AUTH_UNAVAILABLE',json.load(error.exception)['reasonToken'])
            finally:
                subprocess.run(['docker','rm','-f',name],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,timeout=20)

if __name__ == '__main__': unittest.main()
