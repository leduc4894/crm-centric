// Deployed only outside the demo VPS. This Worker has no CRM or backup mutation authority.
const key = 'crm-demo/heartbeat-v2';
const encoder = new TextEncoder();
const limit = 4096;
const headers = {'Cache-Control':'no-store', 'X-Content-Type-Options':'nosniff',
  'Referrer-Policy':'no-referrer', 'Content-Security-Policy':"default-src 'none'; frame-ancestors 'none'"};

function reply(status, text) {
  return new Response(text, {status, headers});
}

function bytes(base64) {
  return Uint8Array.from(atob(base64), char => char.charCodeAt(0));
}

async function verified(raw, publicKey) {
  if (raw.length > limit) throw Error();
  const {data, signature} = JSON.parse(raw);
  if (typeof data !== 'string') throw Error();
  const verifier = await crypto.subtle.importKey('raw', bytes(publicKey), 'Ed25519', false, ['verify']);
  if (!await crypto.subtle.verify('Ed25519', verifier, bytes(signature), encoder.encode(data))) throw Error();
  const s = JSON.parse(data);
  if (Object.keys(s).sort().join(',') !== 'at,backlog,backup,backupAt,backupState,checkAt,checkState,free,profile,repository,source,version,wal' ||
      s.version !== 2 || s.source !== 'crm-demo' || typeof s.repository !== 'boolean' || typeof s.profile !== 'string' || (s.profile !== '' && !/^[a-f0-9]{64}$/.test(s.profile))) throw Error();
  for (const field of ['at','backlog','backup','free','wal','checkAt','backupAt']) {
    if (!Number.isSafeInteger(s[field]) || s[field] < 0) throw Error();
  }
  if ([s.backup,s.wal,s.checkAt,s.backupAt].some(stamp => stamp>s.at)) throw Error();
  for (const state of [s.checkState,s.backupState]) {
    if (!['ok','running','unknown','disabled','failed'].includes(state)) throw Error();
  }
  return s;
}

export function evaluate(s, now, expectedProfile) {
  if (s.at > now + 30 || now - s.at > 900) return ['HEARTBEAT_STALE'];
  const reasons = [];
  if (!s.backup || now - s.backup > 30 * 3600) reasons.push('BACKUP_STALE');
  if (!s.wal || now - s.wal > 900) reasons.push('WAL_STALE');
  if (s.backlog >= 32) reasons.push('WAL_BACKLOG');
  if (s.free < 10 * 1024 ** 3) reasons.push('DISK_LOW');
  if (!s.repository) reasons.push('BACKUP_REPOSITORY_UNAVAILABLE');
  if (!/^[a-f0-9]{64}$/.test(expectedProfile) || s.profile !== expectedProfile) reasons.push('REPOSITORY_PROFILE_UNVERIFIED');
  for (const [label,state,stamp,maxAge] of [
    ['CHECK',s.checkState,s.checkAt,900], ['BACKUP',s.backupState,s.backupAt,30*3600],
  ]) {
    if (state === 'disabled') reasons.push(label+'_TIMER_DISABLED');
    else if (state === 'failed') reasons.push(label+'_JOB_FAILED');
    else if (state !== 'ok' && state !== 'running') reasons.push(label+'_JOB_UNPROVEN');
    else if (!stamp || now-stamp>maxAge) reasons.push(label+'_JOB_STALE');
  }
  return reasons;
}

export async function accept(env, raw, now) {
  let sample;
  try {
    sample = await verified(raw, env.PUBLIC_KEY);
  } catch {
    return 403;
  }
  if (sample.at < now - 90 || sample.at > now + 30) return 409;
  const previous = await env.HEARTBEATS.get(key);
  if (previous) {
    if (previous.size > limit) return 503;
    const existing = await verified(await previous.text(), env.PUBLIC_KEY);
    if (existing.at >= sample.at) return 409;
  }
  const onlyIf = previous ? {etagMatches:previous.etag} : new Headers({'If-None-Match':'*'});
  return await env.HEARTBEATS.put(key, raw, {onlyIf}) ? 201 : 409;
}

export async function inspect(env, now) {
  let raw;
  try {
    const object = await env.HEARTBEATS.get(key);
    if (!object) return ['HEARTBEAT_MISSING'];
    if (object.size > limit) return ['HEARTBEAT_INVALID'];
    raw = await object.text();
  } catch {
    return ['R2_UNAVAILABLE'];
  }
  try {
    return evaluate(await verified(raw, env.PUBLIC_KEY), now, env.EXPECTED_PROFILE_ID);
  } catch {
    return ['HEARTBEAT_INVALID'];
  }
}

