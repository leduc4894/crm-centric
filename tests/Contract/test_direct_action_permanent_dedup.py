"""Contract-first checks for opt-in permanent receiver deduplication."""
from pathlib import Path
import unittest
import yaml
from jsonschema import Draft202012Validator

ROOT = Path(__file__).resolve().parents[2]

class PermanentDedupContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.api = yaml.safe_load((ROOT / 'docs/contracts/crm-api.openapi.yaml').read_text())
        cls.schemas = cls.api['components']['schemas']

    def test_v3_capability_is_explicit_closed_and_never_inferred(self):
        schema = self.schemas['DirectActionPermanentDedupCapability']
        validator = Draft202012Validator(schema)
        self.assertTrue(validator.is_valid({'mode': 'receiver_permanent_dedup_v1'}))
        for value in ({}, {'mode': 'receiver_idempotent'}, {'mode': 'receiver_permanent_dedup_v1', 'dedupRetentionSeconds': 86400}, {'mode': 'receiver_permanent_dedup_v1', 'extra': True}, {'mode': 'receiver_permanent_dedup_v1', 'completionGuarantee': 'other'}):
            self.assertFalse(validator.is_valid(value), value)
        v2 = self.schemas['DirectActionDeliveryCapability']['properties']['deliveryGuarantee']['enum']
        self.assertNotIn('receiver_permanent_dedup_v1', v2)

    def test_v3_path_is_separate_and_operator_controlled(self):
        v3 = self.api['paths']['/api/v3/integrations/connections/{id}/action-catalog/{version}']
        for method in ('get', 'put'):
            self.assertEqual(['integrations.install'], v3[method]['x-required-scopes'])
        self.assertIn('If-Match', [p['name'] for p in v3['put']['parameters'] if p.get('required')])
        entry = self.schemas['DirectActionCatalogEntryV3']
        self.assertIn('deliveryCapability', entry['required'])
        self.assertEqual('#/components/schemas/DirectActionPermanentDedupCapability', entry['properties']['deliveryCapability']['$ref'])

if __name__ == '__main__':
    unittest.main()
