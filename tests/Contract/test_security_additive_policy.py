"""Security projection tests for additive operations; no runtime enforcement claim."""
import copy
import unittest

from scripts.contracts.compatibility import security_changed


class AdditiveSecurityPolicyTests(unittest.TestCase):
    def setUp(self):
        self.base = {'security': [{'bearer': []}],
                     'components': {'securitySchemes': {
                         'bearer': {'type': 'http', 'scheme': 'bearer'},
                         'unused': {'type': 'http', 'scheme': 'bearer'}}},
                     'paths': {'/existing': {'get': {'x-required-scopes': ['things.read'],
                                                       'responses': {'200': {'description': 'ok'}}}}}}

    def added(self, security=None, scopes=None):
        candidate = copy.deepcopy(self.base)
        operation = {'responses': {'200': {'description': 'ok'}}, 'x-required-scopes': scopes if scopes is not None else ['things.read']}
        if security is not None:
            operation['security'] = security
        candidate['paths']['/new'] = {'get': operation}
        return candidate

    def test_same_method_and_scope_on_new_resource_still_requires_review(self):
        self.assertTrue(security_changed(self.base, self.added([{'bearer': []}]), 'crm-api.openapi.yaml'))
        self.assertTrue(security_changed(self.base, self.added(), 'crm-api.openapi.yaml'))

    def test_or_recombination_of_existing_profiles_still_requires_review(self):
        baseline = copy.deepcopy(self.base)
        baseline['paths']['/other'] = {'get': {'security': [{'unused': []}], 'x-required-scopes': ['things.read']}}
        candidate = copy.deepcopy(baseline)
        candidate['paths']['/new'] = {'get': {'security': [{'bearer': []}, {'unused': []}],
                                              'x-required-scopes': ['things.read']}}
        self.assertTrue(security_changed(baseline, candidate, 'crm-api.openapi.yaml'))

    def test_empty_or_weaker_alternative_never_passes(self):
        for value in ([], [{}], [{'bearer': []}, {}], [{'missing': []}], [{'unused': []}]):
            with self.subTest(security=value):
                self.assertTrue(security_changed(self.base, self.added(value), 'crm-api.openapi.yaml'))

    def test_scope_must_be_nonempty_valid_and_previously_defined(self):
        for scopes in ([], [''], ['new.scope'], ['things.read', 'things.read'], [42]):
            with self.subTest(scopes=scopes):
                self.assertTrue(security_changed(self.base, self.added([{'bearer': []}], scopes), 'crm-api.openapi.yaml'))

    def test_new_or_modified_even_unused_scheme_requires_review(self):
        for change in ('add', 'modify', 'delete'):
            candidate = self.added([{'bearer': []}])
            schemes = candidate['components']['securitySchemes']
            if change == 'add': schemes['newMTLS'] = {'type':'mutualTLS'}
            elif change == 'modify': schemes['unused']['scheme'] = 'basic'
            else: del schemes['unused']
            with self.subTest(change=change):
                self.assertTrue(security_changed(self.base, candidate, 'crm-api.openapi.yaml'))

    def test_new_operation_cannot_reuse_scope_profile_for_different_method(self):
        candidate = self.added([{'bearer': []}])
        candidate['paths']['/new']['patch'] = candidate['paths']['/new'].pop('get')
        self.assertTrue(security_changed(self.base, candidate, 'crm-api.openapi.yaml'))

    def test_existing_operation_security_change_still_fails(self):
        candidate = self.added([{'bearer': []}])
        candidate['paths']['/existing']['get']['x-required-scopes'] = []
        self.assertTrue(security_changed(self.base, candidate, 'crm-api.openapi.yaml'))

    def test_existing_tenant_selector_change_is_security_change(self):
        baseline = copy.deepcopy(self.base)
        baseline['paths']['/existing']['get']['parameters'] = [
            {'name':'X-Tenant-Id', 'in':'header', 'required':True, 'schema':{'type':'string'}}]
        candidate = copy.deepcopy(baseline)
        candidate['paths']['/existing']['get']['parameters'][0]['required'] = False
        self.assertTrue(security_changed(baseline, candidate, 'crm-api.openapi.yaml'))

    def test_referenced_tenant_selector_change_is_security_change(self):
        baseline = copy.deepcopy(self.base)
        baseline['components']['parameters'] = {'TenantContext': {'name':'X-Tenant-Id', 'in':'header', 'required':True}}
        baseline['paths']['/existing']['parameters'] = [{'$ref':'#/components/parameters/TenantContext'}]
        candidate = copy.deepcopy(baseline)
        self.assertFalse(security_changed(baseline, candidate, 'crm-api.openapi.yaml'))
        candidate['components']['parameters']['TenantContext']['required'] = False
        self.assertTrue(security_changed(baseline, candidate, 'crm-api.openapi.yaml'))

    def test_new_anonymous_operations_fail_closed(self):
        baseline = {'security': [], 'paths': {'/health': {'get': {'responses': {'200': {'description': 'ok'}}}}}}
        candidate = copy.deepcopy(baseline)
        candidate['paths']['/new'] = {'get': {'responses': {'200': {'description': 'ok'}}}}
        self.assertTrue(security_changed(baseline, candidate, 'platform-operations.openapi.yaml'))


if __name__ == '__main__':
    unittest.main()
