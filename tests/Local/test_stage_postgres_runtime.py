import os
from pathlib import Path
import subprocess
import tempfile
import time
import unittest
import uuid

@unittest.skipUnless(os.environ.get('STAGE_POSTGRES_IMAGE') and os.geteuid()==0, 'requires local postgres image, test certificates and root')
class StagePostgresRuntimeTests(unittest.TestCase):
    def test_postgres_accepts_verified_tls_and_rejects_wrong_hostname(self):
        cert=os.environ['STAGE_PG_CERT']; key=os.environ['STAGE_PG_KEY']; ca=os.environ['STAGE_PG_CA']
        name='crm-pg-tls-test-'+uuid.uuid4().hex
        with tempfile.TemporaryDirectory() as tmp:
            password=Path(tmp)/'password'; password.write_bytes(os.urandom(32).hex().encode()); os.chmod(password,0o600)
            command=['docker','run','-d','--rm','--name',name,'-p','127.0.0.1::5432',
                '-e','POSTGRES_USER=postgres','-e','POSTGRES_DB=postgres','-e','POSTGRES_PASSWORD_FILE=/run/secrets/password',
                '-v',f'{password}:/run/secrets/password:ro','-v',f'{cert}:/run/secrets/crm_db_tls_cert:ro',
                '-v',f'{key}:/run/secrets/crm_db_tls_key:ro',os.environ['STAGE_POSTGRES_IMAGE'],
                'postgres','-c','ssl=on','-c','ssl_cert_file=/run/secrets/crm_db_tls_cert','-c','ssl_key_file=/run/secrets/crm_db_tls_key']
            try:
                subprocess.run(command,check=True,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,timeout=40)
                for _ in range(100):
                    probe=subprocess.run(['docker','exec',name,'pg_isready','-U','postgres'],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,timeout=5)
                    if probe.returncode==0: break
                    time.sleep(.2)
                else: self.fail('Temporary PostgreSQL did not become ready')
                result=subprocess.run(['docker','exec','-u','postgres',name,'psql','-XAt','-U','postgres','-d','postgres','-c','SHOW ssl'],check=True,capture_output=True,text=True,timeout=10)
                self.assertEqual('on',result.stdout.strip())
                endpoint=subprocess.run(['docker','port',name,'5432/tcp'],check=True,capture_output=True,text=True,timeout=10).stdout.strip()
                port=int(endpoint.rsplit(':',1)[1])
                def verify(host):
                    return subprocess.run(['openssl','s_client','-starttls','postgres','-connect',f'127.0.0.1:{port}',
                        '-servername',host,'-verify_hostname',host,'-verify_return_error','-CAfile',ca],input='',text=True,
                        stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,timeout=10).returncode
                self.assertEqual(0,verify('crm-db'))
                self.assertNotEqual(0,verify('wrong-host.invalid'))
            finally:
                subprocess.run(['docker','rm','-f',name],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,timeout=20)

if __name__ == '__main__': unittest.main()
