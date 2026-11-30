import json
import os
from pathlib import Path
import subprocess
import unittest

ROOT=Path(__file__).resolve().parents[2]

class StageDatabaseTlsTests(unittest.TestCase):
    def test_issuer_database_listener_uses_tls_and_private_mounts(self):
        env=os.environ.copy()
        env.update(LOCAL_STACK_PROJECT='crm-stage-test',LOCAL_STACK_STATE_DIR='/tmp/crm-stage-test',LOCAL_UID='1000',LOCAL_GID='1000')
        result=subprocess.run(['docker','compose','--env-file',str(ROOT/'infra/compose/images.lock.env'),'-f',str(ROOT/'compose.yaml'),'-f',str(ROOT/'infra/stage/compose.yaml'),'config','--format','json'],cwd=ROOT,env=env,capture_output=True,text=True)
        self.assertEqual(0,result.returncode,result.stderr)
        db=json.loads(result.stdout)['services']['crm-db']
        self.assertIsNotNone(db.get('command'))
        self.assertIn('ssl=on',db['command'])
        self.assertIn('ssl_cert_file=/run/secrets/crm_db_tls_cert',db['command'])
        self.assertIn('ssl_key_file=/run/secrets/crm_db_tls_key',db['command'])
        self.assertFalse(db.get('ports'))
        targets={entry.get('target') for entry in db['secrets']}
        self.assertTrue({'crm_db_tls_cert','crm_db_tls_key'}.issubset(targets))

if __name__ == '__main__': unittest.main()
