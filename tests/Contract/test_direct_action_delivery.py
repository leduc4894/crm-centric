"""Consumer checks for the proposed, versioned direct action delivery API."""
from pathlib import Path
import unittest
from jsonschema import Draft202012Validator
import yaml

ROOT = Path(__file__).resolve().parents[2]


class DirectActionDeliveryContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.api = yaml.safe_load((ROOT / 'docs/contracts/crm-api.openapi.yaml').read_text())
        cls.schemas = cls.api['components']['schemas']

    def test_capability_is_versioned_closed_and_defaults_to_unverified(self):
        schema = self.schemas['DirectActionDeliveryCapability']
        self.assertFalse(schema['additionalProperties'])
        guarantee = schema['properties']['deliveryGuarantee']
        self.assertEqual({'unverified', 'receiver_idempotent'}, set(guarantee['enum']))
        self.assertEqual('unverified', guarantee['default'])
        completion = schema['properties']['completionGuarantee']
        self.assertEqual({'unverified', 'synchronous_effect'}, set(completion['enum']))
        self.assertEqual('unverified', completion['default'])
        self.assertIn('dedupRetentionSeconds', schema['properties'])
        validate = Draft202012Validator(schema)
        for good in ({}, {'deliveryGuarantee': 'unverified'}, {'deliveryGuarantee': 'receiver_idempotent', 'dedupRetentionSeconds': 86400}):
            self.assertTrue(validate.is_valid(good), good)
        for bad in ({'deliveryGuarantee': 'unknown'}, {'deliveryGuarantee': 'receiver_idempotent'}, {'deliveryGuarantee': 'receiver_idempotent', 'dedupRetentionSeconds': 86399}, {'completionGuarantee': 'future'}, {'unexpected': True}):
            self.assertFalse(validate.is_valid(bad), bad)
        path = self.api['paths']['/api/v2/integrations/connections/{id}/action-catalog/{version}']
        self.assertEqual(['integrations.install'], path['put']['x-required-scopes'])
        self.assertIn('If-Match', [p['name'] for p in path['put']['parameters'] if p.get('required')])

    def test_catalog_v2_rejects_unsafe_paths(self):
        path = self.schemas['DirectActionCatalogEntryV2']['properties']['path']
        validate = Draft202012Validator(path)
        for good in ('/', '/v1/actions', '/v1/file.name', '/-_/~'):
            self.assertTrue(validate.is_valid(good), good)
        for bad in ('//host/path', '/a//b', '/a/../b', '/./b', '/a\\b', '/a%2fb', '/a?b', '/a#b', 'https://example.test', '/é'):
            self.assertFalse(validate.is_valid(bad), bad)

    def test_status_contains_only_safe_metadata(self):
        status = self.schemas['DirectActionDeliveryStatus']
        self.assertFalse(status['additionalProperties'])
        self.assertEqual({'actionId', 'state', 'attemptCount', 'reasonToken', 'correlationId'}, set(status['properties']))
        get = self.api['paths']['/api/v1/integrations/actions/{actionId}']['get']
        self.assertEqual(['integrations.install'], get['x-required-scopes'])
        self.assertIn('no-store', str(get['responses']['200']['headers']['Cache-Control']))
        self.assertIn('ETag', get['responses']['200']['headers'])

    def test_operator_list_is_paginated_and_safe(self):
        operation = self.api['paths']['/api/v1/integrations/actions']['get']
        self.assertEqual(['integrations.install'], operation['x-required-scopes'])
        self.assertIn('owner or admin', operation['description'].lower())
        self.assertIn('no-store', str(operation['responses']['200']['headers']['Cache-Control']))
        page = self.schemas['DirectActionDeliveryPage']
        self.assertFalse(page['additionalProperties'])
        self.assertEqual({'items', 'nextCursor'}, set(page['properties']))
        self.assertEqual('#/components/schemas/DirectActionDeliveryStatus', page['properties']['items']['items']['$ref'])

    def test_reconciliation_requires_authority_idempotency_and_precondition(self):
        op = self.api['paths']['/api/v1/integrations/actions/{actionId}/reconciliation']['post']
        self.assertEqual(['integrations.install'], op['x-required-scopes'])
        self.assertIn('owner or admin', op['description'].lower())
        required = {p['name'] for p in op['parameters'] if p.get('required')}
        self.assertTrue({'Idempotency-Key', 'If-Match'} <= required)
        self.assertEqual({'confirmed_success', 'confirmed_not_applied'}, set(self.schemas['DirectActionReconciliation']['properties']['outcome']['enum']))
        self.assertNotIn('retry', self.schemas['DirectActionReconciliation']['properties'])

    def test_existing_catalog_stays_closed_and_unchanged(self):
        catalog = self.schemas['DirectActionCatalogEntry']
        self.assertFalse(catalog['additionalProperties'])
        self.assertNotIn('deliveryGuarantee', catalog['properties'])
        self.assertIn('/api/v1/integrations/direct-events', self.api['paths'])
