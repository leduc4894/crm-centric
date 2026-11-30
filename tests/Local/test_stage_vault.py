import json
import os
from pathlib import Path
import subprocess
import unittest

ROOT = Path(__file__).resolve().parents[2]

class StageVaultTests(unittest.TestCase):
    def test_vault_uses_persistent_storage_private_network_and_tls(self):
        env=os.environ.copy(); env['VAULT_PKI_DIR']='/tmp/crm-stage-vault-pki'
        result=subprocess.run(['docker','compose','-f',str(ROOT/'infra/stage/vault-compose.yaml'),'config','--format','json'],cwd=ROOT,env=env,capture_output=True,text=True)
        self.assertEqual(0,result.returncode,result.stderr)
        config=json.loads(result.stdout); vault=config['services']['vault']
        self.assertFalse(vault.get('ports'), 'Vault must have no host-published port')
        self.assertEqual('100:1000',vault['user'])
        self.assertEqual(['server'],vault['command'])
        self.assertTrue(vault['read_only'])
        self.assertEqual(['/tmp:rw,noexec,nosuid,size=16m'],vault['tmpfs'])
        self.assertTrue(config['networks']['vault-private']['internal'])
        self.assertTrue(any(m.get('type')=='volume' and m.get('target')=='/vault/data' for m in vault['volumes']))
        hcl=(ROOT/'infra/stage/vault.hcl').read_text()
        self.assertIn('storage "raft"',hcl)
        self.assertIn('tls_cert_file',hcl)
        self.assertIn('tls_key_file',hcl)
        self.assertNotIn('tls_disable',hcl)
        self.assertNotIn('inmem',hcl)

if __name__ == '__main__': unittest.main()
