"""Contract for tenant-admin connection state transitions."""
from pathlib import Path
import unittest
import yaml

ROOT = Path(__file__).resolve().parents[2]


class DirectConnectionLifecycleContractTests(unittest.TestCase):
    def test_activation_and_disable_require_a_version_and_admin_scope(self):
        api = yaml.safe_load((ROOT / 'docs/contracts/crm-api.openapi.yaml').read_text())
        base = '/api/v1/integrations/connections/{id}'
        for action in ('activate', 'disable'):
            with self.subTest(action=action):
                path = api['paths'].get(base + '/' + action)
                self.assertIsNotNone(path)
                op = path['post']
                self.assertEqual(['integrations.install'], op['x-required-scopes'])
                params = op['parameters']
                self.assertTrue(any(p.get('name') == 'If-Match' and p.get('required') for p in params))
                for code in ('200', '403', '404', '409', '412', '428', '503'):
                    self.assertIn(code, op['responses'])

    def test_closed_legacy_schema_rejects_new_states_and_requires_coordinated_upgrade(self):
        import json
        from jsonschema import Draft202012Validator
        legacy = json.loads((ROOT / 'tests/Contract/fixtures/direct-connection-before-lifecycle.schema.json').read_text())
        current = yaml.safe_load((ROOT / 'docs/contracts/crm-api.openapi.yaml').read_text())['components']['schemas']['DirectConnection']
        old_validator = Draft202012Validator(legacy)
        new_validator = Draft202012Validator(current)
        example = {'id': '10000000-0000-4000-8000-000000000001', 'name': 'LMS',
                   'baseUrl': 'https://lms.example.test', 'version': 2}
        self.assertFalse(list(old_validator.iter_errors({**example, 'state': 'draft'})))
        for state in ('active', 'disabled'):
            with self.subTest(state=state):
                self.assertTrue(list(old_validator.iter_errors({**example, 'state': state})))
                self.assertFalse(list(new_validator.iter_errors({**example, 'state': state})))

    def test_breaking_lifecycle_sdk_uses_new_package_versions(self):
        import json
        project = (ROOT / 'sdks/dotnet/Crm.Client/Crm.Client.csproj').read_text()
        self.assertIn('<Version>3.0.0</Version>', project)
        package = json.loads((ROOT / 'sdks/typescript/crm/package.json').read_text())
        self.assertEqual('0.3.0', package['version'])
        web = json.loads((ROOT / 'apps/crm-web/package.json').read_text())
        self.assertEqual('0.3.0', web['dependencies']['@crm-centric/crm-client'])
