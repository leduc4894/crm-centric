"""Isolated PostgreSQL bootstrap through the real Compose mounts and entrypoint."""
import json
from pathlib import Path
import sys
import tempfile
import unittest
import uuid

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'scripts'))
from local.compose import Docker, LocalStackConfig
from local.secrets import ensure_secret_state, ensure_workload_secret_state


class WorkloadComposeTests(unittest.TestCase):
    def test_cold_and_warm_workload_bootstrap(self):
        with tempfile.TemporaryDirectory() as temporary:
            project = 'crm-workload-test-' + uuid.uuid4().hex
            state = Path(temporary) / 'secrets'
            docker = Docker(LocalStackConfig(ROOT, project, state))
            ensure_secret_state(state, project, False)
            ensure_workload_secret_state(Path(str(state) + '.workloads'), project, False)
            def compose(*args, timeout=60, check=True):
                return docker.compose(['-f', 'infra/compose/workload-bootstrap.yaml', *args], timeout=timeout, check=check)
            services = json.loads(compose('config', '--format', 'json').stdout)['services']
            workload_passwords = {'crm_' + role + '_password' for role in
                                  ('discovery', 'approval', 'proof', 'reconcile', 'prepare', 'dispatch', 'restart')}
            for name, config in services.items():
                mounted = {secret['source'] for secret in config.get('secrets', [])}
                expected = workload_passwords if name in ('crm-bootstrap', 'crm-workload-bootstrap') else set()
                self.assertEqual(expected, mounted & workload_passwords)
            try:
                compose('build', 'crm-db', 'crm-migrate', timeout=900)
                compose('up', '-d', 'crm-db', '--wait')
                for _ in range(2):
                    for service in ('crm-bootstrap', 'crm-migrate', 'crm-workload-bootstrap'):
                        compose('run', '--no-deps', '--rm', service, timeout=120)
                signature = 'platform.confirm_pending_proof_key(uuid,uuid,uuid,uuid,bytea,uuid)'
                for change in (f'REVOKE EXECUTE ON FUNCTION {signature} FROM crm_proof',
                               f'GRANT EXECUTE ON FUNCTION {signature} TO crm_proof,crm_dispatch'):
                    compose('exec', '-T', 'crm-db', 'psql', '-U', 'postgres', '-d', 'crm',
                            '-v', 'ON_ERROR_STOP=1', '-c', change)
                    result = compose('run', '--no-deps', '--rm', 'crm-workload-bootstrap', check=False)
                    self.assertEqual(1, result.returncode)
                    self.assertTrue('LOCAL_SECRET_STATE_MISMATCH' in (result.stdout + result.stderr))
            finally:
                compose('down', '--volumes', '--remove-orphans')
                docker.call(['image', 'rm', project + '-postgres', project + '-migrator'], check=False)
