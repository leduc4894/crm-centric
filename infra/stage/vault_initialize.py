import http.client,json,os,socket,ssl,subprocess,sys
from pathlib import Path

name='crm-demo-vault-vault-1'; host='vault.crm-demo.internal'; port=8200
state=Path('/root/crm-demo-vault-init.json'); ca='/opt/crm-demo/vault/tls/ca.pem'
ip=subprocess.run(['docker','inspect',name,'--format','{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}'],check=True,capture_output=True,text=True,timeout=10).stdout.strip()
context=ssl.create_default_context(cafile=ca)
class Connection(http.client.HTTPSConnection):
    def connect(self):
        sock=socket.create_connection((ip,port),timeout=10)
        self.sock=self._context.wrap_socket(sock,server_hostname=host)
def request(method,path,body=None,token=None):
    c=Connection(host,port,context=context,timeout=10)
    headers={}
    if body is not None: headers['Content-Type']='application/json'
    if token: headers['X-Vault-Token']=token
    try:
        c.request(method,path,None if body is None else json.dumps(body).encode(),headers)
        r=c.getresponse(); raw=r.read(65537)
        if len(raw)>65536: raise RuntimeError('response too large')
        return r.status, json.loads(raw) if raw else {}
    finally: c.close()
try:
    status,seal=request('GET','/v1/sys/seal-status')
    if status!=200: raise RuntimeError('seal status unavailable')
    if not seal['initialized']:
        if state.exists(): raise RuntimeError('unexpected existing recovery file')
        fd=os.open(state,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o600)
        with os.fdopen(fd,'w') as out:
            status,init=request('POST','/v1/sys/init',{'secret_shares':1,'secret_threshold':1})
            if status!=200: raise RuntimeError('initialization failed')
            json.dump(init,out); out.flush(); os.fsync(out.fileno())
    if not state.exists() or state.stat().st_mode & 0o077: raise RuntimeError('protected recovery file unavailable')
    init=json.loads(state.read_text())
    if seal['sealed']:
        status,seal=request('POST','/v1/sys/unseal',{'key':init['keys_base64'][0]})
        if status!=200 or seal['sealed']: raise RuntimeError('unseal failed')
    status,mounts=request('GET','/v1/sys/mounts',token=init['root_token'])
    if status!=200: raise RuntimeError('mount listing unavailable')
    if 'integration/' not in mounts:
        status,_=request('POST','/v1/sys/mounts/integration',{'type':'kv','options':{'version':'2'}},init['root_token'])
        if status not in (200,204): raise RuntimeError('mount creation failed')
    else:
        mount=mounts['integration/']
        if mount.get('type')!='kv' or mount.get('options',{}).get('version')!='2': raise RuntimeError('mount profile mismatch')
    print('Vault initialized and unsealed; KV v2 integration mount ready. Recovery material is stored in a root-only file.')
except Exception as error:
    print('Vault initialization failed ('+type(error).__name__+'); state preserved for inspection.',file=sys.stderr)
    sys.exit(1)
