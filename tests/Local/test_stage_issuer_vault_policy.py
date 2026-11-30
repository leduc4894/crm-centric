import base64
import json
import os
from pathlib import Path
import runpy
import unittest
import uuid

ROOT=Path(__file__).resolve().parents[2]

class IssuerVaultPolicyTests(unittest.TestCase):
    def test_policy_file_is_present(self):
        policy=(ROOT/'infra/stage/vault-issuer-policy.hcl').read_text()
        self.assertIn('integration/data/+/+/challenge',policy)
        self.assertIn('integration/data/+/+/issuer-client',policy)

    @unittest.skipUnless(os.environ.get('STAGE_VAULT_HELPER') and os.geteuid()==0, 'requires the protected demo Vault and root operator')
    def test_policy_creates_once_reads_and_cannot_mutate_or_remove_other_paths(self):
        scope=runpy.run_path(os.environ['STAGE_VAULT_HELPER']); request=scope['request']
        root=json.loads(scope['state'].read_text())['root_token']
        policy=(ROOT/'infra/stage/vault-issuer-policy.hcl').read_text()
        name='issuer-policy-test-'+uuid.uuid4().hex; operation=uuid.uuid4().hex; generation=uuid.uuid4().hex
        path=f'{operation}/{generation}/challenge'; token=None
        try:
            status,_=request('PUT','/v1/sys/policies/acl/'+name,{'policy':policy},root)
            self.assertIn(status,(200,204))
            status,result=request('POST','/v1/auth/token/create',{'policies':[name],'no_default_policy':True,'ttl':'5m'},root)
            self.assertEqual(200,status); token=result['auth']['client_token']
            body={'options':{'cas':0},'data':{'key':base64.b64encode(os.urandom(32)).decode()}}
            status,_=request('POST','/v1/integration/data/'+path,body,token); self.assertEqual(200,status)
            status,result=request('GET','/v1/integration/data/'+path+'?version=1',token=token)
            self.assertEqual(200,status); self.assertEqual(body['data']['key'],result['data']['data']['key'])
            status,_=request('POST','/v1/integration/data/'+path,{'options':{'cas':1},'data':{'key':'invalid'}},token)
            self.assertEqual(403,status)
            for method,endpoint,payload in [('GET','integration/metadata/'+path,None),('DELETE','integration/metadata/'+path,None),
                    ('POST','integration/delete/'+path,{'versions':[1]}),('POST','integration/undelete/'+path,{'versions':[1]}),
                    ('POST','integration/destroy/'+path,{'versions':[1]}),('GET','integration/data/'+operation+'/'+generation+'/other',None)]:
                with self.subTest(endpoint=endpoint,method=method):
                    status,_=request(method,'/v1/'+endpoint,payload,token); self.assertEqual(403,status)
        finally:
            if token: request('POST','/v1/auth/token/revoke-self',token=token)
            request('DELETE','/v1/integration/metadata/'+path,token=root)
            request('DELETE','/v1/sys/policies/acl/'+name,token=root)

if __name__ == '__main__': unittest.main()
