"""Wire envelope for direct events; authentication and admission require integration tests."""
import copy
import json
from pathlib import Path
import unittest

from jsonschema import Draft202012Validator, FormatChecker

ROOT = Path(__file__).resolve().parents[2]
SCHEMA = ROOT / 'docs/contracts/direct-event.schema.json'


class DirectEventEnvelopeTests(unittest.TestCase):
    def test_envelope_is_closed_and_requires_expected_fields(self):
        self.assertTrue(SCHEMA.exists(), 'direct event envelope schema is missing')
        validator = Draft202012Validator(json.loads(SCHEMA.read_text()), format_checker=FormatChecker())
        event = {'specversion': '1.0', 'id': 'evt-1', 'source': 'https://lms.example.test',
                 'type': 'course.registered', 'time': '2026-12-01T12:00:00Z',
                 'data': {'email': 'person@example.test'}}
        self.assertFalse(list(validator.iter_errors(event)))
        for field in event:
            with self.subTest(missing=field):
                altered = copy.deepcopy(event)
                del altered[field]
                self.assertTrue(list(validator.iter_errors(altered)))
        for field, value in [('extra', 'x'), ('specversion', '2.0'), ('id', 'bad id'),
                             ('time', 'not-a-time'), ('data', []), ('id', 'evt-1\n')]:
            with self.subTest(field=field):
                altered = {**event, field: value}
                self.assertTrue(list(validator.iter_errors(altered)))

    def test_direct_event_route_documents_signed_headers_and_receipt(self):
        import yaml
        api = yaml.safe_load((ROOT / 'docs/superpowers/specs/2026-12-02-direct-event-ingress-contract-candidate.yaml').read_text())
        route = api['paths'].get('/api/v1/integrations/direct-events')
        self.assertIsNotNone(route, 'direct-event route contract is missing')
        operation = route['post']
        self.assertEqual([{'directWebhookSignature': []}], operation['security'])
        self.assertEqual('X-Event-Signature', api['components']['securitySchemes']['directWebhookSignature']['name'])
        names = {p['name'] for p in operation['parameters']}
        self.assertEqual({'X-Connection-Id', 'X-Webhook-Key-Id', 'X-Event-Id', 'X-Event-Timestamp',
                          'X-Event-Schema-Version', 'X-Event-Signature'}, names)
        self.assertIn('202', operation['responses'])
        self.assertIn('409', operation['responses'])
        self.assertIn('503', operation['responses'])
        published = yaml.safe_load((ROOT / 'docs/contracts/crm-api.openapi.yaml').read_text())
        published_operation = published['paths']['/api/v1/integrations/direct-events']['post']
        self.assertEqual(operation['security'], published_operation['security'])
        self.assertEqual(names, {p['name'] for p in published_operation['parameters']})
        self.assertTrue(set(operation['responses']) <= set(published_operation['responses']))

    def test_published_ingress_schema_references_validate_consumer_examples(self):
        import yaml
        api_file = ROOT / 'docs/contracts/crm-api.openapi.yaml'
        api = yaml.safe_load(api_file.read_text())
        operation = api['paths']['/api/v1/integrations/direct-events']['post']
        request_ref = operation['requestBody']['content']['application/cloudevents+json']['schema']['$ref']
        request_schema = json.loads((api_file.parent / request_ref).resolve(strict=True).read_text())
        request = Draft202012Validator(request_schema, format_checker=FormatChecker())
        event = {'specversion': '1.0', 'id': 'evt-1', 'source': 'urn:test', 'type': 'registered',
                 'time': '2026-12-01t12:00:00z', 'data': {'email': 'person@example.test'}}
        self.assertTrue(request.is_valid(event))
        self.assertFalse(request.is_valid({**event, 'extension': True}))
        response_ref = operation['responses']['202']['content']['application/json']['schema']['$ref']
        self.assertTrue(response_ref.startswith('#/'))
        schema = api
        for segment in response_ref[2:].split('/'):
            schema = schema[segment.replace('~1', '/').replace('~0', '~')]
        receipt = Draft202012Validator(schema, format_checker=FormatChecker())
        self.assertTrue(receipt.is_valid({'inboxId': '00000000-0000-4000-8000-000000000001', 'status': 'accepted'}))
        self.assertFalse(receipt.is_valid({'inboxId': '00000000-0000-4000-8000-000000000001', 'status': 'pending'}))

    def test_catalog_contract_is_scoped_and_versioned(self):
        import yaml
        api = yaml.safe_load((ROOT / 'docs/contracts/crm-api.openapi.yaml').read_text())
        route = api['paths'].get('/api/v1/integrations/connections/{id}/event-catalog/{version}')
        self.assertIsNotNone(route, 'event catalog contract is missing')
        for method in ('get', 'put'):
            self.assertEqual(['integrations.install'], route[method]['x-required-scopes'])
        self.assertTrue(any(p.get('name') == 'If-Match' and p.get('required') for p in route['put'].get('parameters', [])))
        self.assertIn('ETag', route['put']['responses']['201']['headers'])
        self.assertIn('412', route['put']['responses'])
        self.assertIn('428', route['put']['responses'])
        catalog = api['components']['schemas']['DirectEventCatalogEntry']
        self.assertFalse(catalog['additionalProperties'])
        self.assertEqual({'source', 'type', 'schemaVersion', 'emailPointer', 'dataSchema'}, set(catalog['required']))

    def test_ingress_headers_and_responses_are_closed(self):
        import yaml
        api = yaml.safe_load((ROOT / 'docs/superpowers/specs/2026-12-02-direct-event-ingress-contract-candidate.yaml').read_text())
        operation = api['paths']['/api/v1/integrations/direct-events']['post']
        headers = {p['name']: p for p in operation['parameters']}
        self.assertEqual(6, len(headers))
        for header in headers.values():
            self.assertEqual('header', header['in'])
            self.assertTrue(header['required'])
        version = Draft202012Validator(headers['X-Event-Schema-Version']['schema'])
        for value in ('1', '999999999'):
            self.assertTrue(version.is_valid(value), value)
        for value in ('0', '01', '-1', '1000000000', '1\n', ' 1', '1 '):
            self.assertFalse(version.is_valid(value), repr(value))
        self.assertTrue(operation['requestBody']['required'])
        self.assertEqual({'application/cloudevents+json'}, set(operation['requestBody']['content']))
        self.assertTrue({'202', '400', '401', '403', '409', '413', '415', '429', '503'} <= set(operation['responses']))
        receipt = api['components']['schemas']['DirectEventReceipt']
        self.assertEqual({'inboxId', 'status'}, set(receipt['required']))
        self.assertEqual({'accepted', 'duplicate'}, set(receipt['properties']['status']['enum']))

    def test_all_signed_header_patterns_reject_a_trailing_newline(self):
        import yaml
        api = yaml.safe_load((ROOT / 'docs/superpowers/specs/2026-12-02-direct-event-ingress-contract-candidate.yaml').read_text())
        parameters = api['paths']['/api/v1/integrations/direct-events']['post']['parameters']
        examples = {'X-Connection-Id': '00000000-0000-0000-0000-000000000000',
                    'X-Webhook-Key-Id': 'key1', 'X-Event-Id': 'event1',
                    'X-Event-Timestamp': '1', 'X-Event-Schema-Version': '1',
                    'X-Event-Signature': 'v1=' + 'a' * 64}
        for parameter in parameters:
            with self.subTest(header=parameter['name']):
                validator = Draft202012Validator(parameter['schema'])
                value = examples[parameter['name']]
                self.assertTrue(validator.is_valid(value))
                self.assertFalse(validator.is_valid(value + '\n'))

    def test_candidate_request_and_receipt_references_validate_consumer_examples(self):
        import yaml
        candidate = ROOT / 'docs/superpowers/specs/2026-12-02-direct-event-ingress-contract-candidate.yaml'
        api = yaml.safe_load(candidate.read_text())
        operation = api['paths']['/api/v1/integrations/direct-events']['post']
        request_ref = operation['requestBody']['content']['application/cloudevents+json']['schema']['$ref']
        self.assertFalse(request_ref.startswith(('http:', 'https:', '#')))
        request_schema = json.loads((candidate.parent / request_ref).resolve(strict=True).read_text())
        request = Draft202012Validator(request_schema, format_checker=FormatChecker())
        event = {'specversion': '1.0', 'id': 'evt-1', 'source': 'https://sender.example.test',
                 'type': 'course.registered', 'time': '2026-12-01T12:00:00Z',
                 'data': {'email': 'person@example.test'}}
        self.assertTrue(request.is_valid(event))
        for invalid in ({**event, 'id': 'evt-1\n'}, {**event, 'extra': True},
                        {k: v for k, v in event.items() if k != 'data'}):
            self.assertFalse(request.is_valid(invalid))

        response_ref = operation['responses']['202']['content']['application/json']['schema']['$ref']
        self.assertTrue(response_ref.startswith('#/'))
        response_schema = api
        for segment in response_ref[2:].split('/'):
            response_schema = response_schema[segment.replace('~1', '/').replace('~0', '~')]
        receipt = Draft202012Validator(response_schema, format_checker=FormatChecker())
        example = {'inboxId': '00000000-0000-4000-8000-000000000001', 'status': 'accepted'}
        self.assertTrue(receipt.is_valid(example))
        self.assertTrue(receipt.is_valid({**example, 'status': 'duplicate'}))
        for invalid in ({**example, 'status': 'pending'}, {'status': 'accepted'},
                        {**example, 'inboxId': 'not-a-uuid'}, {**example, 'extra': True}):
            self.assertFalse(receipt.is_valid(invalid))
