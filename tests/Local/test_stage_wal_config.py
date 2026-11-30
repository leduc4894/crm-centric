import importlib.util
from pathlib import Path
import subprocess
import tempfile
import unittest

SCRIPT = Path(__file__).resolve().parents[2] / 'infra/stage/wal_config.py'


class WalConfigTests(unittest.TestCase):
    def setUp(self):
        spec = importlib.util.spec_from_file_location('wal_config', SCRIPT)
        self.module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(self.module)
        self.env = {
            'R2_ENDPOINT': 'https://' + 'a' * 32 + '.r2.cloudflarestorage.com/crm',
            'R2_BUCKET': 'crm',
            'R2_ACCESS_KEY_ID': 'testkey',
            'R2_SECRET_ACCESS_KEY': 'testsecret',
        }

    def test_tls_encryption_and_bucket_path(self):
        config = self.module.render(self.env, 'c' * 64, '/crm-stage')
        self.assertIn('repo1-storage-verify-tls=y', config)
        self.assertIn('repo1-cipher-type=aes-256-cbc', config)
        self.assertIn('.r2.cloudflarestorage.com\n', config)
        self.assertIn('repo1-s3-uri-style=path', config)

    def test_reject_endpoint_and_config_injection(self):
        for endpoint in ('http://bad', self.env['R2_ENDPOINT'] + '/extra',
                         self.env['R2_ENDPOINT'] + '?query'):
            with self.assertRaises(ValueError):
                self.module.render(dict(self.env, R2_ENDPOINT=endpoint), 'c' * 64, '/crm-stage')
        with self.assertRaises(ValueError):
            self.module.render(dict(self.env, R2_ACCESS_KEY_ID='key\nprocess-max=9'), 'c' * 64, '/crm-stage')

    def test_private_files_and_exclusive_publication(self):
        with tempfile.TemporaryDirectory() as tmp:
            target = Path(tmp) / 'config'
            self.module.publish(target, 'hello')
            self.assertEqual(target.stat().st_mode & 0o777, 0o600)
            with self.assertRaises(FileExistsError):
                self.module.publish(target, 'new')
            self.assertEqual(self.module.private_read(target), 'hello')
            target.chmod(0o644)
            with self.assertRaises(ValueError):
                self.module.private_read(target)

    def test_operation_rejects_extra_arguments_without_echoing_values(self):
        script = SCRIPT.with_name('wal_operation.sh')
        for args in (['check', 'unexpected-value'], ['archive-push', 'unexpected-value']):
            result = subprocess.run([str(script), *args], capture_output=True, text=True)
            self.assertEqual(result.returncode, 2)
            self.assertRegex(result.stderr, r'^WAL_[A-Z_]+ correlation=[0-9a-f-]{36}\n$')
            self.assertEqual(result.stdout, '')

    def test_rejected_cli_config_reports_correlation_without_input(self):
        with tempfile.TemporaryDirectory() as tmp:
            secret_file = Path(tmp) / 'bad'
            secret_file.write_text('private-fixture-value')
            secret_file.chmod(0o600)
            args = ['python3', str(SCRIPT), '--env', str(secret_file), '--key', str(secret_file),
                    '--prefix', '/crm-stage', '--output', str(Path(tmp) / 'config')]
            results = [subprocess.run(args, capture_output=True, text=True) for _ in range(2)]
            for result in results:
                self.assertNotEqual(result.returncode, 0)
                self.assertEqual(result.stdout, '')
                self.assertRegex(result.stderr, r'^WAL_CONFIG_REJECTED correlation=[0-9a-f-]{36}\n$')
            self.assertNotEqual(results[0].stderr, results[1].stderr)
