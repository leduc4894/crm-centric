"""Direct outbound action catalog consumer contract."""
from pathlib import Path
import unittest
import yaml

ROOT = Path(__file__).resolve().parents[2]


class DirectActionCatalogContractTests(unittest.TestCase):
    def test_action_catalog_is_scoped_and_declares_fixed_method_and_path(self):
        api = yaml.safe_load((ROOT / 'docs/contracts/crm-api.openapi.yaml').read_text())
        path = api['paths'].get('/api/v1/integrations/connections/{id}/action-catalog/{version}')
        self.assertIsNotNone(path)
        for method in ('get', 'put'):
            self.assertEqual(['integrations.install'], path[method]['x-required-scopes'])
        self.assertTrue(any(p.get('name') == 'If-Match' and p.get('required') for p in path['put'].get('parameters', [])))
        self.assertIn('ETag', path['put']['responses']['201']['headers'])
        self.assertIn('412', path['put']['responses'])
        self.assertIn('428', path['put']['responses'])
        schema = api['components']['schemas']['DirectActionCatalogEntry']
        self.assertFalse(schema['additionalProperties'])
        self.assertEqual({'method', 'path', 'schemaVersion', 'emailPointer', 'inputSchema', 'outputSchema'}, set(schema['required']))
        self.assertEqual({'GET', 'POST', 'PUT', 'PATCH', 'DELETE'}, set(schema['properties']['method']['enum']))
