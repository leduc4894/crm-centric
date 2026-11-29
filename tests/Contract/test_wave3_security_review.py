"""Exact assistant-reviewed contract only; never evidence of runtime enforcement."""
import copy
import shutil
import subprocess
import tempfile
import tarfile
import unittest
from unittest.mock import patch
from pathlib import Path

import yaml
from scripts.contracts import compatibility
import prerequisites

ROOT = Path(__file__).resolve().parents[2]
BASE = 'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6'
OPENAPI = 'docs/contracts/crm-api.openapi.yaml'


@unittest.skipUnless(prerequisites.reviewed_git_history_available(BASE),'the reviewed git history is unavailable')
class Wave3SecurityReviewTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.review_tmp = tempfile.TemporaryDirectory()
        cls.reviewed_repo = Path(cls.review_tmp.name) / 'reviewed'
        subprocess.run(['git', 'clone', '--shared', '--no-checkout', str(ROOT), str(cls.reviewed_repo)], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        subprocess.run(['git', '-C', str(cls.reviewed_repo), 'checkout', '--detach', 'HEAD'], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        shutil.rmtree(cls.reviewed_repo / 'docs/contracts')
        with tarfile.open(ROOT / 'tests/Contract/fixtures/wave3_review/reviewed-contract.tar.gz') as archive:
            archive.extractall(cls.reviewed_repo, filter='data')

    @classmethod
    def tearDownClass(cls):
        cls.review_tmp.cleanup()

    def setUp(self):
        # Isolate the frozen security fixture from current policy preflight.
        self.policy = patch.object(compatibility, 'check_baseline_configuration', return_value=None)
        self.policy.start()
        self.addCleanup(self.policy.stop)
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.repo = Path(self.tmp.name)
        for dirname in ('docs/contracts',):
            shutil.copytree(self.reviewed_repo / dirname, self.repo / dirname)
        for filename in ('docs/architecture/13-ADR-023-INSTALLATION-CONTRACT.md',
                         'docs/architecture/09-ADR-019-ACCESS-TOKEN-PROFILE.md',
                         'docs/architecture/07-P0-ACCESS-AND-STATE.md',
                         'tests/Contract/test_wave3_security_contract.py',
                         'tests/Contract/tools/installation_gate_profile_consumer.py'):
            dest = self.repo / filename
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(self.reviewed_repo / filename, dest)
        self.old = yaml.safe_load(subprocess.check_output(['git', 'show', f'{BASE}:{OPENAPI}'], cwd=ROOT))
        self.new = yaml.safe_load((self.repo / OPENAPI).read_bytes())

    def reviewed(self, base=BASE, enabled=True, now=1795737600, old=None, new=None):
        return compatibility.reviewed_security_change(base, OPENAPI, old or self.old,
                                                       new or self.new, self.repo, enabled, now=now)

    def test_opt_in_unchanged_and_additive_continue_normal_checks(self):
        from scripts.contracts import sdk_surface
        contracts = self.repo / 'docs/contracts'
        shutil.rmtree(contracts)
        paths = subprocess.check_output(['git', 'ls-tree', '-r', '--name-only', BASE, '--', 'docs/contracts'], cwd=ROOT, text=True).splitlines()
        for name in paths:
            path = self.repo / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(subprocess.check_output(['git', 'show', f'{BASE}:{name}'], cwd=ROOT))
        actual_git = compatibility.git
        actual_run = subprocess.run
        def run(command, *args, **kwargs):
            if command[:2] == ['docker', 'run'] and '/oasdiff' in command:
                return subprocess.CompletedProcess(command, 0, b'[]', b'')
            return actual_run(command, *args, **kwargs)
        def gate():
            with patch.object(compatibility, 'git', side_effect=lambda repo, *args: actual_git(ROOT, *args)), \
                 patch.object(compatibility.subprocess, 'run', side_effect=run), \
                 patch.object(sdk_surface, 'prepare', return_value=object()), \
                 patch.object(sdk_surface, 'compare', return_value=True):
                return compatibility.evaluate_contract_snapshots(BASE, paths, self.repo, {},
                    {'dockerImage':'fixture', 'breakOn':'WARN'}, ROOT / 'fixture', mvp_review=True)
        self.assertEqual(gate()['reason'], 'CONTRACT_COMPATIBLE')
        (contracts / 'additive.schema.json').write_text('{"$schema":"https://json-schema.org/draft/2020-12/schema","type":"string"}')
        self.assertEqual(gate()['reason'], 'CONTRACT_COMPATIBLE')
        openapi = contracts / 'crm-api.openapi.yaml'
        original = openapi.read_text()
        changed = yaml.safe_load(original)
        changed['components']['securitySchemes']['bearerAuth']['scheme'] = 'basic'
        openapi.write_text(yaml.safe_dump(changed))
        self.assertEqual(gate()['reason'], 'SECURITY_REVIEW_REQUIRED')
        changed = yaml.safe_load(original)
        del changed['paths']['/api/v1/tenants']['get']['responses']['200']
        openapi.write_text(yaml.safe_dump(changed))
        self.assertEqual(gate()['reason'], 'CONTRACT_BREAKING')

    def test_mutable_workspace_cannot_provide_review_authority(self):
        # A live worktree is not the snapshot consumed by oasdiff and can be
        # swapped back after review; absent a protected owner it must fail closed.
        self.assertFalse(self.reviewed())

    def test_role_policy_change_invalidates_review(self):
        path = self.repo / 'docs/architecture/07-P0-ACCESS-AND-STATE.md'
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes((ROOT / 'docs/architecture/07-P0-ACCESS-AND-STATE.md').read_bytes() + b' ')
        self.assertFalse(self.reviewed())

    def test_review_uses_materialized_snapshot_and_detects_swap(self):
        snapshot = self.repo / 'candidate'
        snapshot.mkdir()
        shutil.copytree(self.repo / 'docs/contracts', snapshot / 'docs/contracts')
        for name in ('docs/architecture/13-ADR-023-INSTALLATION-CONTRACT.md',
                     'docs/architecture/09-ADR-019-ACCESS-TOKEN-PROFILE.md',
                     'docs/architecture/07-P0-ACCESS-AND-STATE.md',
                     'tests/Contract/test_wave3_security_contract.py',
                     'tests/Contract/tools/installation_gate_profile_consumer.py'):
            target = snapshot / name
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(self.reviewed_repo / name, target)
        check = compatibility.wave3_snapshot_matches
        self.assertTrue(check(snapshot))
        path = snapshot / OPENAPI
        data = path.read_bytes()
        path.write_bytes(data + b' ')
        self.assertFalse(check(snapshot))
        path.write_bytes(data)
        self.assertTrue(check(snapshot))
        files = [p for p in (snapshot / 'docs/contracts').rglob('*') if p.is_file()]
        files += [snapshot / name for name in compatibility.WAVE3_EVIDENCE]
        for path in files:
            with self.subTest(path=path):
                data = path.read_bytes()
                path.write_bytes(data + b' ')
                self.assertFalse(check(snapshot))
                path.write_bytes(data)
        added = snapshot / 'docs/contracts/unreviewed.schema.json'
        added.write_text('{}')
        self.assertFalse(check(snapshot))
        added.unlink()
        role = snapshot / 'docs/architecture/07-P0-ACCESS-AND-STATE.md'
        role.unlink()
        self.assertFalse(check(snapshot))
        shutil.copyfile(ROOT / 'docs/architecture/07-P0-ACCESS-AND-STATE.md', role)
        architecture = snapshot / 'docs/architecture'
        moved = snapshot / 'architecture-copy'
        architecture.rename(moved)
        architecture.symlink_to(moved, target_is_directory=True)
        self.assertFalse(check(snapshot))

    def test_snapshot_swapped_during_materialization_is_rejected(self):
        original = shutil.copytree
        def swapped(source, destination, *args, **kwargs):
            result = original(source, destination, *args, **kwargs)
            if str(destination).endswith('/current/docs/contracts'):
                path = Path(destination) / 'crm-api.openapi.yaml'
                path.write_bytes(path.read_bytes() + b' ')
            return result
        with patch.object(compatibility.shutil, 'copytree', side_effect=swapped):
            result = compatibility.run(BASE, self.reviewed_repo, {}, True)
        self.assertEqual(result['reason'], 'SECURITY_REVIEW_REQUIRED')

    def test_drift_during_oasdiff_is_rejected_before_verdict(self):
        original = subprocess.run
        def drift(command, *args, **kwargs):
            if command[:2] == ['docker', 'run'] and '/oasdiff' in command:
                mount = next(value for value in command if value.endswith(':/work:ro'))
                snapshot = Path(mount[:-len(':/work:ro')]) / 'current/docs/contracts/crm-api.openapi.yaml'
                snapshot.write_bytes(snapshot.read_bytes() + b' ')
                return subprocess.CompletedProcess(command, 1, b'[]', b'')
            return original(command, *args, **kwargs)
        with patch.object(compatibility.subprocess, 'run', side_effect=drift):
            with self.assertRaises(compatibility.GateError) as error:
                compatibility.run(BASE, self.reviewed_repo, {}, True)
        self.assertEqual(str(error.exception), 'SECURITY_REVIEW_REQUIRED')

    def test_exact_review_remains_unavailable_without_protected_snapshot(self):
        self.assertFalse(self.reviewed())
        self.assertFalse(self.reviewed(enabled=False))
        self.assertFalse(self.reviewed(base='0' * 40))
        self.assertFalse(self.reviewed(now=1802304000))
        changed = copy.deepcopy(self.old)
        changed['info']['title'] += ' changed'
        self.assertFalse(self.reviewed(old=changed))

    def test_every_evidence_byte_and_new_contract_file_invalidates(self):
        paths = [p for p in (self.repo / 'docs/contracts').rglob('*') if p.is_file()]
        paths += [self.repo / p for p in ('docs/architecture/13-ADR-023-INSTALLATION-CONTRACT.md',
                  'docs/architecture/09-ADR-019-ACCESS-TOKEN-PROFILE.md',
                  'tests/Contract/test_wave3_security_contract.py',
                  'tests/Contract/tools/installation_gate_profile_consumer.py')]
        for path in paths:
            with self.subTest(path=path):
                data = path.read_bytes()
                path.write_bytes(data + b' ')
                self.assertFalse(self.reviewed())
                path.write_bytes(data)
        extra = self.repo / 'docs/contracts/extra.schema.json'
        extra.write_text('{}')
        self.assertFalse(self.reviewed())

    def test_both_operations_and_extra_change_are_rejected(self):
        for path in ('/api/v1/integrations/authorization-checks',
                     '/api/v1/integrations/installations/{id}/egress-consents'):
            with self.subTest(path=path):
                changed = copy.deepcopy(self.new)
                changed['paths'][path]['post']['security'] = [{}]
                self.assertFalse(self.reviewed(new=changed))
        changed = copy.deepcopy(self.new)
        changed['paths']['/unexpected'] = {'get': {'responses': {}}}
        self.assertFalse(self.reviewed(new=changed))
