"""Illustrative protocol checks for tests; never a production gate or verifier."""
import json
import threading
from uuid import UUID


def token_allowed(claim, policy, now):
    # Signature, protected issuer/client mapping and introspection are supplied
    # as explicit test evidence; this model cannot prove any of them itself.
    return (policy.get('signature_valid') is True and policy.get('algorithm_allowed') is True
            and policy.get('immutable_client_id') is True and policy.get('unique_mapping') is True
            and policy.get('receiver_trusted') is True and policy.get('revocation_source_current') is True
            and claim.get('iss') == policy.get('issuer')
            and isinstance(claim.get('aud'), list) and policy.get('audience') in claim['aud']
            and claim.get('typ') == 'Bearer' and isinstance(claim.get('client_id'), str)
            and claim['client_id'] == policy.get('client_id')
            and type(claim.get('exp')) is int and claim['exp'] > now and claim.get('active') is True)


class SingleUseChecks:
    def __init__(self):
        self.lock = threading.Lock()
        self.seen = {}
        self.last_clock = None

    def _clock_ok(self, now, trusted):
        if trusted is not True or type(now) is not int or (self.last_clock is not None and now < self.last_clock):
            return False
        self.last_clock = now
        return True

    def claim(self, receiver, check_id, commit_known=True, *, now=100, token_exp=200, decision_exp=105, clock_trusted=True):
        try:
            if not isinstance(check_id, str) or str(UUID(check_id)) != check_id:
                return False
        except ValueError:
            return False
        with self.lock:
            if (not self._clock_ok(now, clock_trusted) or type(token_exp) is not int or token_exp <= now or
                    type(decision_exp) is not int or not now < decision_exp <= now + 5):
                return False
            key = (receiver, check_id)
            if key in self.seen:
                return False
            # Unknown outcome models the conservative possibility it committed.
            self.seen[key] = max(now + 86400, max(token_exp, decision_exp) + 86400)
            return commit_known is True

    def prune(self, *, now, clock_trusted=True):
        with self.lock:
            if not self._clock_ok(now, clock_trusted):
                return False
            expired = [key for key, until in self.seen.items() if now >= until]
            for key in expired:
                del self.seen[key]
            return bool(expired)


def decision_fresh(expected, actual, expires, now):
    return expected == actual and type(expires) is int and now < expires <= now + 5


def health_installable(manifest):
    return 'health' in manifest.get('capabilities', []) and isinstance(manifest.get('healthUrl'), str)


def health_ok(status, content_type, body, elapsed_ms):
    parts = [part.strip().lower() for part in content_type.split(';')]
    if status != 200 or parts not in (['application/json'], ['application/json', 'charset=utf-8']) or elapsed_ms >= 5000 or len(body) > 4096:
        return False
    try:
        def unique(pairs):
            result = {}
            for key, value in pairs:
                if key in result:
                    raise ValueError('duplicate')
                result[key] = value
            return result
        return json.loads(body.decode('utf-8'), object_pairs_hook=unique) == {'status':'ok'}
    except (UnicodeError, ValueError):
        return False


def gate_request_ok(content_type, body):
    parts = [part.strip().lower() for part in content_type.split(';')]
    if parts not in (['application/json'], ['application/json', 'charset=utf-8']) or len(body) > 32768:
        return False
    def unique(pairs):
        result = {}
        for key, value in pairs:
            if key in result:
                raise ValueError('duplicate')
            result[key] = value
        return result
    try:
        return isinstance(json.loads(body.decode('utf-8'), object_pairs_hook=unique), dict)
    except (UnicodeError, ValueError):
        return False


def gate_response_ok(cache_control, body):
    return cache_control.lower().strip() == 'no-store' and len(body) <= 4096


def management_allowed(claim, policy, selected_tenant, membership, now):
    """Model only: policy flags represent independent validation evidence."""
    return (policy.get('signature_valid') is True and policy.get('algorithm_allowed') is True
            and policy.get('issuer_typ_reserved') is True and policy.get('duplicate_claims') is False
            and claim.get('iss') == policy.get('issuer')
            and isinstance(claim.get('aud'), list) and policy.get('audience') in claim['aud']
            and claim.get('typ') == 'Bearer' and type(claim.get('exp')) is int and claim['exp'] > now
            and isinstance(claim.get('scopes'), list) and 'integrations.install' in claim['scopes']
            and isinstance(claim.get('sub'), str) and bool(claim['sub'])
            and membership.get('tenant') == selected_tenant and membership.get('iss') == claim.get('iss')
            and membership.get('sub') == claim.get('sub')
            and membership.get('active') is True and membership.get('role') in ('owner', 'admin'))


def bearer_scheme_valid(scheme):
    return isinstance(scheme, dict) and scheme.get('type') == 'http' and scheme.get('scheme') == 'bearer'
