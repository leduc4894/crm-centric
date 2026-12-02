"""The operator template must not pick an unapproved OpenBao image or expose a host port."""
import json
import os
from pathlib import Path
import subprocess
import unittest
import yaml

ROOT = Path(__file__).resolve().parents[2]
EXAMPLE = ROOT / 'infra/openbao/compose.server.example.yaml'


class OpenBaoComposeExampleTests(unittest.TestCase):
    def test_example_requires_an_operator_image_and_is_private_and_nonroot(self):
        self.assertTrue(EXAMPLE.exists(), 'OpenBao server Compose example is missing')
        doc = yaml.safe_load(EXAMPLE.read_text())
        service = doc['services']['openbao']
        self.assertIn('${OPENBAO_IMAGE:?', service['image'])
        self.assertIn('${OPENBAO_UID:?', service['user'])
        self.assertIn('${OPENBAO_GID:?', service['user'])
        self.assertNotIn('ports', service)
        self.assertNotEqual('host', service.get('network_mode'))
        self.assertIn('ALL', service['cap_drop'])
        self.assertTrue(service['read_only'])
        self.assertTrue(any('no-new-privileges' in value for value in service['security_opt']))
        self.assertTrue(any('/openbao/tls:ro' in value for value in service['volumes']))
        self.assertTrue(any('/openbao/data' in value for value in service['volumes']))
        self.assertEqual(True, doc['networks']['crm-secrets']['external'])

    def test_compose_can_render_with_nonsecret_placeholder_configuration(self):
        self.assertTrue(EXAMPLE.exists(), 'OpenBao server Compose example is missing')
        env = {**os.environ, 'OPENBAO_IMAGE': 'example.invalid/openbao@sha256:' + '0' * 64,
               'OPENBAO_UID': '1000', 'OPENBAO_GID': '1000', 'OPENBAO_DATA_DIR': '/tmp/example-data',
               'OPENBAO_TLS_DIR': '/tmp/example-tls', 'CRM_OPENBAO_NETWORK': 'example-private'}
        result = subprocess.run(['docker', 'compose', '-f', str(EXAMPLE), 'config', '--format', 'json'],
                                cwd=ROOT, env=env, capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stderr)
        service = json.loads(result.stdout)['services']['openbao']
        self.assertEqual('1000:1000', service['user'])
        self.assertNotIn('ports', service)
