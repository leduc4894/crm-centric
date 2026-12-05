"""The raw-byte signed ingress must not expose an unsafe typed SDK method."""
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

import yaml
import prerequisites

from scripts.contracts.generate import filter_sdk_contract


class DirectSdkGenerationTests(unittest.TestCase):
    def test_removes_only_direct_ingress_without_rewriting_other_paths(self):
        document = '''openapi: 3.1.0
paths:
  /api/v1/integrations/events:
    post:
      operationId: ingestLegacy
  /api/v1/integrations/direct-events:
    post:
      operationId: submitDirectEvent
  /api/v1/contacts:
    get:
      operationId: contacts
components:
  schemas: {}
'''
        expected = '''openapi: 3.1.0
paths:
  /api/v1/integrations/events:
    post:
      operationId: ingestLegacy
  /api/v1/contacts:
    get:
      operationId: contacts
components:
  schemas: {}
'''
        self.assertEqual(expected, filter_sdk_contract(document))
        self.assertEqual(expected, filter_sdk_contract(expected))

    def test_rejects_unexpected_direct_operation_instead_of_silently_dropping_it(self):
        for value in (
            '    post:\n      operationId: other\n',
            '    post:\n      operationId: submitDirectEvent\n    get:\n      operationId: readEvent\n',
        ):
            document = 'openapi: 3.1.0\npaths:\n  /api/v1/integrations/direct-events:\n' + value
            with self.subTest(value=value):
                with self.assertRaisesRegex(RuntimeError, '^SDK_GENERATION_UNSUPPORTED$'):
                    filter_sdk_contract(document)

    def test_direct_ingress_may_be_the_last_or_only_path(self):
        direct = '  /api/v1/integrations/direct-events:\n    post:\n      operationId: submitDirectEvent\n'
        self.assertEqual('openapi: 3.1.0\npaths:\n  {}\ncomponents:\n  schemas: {}\n',
                         filter_sdk_contract('openapi: 3.1.0\npaths:\n' + direct + 'components:\n  schemas: {}\n'))
        existing = '  /api/v1/integrations/events:\n    post:\n      operationId: ingestLegacy\n'
        self.assertEqual('paths:\n' + existing + 'components:\n  schemas: {}\n',
                         filter_sdk_contract('paths:\n' + existing + direct + 'components:\n  schemas: {}\n'))

    @unittest.skipUnless(prerequisites.CORVUS[0] and prerequisites.CONSUMERS[0],
                         prerequisites.CORVUS[1] or prerequisites.CONSUMERS[1])
    def test_canonical_generation_hides_unsafe_typed_operation_and_keeps_v1(self):
        root = Path(__file__).resolve().parents[2]
        with tempfile.TemporaryDirectory(prefix='direct-sdk-filter-') as directory:
            clone = Path(directory)
            for name in ('package.json', 'package-lock.json', '.npmrc'):
                shutil.copyfile(root / name, clone / name)
            for name in ('scripts/contracts', 'tools/contracts', 'docs/contracts'):
                shutil.copytree(root / name, clone / name, ignore=shutil.ignore_patterns('__pycache__'))
            package = clone / '.local/plan3-tools/corvus.json.cli.5.8.8.nupkg'
            package.parent.mkdir(parents=True)
            source = root / '.local/plan3-tools/corvus.json.cli.5.8.8.nupkg'
            try:
                os.link(source, package)
            except OSError:
                shutil.copyfile(source, package)
            contract = clone / 'docs/contracts/crm-api.openapi.yaml'
            self.assertIn('/api/v1/integrations/direct-events', yaml.safe_load(contract.read_text())['paths'])
            original = contract.read_bytes()
            generation = subprocess.run([sys.executable, str(clone / 'scripts/contracts/generate.py')], capture_output=True, text=True, timeout=300)
            self.assertEqual(generation.returncode, 0, 'candidate SDK generation failed')
            self.assertEqual(original, contract.read_bytes(), 'SDK filtering modified the canonical contract')
            sdk = clone / 'sdks/dotnet/Crm.Client'
            self.assertFalse(any('SubmitDirectEventAsync' in path.read_text() for path in sdk.rglob('*.cs')))
            ts = (clone / 'sdks/typescript/crm/schema.d.ts').read_text()
            self.assertNotIn('/api/v1/integrations/direct-events', ts)
            self.assertIn('/api/v1/integrations/events', ts)
            self.assertEqual((root / 'sdks/dotnet/Crm.Client/IngestIntegrationEventRequest.cs').read_bytes(),
                             (sdk / 'IngestIntegrationEventRequest.cs').read_bytes())
            self.assertEqual((root / 'tools/contracts/facades/DirectEventSignedRequest.cs').read_bytes(),
                             (sdk / 'DirectEventSignedRequest.cs').read_bytes())


if __name__ == '__main__':
    unittest.main()
