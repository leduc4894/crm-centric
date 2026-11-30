"""Apply the reviewed demo issuer policy without emitting Vault credentials."""
import json
import os
from pathlib import Path
import runpy
import sys

try:
    if os.geteuid()!=0:
        raise RuntimeError('operator root required')
    here=Path(__file__).resolve().parent
    policy=(here/'vault-issuer-policy.hcl').read_text()
    vault=runpy.run_path(str(here/'vault_initialize.py'))
    request=vault['request']
    root=json.loads(vault['state'].read_text())['root_token']
    status,_=request('PUT','/v1/sys/policies/acl/crm-issuer-prepare',{'policy':policy},root)
    if status not in (200,204):
        raise RuntimeError('policy update failed')
    status,result=request('GET','/v1/sys/policies/acl/crm-issuer-prepare',token=root)
    if status!=200 or result.get('data',{}).get('policy')!=policy:
        raise RuntimeError('policy verification failed')
    print('Demo issuer Vault policy installed and verified; no worker token was issued.')
except Exception as error:
    print('Demo issuer Vault policy update failed ('+type(error).__name__+').',file=sys.stderr)
    sys.exit(1)
