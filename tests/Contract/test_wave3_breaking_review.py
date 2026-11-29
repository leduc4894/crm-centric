"""Exact reviewed oasdiff evidence; no runtime or migration assertion."""
import copy
import json
import unittest
import subprocess
import tempfile
import shutil
import tarfile
from unittest.mock import patch
from pathlib import Path
from scripts.contracts import compatibility
from scripts.ci.contract_review import WAVE3_BASE
import prerequisites

ROOT = Path(__file__).resolve().parents[2]


class BreakingReviewTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.history_available=prerequisites.reviewed_git_history_available(WAVE3_BASE)
        if not cls.history_available: return
        cls.snapshot = tempfile.TemporaryDirectory()
        cls.repo = Path(cls.snapshot.name) / 'reviewed'
        subprocess.run(['git', 'clone', '--shared', '--no-checkout', str(ROOT), str(cls.repo)], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        subprocess.run(['git', '-C', str(cls.repo), 'checkout', '--detach', 'HEAD'], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        shutil.rmtree(cls.repo / 'docs/contracts')
        fixture = ROOT / 'tests/Contract/fixtures/wave3_review/reviewed-contract.tar.gz'
        with tarfile.open(fixture) as archive:
            archive.extractall(cls.repo, filter='data')

    @classmethod
    def tearDownClass(cls):
        if cls.history_available: cls.snapshot.cleanup()

    def setUp(self):
        if not self.history_available and self._testMethodName != 'test_exact_records_only':
            self.skipTest('the reviewed git history is unavailable')
        # Historical contract fixture isolates semantic checks; policy preflight
        # for the evolving branch has separate exact-delta tests.
        self.policy = patch.object(compatibility, 'check_baseline_configuration', return_value=None)
        self.policy.start()
        self.addCleanup(self.policy.stop)

    def test_exact_breaking_reaches_sdk_and_incompatible_remains_denied(self):
        from scripts.contracts import sdk_surface
        findings = json.loads((ROOT / 'tests/Contract/fixtures/wave3_review/oasdiff-crm.json').read_text())
        calls = []
        real_run = subprocess.run
        def fake_run(command, *args, **kwargs):
            if command[:2] == ['docker', 'run'] and '/oasdiff' in command:
                path = next(p for p in command if p.startswith('/work/current/docs/contracts/'))
                calls.append(path)
                records = findings if path.endswith('/crm-api.openapi.yaml') else []
                return subprocess.CompletedProcess(command, int(bool(records)), json.dumps(records).encode(), b'')
            return real_run(command, *args, **kwargs)
        with patch.object(compatibility.subprocess, 'run', side_effect=fake_run), \
             patch.object(sdk_surface, 'prepare', return_value=object()), \
             patch.object(sdk_surface, 'compare', return_value=False) as compare:
            result = compatibility.run('dd5dca5720ee6ddea0dc005ccad2be6b93b151a6', self.repo, {}, True)
        self.assertEqual(result['reason'], 'SDK_SURFACE_INCOMPATIBLE')
        self.assertEqual(len(calls), 2)
        compare.assert_called_once()

    def test_extra_breaking_rejects_before_sdk(self):
        from scripts.contracts import sdk_surface
        findings = json.loads((ROOT / 'tests/Contract/fixtures/wave3_review/oasdiff-crm.json').read_text())
        real_run = subprocess.run
        def fake_run(command, *args, **kwargs):
            if command[:2] == ['docker', 'run'] and '/oasdiff' in command:
                crm = any(p.endswith('/current/docs/contracts/crm-api.openapi.yaml') for p in command)
                records = findings + findings[:1] if crm else []
                return subprocess.CompletedProcess(command, int(bool(records)), json.dumps(records).encode(), b'')
            return real_run(command, *args, **kwargs)
        with patch.object(compatibility.subprocess, 'run', side_effect=fake_run), \
             patch.object(sdk_surface, 'compare') as compare:
            result = compatibility.run('dd5dca5720ee6ddea0dc005ccad2be6b93b151a6', self.repo, {}, True)
        self.assertEqual(result['reason'], 'CONTRACT_BREAKING')
        compare.assert_not_called()

    def test_exact_breaking_never_passes_without_complete_review(self):
        from scripts.contracts import sdk_surface
        findings = json.loads((ROOT / 'tests/Contract/fixtures/wave3_review/oasdiff-crm.json').read_text())
        real_run = subprocess.run
        def fake_run(command, *args, **kwargs):
            if command[:2] == ['docker', 'run'] and '/oasdiff' in command:
                crm = any(p.endswith('/current/docs/contracts/crm-api.openapi.yaml') for p in command)
                records = findings if crm else []
                return subprocess.CompletedProcess(command, int(bool(records)), json.dumps(records).encode(), b'')
            return real_run(command, *args, **kwargs)
        with patch.object(compatibility.subprocess, 'run', side_effect=fake_run), \
             patch.object(sdk_surface, 'prepare', return_value=object()), \
             patch.object(sdk_surface, 'compare', return_value=True):
            result = compatibility.run('dd5dca5720ee6ddea0dc005ccad2be6b93b151a6', self.repo, {}, True)
        self.assertEqual(result['reason'], 'CONTRACT_BREAKING')

    def test_exact_records_only(self):
        findings = json.loads((ROOT / 'tests/Contract/fixtures/wave3_review/oasdiff-crm.json').read_text())
        self.assertEqual(len(findings), 19)
        check = compatibility.wave3_reviewed_oasdiff
        self.assertTrue(check({'docs/contracts/crm-api.openapi.yaml': findings,
                               'docs/contracts/platform-operations.openapi.yaml': []}))
        for index in range(len(findings)):
            for field in ('id', 'level', 'path'):
                with self.subTest(index=index, field=field):
                    changed = copy.deepcopy(findings)
                    changed[index][field] = 'tampered'
                    self.assertFalse(check({'docs/contracts/crm-api.openapi.yaml': changed,
                                            'docs/contracts/platform-operations.openapi.yaml': []}))
        self.assertFalse(check({'docs/contracts/crm-api.openapi.yaml': findings[:-1],
                                'docs/contracts/platform-operations.openapi.yaml': []}))
        self.assertFalse(check({'docs/contracts/crm-api.openapi.yaml': findings + findings[:1],
                                'docs/contracts/platform-operations.openapi.yaml': []}))
        self.assertFalse(check({'docs/contracts/crm-api.openapi.yaml': findings,
                                'docs/contracts/platform-operations.openapi.yaml': findings[:1]}))