export async function dashboard(request, env, now) {
  if (env.DASHBOARD_ENABLED !== 'true') return reply(404, 'Not found');
  // A browser can use HTTP Basic over HTTPS; keep bearer/password material out of URLs.
  const expected = env.DASHBOARD_PASSWORD;
  const auth = request.headers.get('Authorization') || '';
  if (typeof expected !== 'string' || expected.length < 32 || auth.length > 512 ||
      !await equalSecrets(auth, 'Basic ' + btoa('operator:' + expected))) {
    return new Response('Authentication required', {status:401,headers:{...headers,'WWW-Authenticate':'Basic realm="CRM backup monitor"'}});
  }
  const reasons = await inspect(env,now);
  const stamp = new Date(now*1000).toISOString();
  const details = reasons.length
    ? '<ul>'+reasons.map(reason=>'<li>'+reason+'</li>').join('')+'</ul><p>Correlation '+crypto.randomUUID()+'</p>'
    : '<p>The latest signed observation meets the configured thresholds.</p>';
  return new Response('<!doctype html><html lang="en"><meta charset="utf-8"><title>CRM backup monitor</title>'+
    '<main><h1>CRM backup monitor</h1><p>Checked <time>'+stamp+'</time></p><h2>'+
    (reasons.length?'Attention required':'Current')+'</h2>'+details+'</main></html>',
    {headers:{...headers,'Content-Type':'text/html; charset=utf-8'}});

}

async function equalSecrets(left, right) {
  const digest = async value => new Uint8Array(await crypto.subtle.digest('SHA-256', encoder.encode(value)));
  const [a,b] = await Promise.all([digest(left),digest(right)]);
  let diff=0;
  for (let i=0;i<a.length;i++) diff |= a[i]^b[i];
  return diff === 0;
}

export async function notify(env, reasons, send=fetch) {
  if (!reasons.length) return [];
  const text = 'CRM backup monitor\n'+reasons.join('\n')+'\nCorrelation '+crypto.randomUUID();
  const failures = [];
  if (env.EMAIL_ENABLED === 'true') {
    try {
      if (!env.EMAIL_FROM || !env.EMAIL_TO || !env.EMAIL_TOKEN) throw Error();
      const r = await send('https://api.resend.com/emails', {method:'POST',redirect:'error',signal:AbortSignal.timeout(8000),
        headers:{Authorization:'Bearer '+env.EMAIL_TOKEN,'Content-Type':'application/json'},
        body:JSON.stringify({from:env.EMAIL_FROM,to:[env.EMAIL_TO],subject:'CRM backup alert',text})});
      if (!r.ok || typeof (await r.json()).id !== 'string') throw Error();
    } catch { failures.push('EMAIL_DELIVERY_FAILED'); }
  }
  if (env.TELEGRAM_ENABLED === 'true') {
    try {
      if (!/^\d+:[A-Za-z0-9_-]+$/.test(env.TELEGRAM_TOKEN) || !/^-?\d+$/.test(env.TELEGRAM_CHAT_ID)) throw Error();
      const r = await send('https://api.telegram.org/bot'+env.TELEGRAM_TOKEN+'/sendMessage',
        {method:'POST',redirect:'error',signal:AbortSignal.timeout(8000),headers:{'Content-Type':'application/json'},
          body:JSON.stringify({chat_id:env.TELEGRAM_CHAT_ID,text})});
      if (!r.ok || (await r.json()).ok !== true) throw Error();
    } catch { failures.push('TELEGRAM_DELIVERY_FAILED'); }
  }
  return failures;
}

async function readSmall(request) {
  const reader = request.body?.getReader();
  if (!reader) return '';
  const buffer = new Uint8Array(limit);
  let offset=0;
  while (true) {
    const {done,value} = await reader.read();
    if (done) return new TextDecoder('utf-8',{fatal:true}).decode(buffer.subarray(0,offset));
    if (offset + value.length > limit) { await reader.cancel(); throw Error(); }
    buffer.set(value,offset);
    offset += value.length;
  }
}

export default {
  async fetch(request,env) {
    const now = Math.floor(Date.now()/1000);
    const url = new URL(request.url);
    if (url.protocol !== 'https:' || url.search) return reply(404,'Not found');
    try {
      if (request.method==='GET' && url.pathname==='/') return await dashboard(request,env,now);
      if (request.method==='POST' && url.pathname==='/heartbeat') {
        let raw;
        try { raw=await readSmall(request); } catch { return reply(413,'HEARTBEAT_REJECTED '+crypto.randomUUID()); }
        const status=await accept(env,raw,now);
        return reply(status,status===201?'Accepted':'HEARTBEAT_REJECTED '+crypto.randomUUID());
      }
      return reply(404,'Not found');
    } catch {
      return reply(503,'MONITOR_UNAVAILABLE '+crypto.randomUUID());
    }
  },
  async scheduled(controller,env) {
    const reasons=await inspect(env,Math.floor(Date.now()/1000));
    const failures=await notify(env,reasons);
    if (failures.length) throw Error(failures.join(',')+' correlation='+crypto.randomUUID());
  }
};
