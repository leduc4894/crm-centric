import test from 'node:test';
import assert from 'node:assert/strict';
import { evaluate, accept, dashboard, notify, inspect } from '../../infra/stage/monitor/worker.mjs';

const now = 1796040000;
const pair = await crypto.subtle.generateKey('Ed25519', true, ['sign', 'verify']);
const publicKey = Buffer.from(await crypto.subtle.exportKey('raw', pair.publicKey)).toString('base64');
const expectedProfile = "a".repeat(64);
const snapshot = {version:2,profile:expectedProfile,checkState:'ok',checkAt:now-60,backupState:'ok',backupAt:now-3600,source:'crm-demo',at:now,backup:now-3600,wal:now-60,backlog:0,free:20*1024**3,repository:true};
async function sign(value) {
  const data = JSON.stringify(value);
  const bytes = await crypto.subtle.sign('Ed25519', pair.privateKey,new TextEncoder().encode(data));
  return JSON.stringify({data,signature:Buffer.from(bytes).toString('base64')});
}
function bucket() {
  let stored;
  return {
    async get() {return stored;},
    async put(key, value, options) {
      if (stored ? options.onlyIf.etagMatches !== stored.etag : options.onlyIf.get('If-None-Match') !== '*') return null;
      stored = {etag:crypto.randomUUID(),size:value.length,text:async()=>value};
      return stored;
    }
  };
}
test('missing and inaccessible R2 do not look healthy', async()=>{
  assert.deepEqual(await inspect({HEARTBEATS:bucket(),PUBLIC_KEY:publicKey,EXPECTED_PROFILE_ID:expectedProfile},now),['HEARTBEAT_MISSING']);
  assert.deepEqual(await inspect({HEARTBEATS:{get(){throw Error();}},PUBLIC_KEY:publicKey,EXPECTED_PROFILE_ID:expectedProfile},now),['R2_UNAVAILABLE']);
});
test('signed producer, replay, forgery and host shutdown',async()=>{
  const env = {HEARTBEATS:bucket(),PUBLIC_KEY:publicKey,EXPECTED_PROFILE_ID:expectedProfile};
  const signed = await sign(snapshot);
  assert.equal(await accept(env,signed,now),201);
  assert.equal(await accept(env,signed,now),409);
  assert.equal(await accept(env,signed.replace('crm-demo','crm-evil'),now),403);
  assert.deepEqual(await inspect(env,now),[]);
  assert.deepEqual(await inspect(env,now+901),['HEARTBEAT_STALE']);
});
test('pinned archive, full backup, backlog and headroom limits',()=>{
  assert.deepEqual(evaluate({...snapshot,backup:0,wal:0,backlog:64,free:1,repository:false},now,expectedProfile),
    ['BACKUP_STALE','WAL_STALE','WAL_BACKLOG','DISK_LOW','BACKUP_REPOSITORY_UNAVAILABLE']);
});
test('protected and independently disabled dashboard',async()=>{
  const env={DASHBOARD_ENABLED:'false'};
  const req=new Request('https://example.invalid/');
  assert.equal((await dashboard(req,env,now)).status,404);
  env.DASHBOARD_ENABLED='true';
  assert.equal((await dashboard(req,env,now)).status,401);
});
test('email failure leaves Telegram independent, disabled channels never send',async()=>{
  let calls=0;
  const send=async(url)=>{calls++;return new Response(url.startsWith('https://api.telegram.org/')?'{"ok":true}':'{}',{status:url.startsWith('https://api.telegram.org/')?200:503});};
  assert.deepEqual(await notify({},['HEARTBEAT_MISSING'],send),[]);
  const env={EMAIL_ENABLED:'true',TELEGRAM_ENABLED:'true',EMAIL_FROM:'a@example.invalid',EMAIL_TO:'b@example.invalid',EMAIL_TOKEN:'fixture',TELEGRAM_CHAT_ID:'123',TELEGRAM_TOKEN:'123:fixture'};
  assert.deepEqual(await notify(env,['HEARTBEAT_MISSING'],send),['EMAIL_DELIVERY_FAILED']);
  assert.equal(calls,2);
});

test('independently created Python/OpenSSL sample verifies in Web Crypto', async()=>{
  const {execFileSync} = await import('node:child_process');
  const fixture = JSON.parse(execFileSync('python3',['-c',`
import sys, subprocess, tempfile, json, base64
from pathlib import Path
sys.dont_write_bytecode=True
sys.path.insert(0,'infra/stage/monitor')
import heartbeat
with tempfile.TemporaryDirectory() as tmp:
    key=Path(tmp)/'key'
    subprocess.run(['openssl','genpkey','-algorithm','ED25519','-out',str(key)],check=True)
    key.chmod(0o600)
    der=subprocess.check_output(['openssl','pkey','-in',str(key),'-pubout','-outform','DER'])
    snapshot=json.loads(sys.stdin.read())
    print(json.dumps([base64.b64encode(der[-32:]).decode(),heartbeat.sign(snapshot,key)]))
`],{input:JSON.stringify(snapshot)}));
  const env={PUBLIC_KEY:fixture[0],EXPECTED_PROFILE_ID:expectedProfile,HEARTBEATS:bucket(),DASHBOARD_ENABLED:'true',DASHBOARD_PASSWORD:'x'.repeat(40)};
  assert.equal(await accept(env,fixture[1],now),201);
  const request=new Request('https://example.invalid/',{headers:{Authorization:'Basic '+btoa('operator:'+env.DASHBOARD_PASSWORD)}});
  const response=await dashboard(request,env,now);
  assert.equal(response.status,200);
  assert.match(await response.text(),/Current/);
  assert.equal(response.headers.get('cache-control'),'no-store');
});

