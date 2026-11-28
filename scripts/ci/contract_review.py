"""Candidate-owned MVP identity review, explicitly approved by maintainer.

This is not independent verification or a semantic verdict. The actual gate
still compares the true event base contracts to candidate with pinned tools,
security checks, SDK generation and historical consumers. Independent dual-policy
execution remains pre-production hardening; no capability/attestation is forged.
"""
import time
BASE='c4a5ef40a34daded023d5e5121c0462e94cc1487'
# Remote main differs from the local reviewed base only in three documentation
# files; its complete baseline policy inventory has identical content hashes.
REMOTE_BASE='df993ae4ff44510a2ecfc861bb277a3f9418577f'
REVIEWED_BASES=frozenset((BASE, REMOTE_BASE))
EXPIRES=1802304000  # 2027-02-11T00:00:00+00:00
OWNER='maintainer'
DELTA={
    'scripts/contracts/sdk_surface.py':(
        'f0510e541edcf6a567801362c91045fc8025b6164ac7bf2487a57e4e45599439',
        'dff098c30c19efe678a62a8cff4274a714d37a82d1dce1369b41253e9a7f6f3d'),
    'scripts/contracts/runtime_packages.py':(
        None,'240050c7099989c91aa3b4908aa372e898467c3d36cc48230360562f100c6595'),
    'tools/contracts/surface/dotnet/packages.lock.json':(
        None,'03eeadc5ef377c17f787ab65f41fb4c8a9c936bb7f7f4171111fdeec8a81cb46'),
}

def approved(old,new,base,now=None):
    if base not in REVIEWED_BASES or (time.time() if now is None else now)>=EXPIRES: return False
    delta={p:(old.get(p),new.get(p)) for p in old.keys()|new.keys() if old.get(p)!=new.get(p)}
    return delta==DELTA

# Candidate-owned policy review: the separate canonical anchor carries the
# reviewed record hash. This detects single-file drift; coordinated policy,
# record and anchor changes are not independently authenticated. The single
# owner controls these inputs; this is not independent or dual-policy review.
WAVE3_BASE = 'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6'
WAVE3_RECORD = 'tools/contracts/wave3-sdk-policy-review.json'
WAVE3_ANCHOR = 'tools/contracts/wave3-sdk-policy-anchor.json'


def wave3_anchor(repo):
    import hashlib
    import json
    from pathlib import Path
    import re
    try:
        path = Path(repo)
        if path.is_symlink(): return None
        for part in Path(WAVE3_ANCHOR).parts:
            path /= part
            if path.is_symlink(): return None
        data = path.read_bytes()
        obj = json.loads(data)
        if (not isinstance(obj, dict) or set(obj) != {'version', 'recordSha256'}
                or type(obj['version']) is not int or obj['version'] != 1
                or not isinstance(obj['recordSha256'], str)
                or re.fullmatch(r'[0-9a-f]{64}', obj['recordSha256']) is None
                or data != (json.dumps(obj, sort_keys=True, indent=2)+'\n').encode()):
            return None
        return obj['recordSha256'], hashlib.sha256(data).hexdigest()
    except (OSError, ValueError, TypeError):
        return None


def approved_wave3(old, new, base, repo, enabled, now=None, trusted_record_sha=None):
    import hashlib
    import json
    from pathlib import Path
    if not enabled or base != WAVE3_BASE or (time.time() if now is None else now) >= EXPIRES:
        return False
    try:
        anchor = wave3_anchor(repo)
        if anchor is None or new.get(WAVE3_ANCHOR) != anchor[1] or old.get(WAVE3_ANCHOR) is not None:
            return False
        if trusted_record_sha is not None and trusted_record_sha != anchor[0]:
            return False
        path = Path(repo)
        for part in Path(WAVE3_RECORD).parts:
            path /= part
            if path.is_symlink(): return False
        contents = path.read_bytes()
        digest = hashlib.sha256(contents).hexdigest()
        if len(contents) > 65536 or digest != anchor[0] or new.get(WAVE3_RECORD) != digest:
            return False
        def unique(pairs):
            value = {}
            for key, item in pairs:
                if key in value: raise ValueError('duplicate')
                value[key] = item
            return value
        record = json.loads(contents, object_pairs_hook=unique)
        preflight = Path(repo)
        for part in ('scripts','ci','contract_review.py'):
            preflight /= part
            if preflight.is_symlink(): return False
        if (record.get('baseSha') != base or record.get('version') != 1
                or record.get('status') != 'assistant-reviewed' or record.get('independentVerification') is not False
                or record.get('scope') != 'sdk-input-bytes' or record.get('expiresAt') != EXPIRES
                or record.get('preflightSha256') != hashlib.sha256(preflight.read_bytes()).hexdigest()
                or not isinstance(record.get('policyDelta'), dict)):
            return False
        delta = {p: [old.get(p), new.get(p)] for p in old.keys() | new.keys()
                 if p not in (WAVE3_RECORD, WAVE3_ANCHOR) and old.get(p) != new.get(p)}
        return delta == record['policyDelta'] and old.get(WAVE3_RECORD) is None
    except (OSError, ValueError, TypeError, AttributeError):
        return False
