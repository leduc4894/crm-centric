"""Independent protocol models; no claim of production enforcement."""
import importlib.util
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[2]


def consumer():
    path = ROOT / 'tests/Contract/tools/installation_gate_profile_consumer.py'
    if not path.is_file():
        raise AssertionError('independent security profile consumer missing')
    spec = importlib.util.spec_from_file_location('gate_profile_consumer', path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class InstallationSecurityContractTests(unittest.TestCase):
    def test_signed_access_token_profile_and_untrusted_claims(self):
        model = consumer()
        claim = {'iss':'https://issuer.example', 'aud':['receiver.example'], 'typ':'Bearer',
                 'client_id':'client-1', 'exp':200, 'active':True}
        policy = {'issuer':'https://issuer.example', 'audience':'receiver.example',
                  'client_id':'client-1', 'immutable_client_id':True, 'unique_mapping':True,
                  'signature_valid':True, 'algorithm_allowed':True, 'receiver_trusted':True,
                  'revocation_source_current':True}
        self.assertTrue(model.token_allowed(claim, policy, now=100))
        for change in ({'iss':'https://wrong.example'}, {'aud':['wrong']}, {'typ':'ID'},
                       {'client_id':'other'}, {'exp':100}, {'active':False}):
            with self.subTest(change=change):
                self.assertFalse(model.token_allowed(claim | change, policy, now=100))
        for change in ({'immutable_client_id':False}, {'unique_mapping':False},
                       {'signature_valid':False}, {'algorithm_allowed':False}, {'receiver_trusted':False},
                       {'revocation_source_current':False}):
            with self.subTest(change=change):
                self.assertFalse(model.token_allowed(claim, policy | change, now=100))

    def test_management_access_token_and_tenant_membership_profile(self):
        model = consumer()
        claim = {'iss':'https://issuer.example', 'aud':['crm.example'], 'typ':'Bearer',
                 'sub':'user-1', 'exp':200, 'scopes':['integrations.install']}
        policy = {'issuer':'https://issuer.example', 'audience':'crm.example', 'signature_valid':True,
                  'algorithm_allowed':True, 'issuer_typ_reserved':True, 'duplicate_claims':False}
        membership = {'tenant':'tenant-a', 'iss':'https://issuer.example', 'sub':'user-1', 'active':True, 'role':'admin'}
        self.assertTrue(model.management_allowed(claim, policy, 'tenant-a', membership, now=100))
        for change in ({'iss':'https://wrong.example'}, {'aud':['other']}, {'typ':'ID'},
                       {'exp':100}, {'scopes':[]}, {'sub':'other'}):
            self.assertFalse(model.management_allowed(claim | change, policy, 'tenant-a', membership, now=100))
        for change in ({'duplicate_claims':True}, {'issuer_typ_reserved':False}, {'signature_valid':False}):
            self.assertFalse(model.management_allowed(claim, policy | change, 'tenant-a', membership, now=100))
        self.assertFalse(model.management_allowed(claim | {'sub':None}, policy, 'tenant-a', membership | {'sub':None}, now=100))
        self.assertFalse(model.management_allowed(claim, policy, 'tenant-a', membership | {'iss':'https://other.example'}, now=100))
        self.assertFalse(model.management_allowed(claim, policy, 'tenant-b', membership, now=100))
        self.assertFalse(model.management_allowed(claim, policy, 'tenant-a', membership | {'active':False}, now=100))
        self.assertFalse(model.management_allowed(claim, policy, 'tenant-a', membership | {'role':'agent'}, now=100))

    def test_management_openapi_requires_bearer_scope_tenant_and_preconditions(self):
        import yaml
        api = yaml.safe_load((ROOT / 'docs/contracts/crm-api.openapi.yaml').read_text())
        scheme = api['components']['securitySchemes']['bearerAuth']
        self.assertTrue(consumer().bearer_scheme_valid(scheme))
        self.assertFalse(consumer().bearer_scheme_valid(scheme | {'scheme':'basic'}))
        self.assertFalse(consumer().bearer_scheme_valid(scheme | {'type':'apiKey'}))
        base = '/api/v1/integrations/installations'
        operations = [(base,'get'), (base,'post'), (base+'/{id}','get'), (base+'/{id}','patch'),
                      (base+'/{id}','delete'), (base+'/{id}/approvals','post'),
                      (base+'/{id}/egress-consents','post')]
        for path, method in operations:
            with self.subTest(path=path, method=method):
                op = api['paths'][path][method]
                effective = op.get('security', api.get('security', []))
                self.assertTrue(effective)
                self.assertTrue(all(isinstance(option, dict) and 'bearerAuth' in option and option
                                    for option in effective))
                self.assertIn('integrations.install', op.get('x-required-scopes', []))
                self.assertIn({'$ref':'#/components/parameters/TenantContext'}, op.get('parameters', []))
                if method in ('patch','delete') or path.endswith(('/approvals','/egress-consents')):
                    self.assertIn({'$ref':'#/components/parameters/IfMatch'}, op.get('parameters', []))

    def test_replay_claim_is_atomic_and_unknown_commit_never_allows(self):
        model = consumer()
        store = model.SingleUseChecks()
        self.assertFalse(store.claim('receiver', 'not-a-canonical-uuid'))
        with ThreadPoolExecutor(max_workers=8) as pool:
            outcomes = list(pool.map(lambda _: store.claim('receiver', 'e731e675-71c1-4bac-9ee7-c30cf3d9156e'), range(16)))
        self.assertEqual(1, outcomes.count(True))
        self.assertFalse(store.claim('receiver', 'e731e675-71c1-4bac-9ee7-c30cf3d9156e'))
        self.assertFalse(store.claim('receiver', '75629fa8-bcb4-47d7-938f-393236a7cc01', commit_known=False))
        self.assertFalse(store.claim('receiver', '75629fa8-bcb4-47d7-938f-393236a7cc01'))

    def test_replay_retention_covers_long_lived_token_and_clock_uncertainty(self):
        model = consumer()
        store = model.SingleUseChecks()
        check_id = 'e731e675-71c1-4bac-9ee7-c30cf3d9156e'
        self.assertTrue(store.claim('receiver-a', check_id, now=100, token_exp=200000, decision_exp=105))
        self.assertTrue(store.claim('receiver-b', check_id, now=100, token_exp=200000, decision_exp=105))
        self.assertFalse(store.claim('receiver-a', check_id, now=86500, token_exp=200000, decision_exp=86505))
        self.assertFalse(store.prune(now=200000 + 86400 - 1))
        self.assertFalse(store.prune(now=100))  # trusted clock moved backwards
        self.assertFalse(store.prune(now=200000 + 86400, clock_trusted=False))
        self.assertTrue(store.prune(now=200000 + 86400))
        self.assertFalse(store.claim('receiver-a', check_id, now=200000 + 86400, token_exp=200000, decision_exp=286405))
        self.assertTrue(store.claim('receiver-a', check_id, now=200000 + 86400, token_exp=300000, decision_exp=286405))
        self.assertFalse(store.claim('receiver-a', '75629fa8-bcb4-47d7-938f-393236a7cc01', now=300000, token_exp=None, decision_exp=300005))
        self.assertFalse(store.claim('receiver-a', '75629fa8-bcb4-47d7-938f-393236a7cc01', now=300000, token_exp=300100, decision_exp=None))
        self.assertFalse(store.claim('receiver-a', '75629fa8-bcb4-47d7-938f-393236a7cc01', now=300000, token_exp=300100, decision_exp=300005, clock_trusted=False))

    def test_replay_reuse_wording_matches_reservation_retention(self):
        callbacks = (ROOT / 'docs/contracts/MODULE-CALLBACKS.md').read_text()
        self.assertNotIn('Any reuse is denied', callbacks)
        self.assertIn('While the reservation is retained, reuse is denied', callbacks)
        self.assertIn('after safe pruning, a new valid token', callbacks)

    def test_decision_freshness_binds_check_and_limits_lifetime(self):
        model = consumer()
        self.assertTrue(model.decision_fresh('check', 'check', 105, 100))
        for received, expires in (('wrong', 105), ('check', 100), ('check', 106)):
            self.assertFalse(model.decision_fresh('check', received, expires, 100))

    def test_health_capability_required_for_installation_not_manifest_validity(self):
        import json
        from jsonschema import Draft202012Validator, FormatChecker
        manifest = json.loads((ROOT / 'docs/contracts/demo-module.manifest.json').read_text())
        schema = json.loads((ROOT / 'docs/contracts/module-manifest.schema.json').read_text())
        validator = Draft202012Validator(schema, format_checker=FormatChecker())
        self.assertTrue(validator.is_valid(manifest))
        without_health = dict(manifest)
        without_health['capabilities'] = [x for x in manifest['capabilities'] if x != 'health']
        without_health.pop('healthUrl')
        self.assertTrue(validator.is_valid(without_health))
        model = consumer()
        self.assertTrue(model.health_installable(manifest))
        self.assertFalse(model.health_installable(without_health))

    def test_gate_transport_limits_and_no_store(self):
        model = consumer()
        self.assertTrue(model.gate_request_ok('application/json; charset=utf-8', b'{"checkId":"x"}'))
        for content_type, body in (('text/plain', b'{}'), ('application/json', b'x' * 32769),
                                   ('application/json', b'{"checkId":"x","checkId":"y"}')):
            self.assertFalse(model.gate_request_ok(content_type, body))
        self.assertTrue(model.gate_response_ok('no-store', b'{}'))
        self.assertFalse(model.gate_response_ok('private', b'{}'))
        self.assertFalse(model.gate_response_ok('no-store', b'x' * 4097))

    def test_health_response_profile(self):
        model = consumer()
        self.assertTrue(model.health_ok(200, 'application/json', b'{"status":"ok"}', elapsed_ms=4999))
        self.assertTrue(model.health_ok(200, 'application/json; charset=utf-8', b'{"status":"ok"}', elapsed_ms=1))
        for status, content_type, body, elapsed in (
            (204, 'application/json', b'{"status":"ok"}', 1),
            (200, 'text/plain', b'{"status":"ok"}', 1),
            (200, 'application/json; charset=latin1', b'{"status":"ok"}', 1),
            (200, 'application/json', b'{"status":"ok","private":1}', 1),
            (200, 'application/json', b'{"status":"ok"}', 5000),
            (200, 'application/json', b'x' * 4097, 1),
        ):
            with self.subTest(status=status, content_type=content_type, elapsed=elapsed):
                self.assertFalse(model.health_ok(status, content_type, body, elapsed))


if __name__ == '__main__':
    unittest.main()