test('untrusted stored snapshot, future times and malformed payloads are rejected', async()=>{
  const env={PUBLIC_KEY:publicKey,EXPECTED_PROFILE_ID:expectedProfile,HEARTBEATS:bucket()};
  assert.equal(await accept(env,await sign({...snapshot,at:now+31}),now),409);
  assert.equal(await accept(env,await sign({...snapshot,free:-1}),now),403);
  assert.equal(await accept(env,await sign({...snapshot,unknown:1}),now),403);
  const other=await crypto.subtle.generateKey('Ed25519',true,['sign','verify']);
  const otherPublic=Buffer.from(await crypto.subtle.exportKey('raw',other.publicKey)).toString('base64');
  await accept(env,await sign(snapshot),now);
  assert.deepEqual(await inspect({...env,PUBLIC_KEY:otherPublic},now),['HEARTBEAT_INVALID']);
});

test('concurrent submissions cannot overwrite a newer observation', async()=>{
  const env={PUBLIC_KEY:publicKey,EXPECTED_PROFILE_ID:expectedProfile,HEARTBEATS:bucket()};
  const [a,b]=await Promise.all([sign(snapshot),sign({...snapshot,at:now+1})]);
  const result=await Promise.all([accept(env,a,now),accept(env,b,now)]);
  assert.ok(result.includes(201));
  await accept(env,b,now);
  assert.equal(await accept(env,a,now),409);
});

test('HTTP surface rejects public dashboard, query credentials and oversized intake',async()=>{
  const {default:worker}=await import('../../infra/stage/monitor/worker.mjs');
  const env={PUBLIC_KEY:publicKey,EXPECTED_PROFILE_ID:expectedProfile,HEARTBEATS:bucket()};
  assert.equal((await worker.fetch(new Request('https://example.invalid/?token=x'),env)).status,404);
  assert.equal((await worker.fetch(new Request('https://example.invalid/heartbeat',{method:'POST',body:'x'.repeat(4097)}),env)).status,413);
});

test('each notification channel works alone and healthy evaluation is silent',async()=>{
  const env={EMAIL_FROM:'from@example.invalid',EMAIL_TO:'to@example.invalid',EMAIL_TOKEN:'fixture',
    TELEGRAM_CHAT_ID:'456',TELEGRAM_TOKEN:'789:fixture'};
  const calls=[];
  const send=async(url,options)=>{
    calls.push(new URL(url).hostname);
    assert.equal(options.redirect,'error');
    assert.match(options.body,/Correlation/);
    return Response.json({id:'fixture',ok:true});
  };
  await notify({...env,EMAIL_ENABLED:'true'},[],send);
  assert.deepEqual(calls,[]);
  assert.deepEqual(await notify({...env,EMAIL_ENABLED:'true'},['DISK_LOW'],send),[]);
  assert.deepEqual(await notify({...env,TELEGRAM_ENABLED:'true'},['DISK_LOW'],send),[]);
  assert.deepEqual(calls,['api.resend.com','api.telegram.org']);
});

test('ordinary WAL progress cannot hide stopped timers, job failures or wrong repository',()=>{
  for (const [change, reason] of [
    [{checkState:'disabled'},'CHECK_TIMER_DISABLED'],
    [{backupState:'failed'},'BACKUP_JOB_FAILED'],
    [{checkAt:now-901},'CHECK_JOB_STALE'],
    [{backupAt:0},'BACKUP_JOB_STALE'],
    [{profile:'b'.repeat(64)},'REPOSITORY_PROFILE_UNVERIFIED'],
  ]) assert.ok(evaluate({...snapshot,...change},now,expectedProfile).includes(reason));
});

test('worker independently rejects a validly signed profile mismatch or absent policy pin',async()=>{
  const env={PUBLIC_KEY:publicKey,HEARTBEATS:bucket(),EXPECTED_PROFILE_ID:expectedProfile};
  assert.equal(await accept(env,await sign(snapshot),now),201);
  for (const pin of [undefined,'b'.repeat(64)]) {
    assert.deepEqual(await inspect({...env,EXPECTED_PROFILE_ID:pin},now),['REPOSITORY_PROFILE_UNVERIFIED']);
  }
});
