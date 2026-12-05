"""Consumer contract for permanent connection retirement; no runtime claims."""
from pathlib import Path
import unittest

import yaml
from jsonschema import Draft202012Validator, FormatChecker

ROOT = Path(__file__).resolve().parents[2]


class DirectConnectionRetirementContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.api = yaml.safe_load((ROOT / 'docs/contracts/crm-api.openapi.yaml').read_text())

    def test_additive_retirement_routes_have_scopes_preconditions_and_errors(self):
        base = '/api/v1/integrations/connections/{id}'
        for suffix, method in [('/retire', 'post'), ('/retirement', 'get')]:
            with self.subTest(suffix=suffix):
                self.assertIn(base + suffix, self.api['paths'])
                path = self.api['paths'][base + suffix]
                self.assertTrue(any(p.get('name') == 'id' and p.get('required') and p.get('in') == 'path'
                                    for p in path['parameters']))
                operation = path[method]
                self.assertEqual(['integrations.install'], operation['x-required-scopes'])
                self.assertEqual(['DirectConnectionRetirement'], operation['tags'])
                self.assertEqual('#/components/schemas/' + ('DirectConnectionRetirementReceipt' if method == 'post' else 'DirectConnectionRetirement'),
                    operation['responses']['200']['content']['application/json']['schema']['$ref'])
                self.assertTrue(operation['responses']['200']['headers']['ETag']['required'])
                for status in ('400', '401', '403', '404', '503'):
                    self.assertEqual('#/components/responses/Problem', operation['responses'][status]['$ref'])
                if method == 'post':
                    self.assertNotIn('requestBody', operation)
                    self.assertTrue(any(p.get('name') == 'If-Match' and p.get('required')
                                        for p in operation['parameters']))
                    for status in ('409', '412', '428'):
                        self.assertEqual('#/components/responses/Problem', operation['responses'][status]['$ref'])
                    self.assertIn('DIRECT_CONNECTION_WORK_PENDING', operation['responses']['409']['description'])
                    self.assertIn('DIRECT_CONNECTION_OPERATIONS_PENDING', operation['responses']['409']['description'])

    def test_retirement_receipt_is_closed_and_accepts_nullable_timestamp(self):
        self.assertIn('DirectConnectionRetirement', self.api['components']['schemas'])
        schema = self.api['components']['schemas']['DirectConnectionRetirement']
        validator = Draft202012Validator(schema, format_checker=FormatChecker())
        receipt = {'connectionId': '10000000-0000-4000-8000-000000000001', 'retiredAt': None, 'version': 1}
        self.assertFalse(list(validator.iter_errors(receipt)))
        self.assertFalse(list(validator.iter_errors({**receipt, 'retiredAt': '2026-12-03T01:02:03Z', 'version': 2})))
        for invalid in ({**receipt, 'retiredAt': 'not-a-time'}, {**receipt, 'tenantId': 'forged'},
                        {**receipt, 'version': 0}, {key: value for key, value in receipt.items() if key != 'retiredAt'}):
            with self.subTest(invalid=invalid):
                self.assertTrue(list(validator.iter_errors(invalid)))

    def test_successful_retirement_receipt_requires_timestamp(self):
        schema = self.api['components']['schemas']['DirectConnectionRetirementReceipt']
        validator = Draft202012Validator(schema, format_checker=FormatChecker())
        receipt = {'connectionId': '10000000-0000-4000-8000-000000000001', 'retiredAt': '2026-12-03T01:02:03Z', 'version': 2}
        self.assertFalse(list(validator.iter_errors(receipt)))
        self.assertTrue(list(validator.iter_errors({**receipt, 'retiredAt': None})))

    def test_existing_closed_connection_shape_is_unchanged(self):
        schema = self.api['components']['schemas']['DirectConnection']
        self.assertFalse(schema['additionalProperties'])
        self.assertEqual({'id', 'name', 'baseUrl', 'state', 'version'}, set(schema['properties']))
        self.assertEqual(['draft', 'active', 'disabled'], schema['properties']['state']['enum'])
        validator = Draft202012Validator(schema)
        legacy = {'id': '10000000-0000-4000-8000-000000000001', 'name': 'LMS',
                  'baseUrl': 'https://lms.example.test', 'state': 'disabled', 'version': 2}
        self.assertFalse(list(validator.iter_errors(legacy)))
        self.assertTrue(list(validator.iter_errors({**legacy, 'state': 'retired'})))
        self.assertTrue(list(validator.iter_errors({**legacy, 'retiredAt': '2026-12-03T01:02:03Z'})))


if __name__ == '__main__':
    unittest.main()
