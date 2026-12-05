"""A reviewed pre-release delta must be exact and never hide new failures."""
import copy
import contextlib
import io
import json
import shutil
import subprocess
import tempfile
import unittest
import sys
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

from scripts.contracts import compatibility as gate
from scripts.contracts import sdk_surface

ROOT = Path(__file__).resolve().parents[2]
BASE = 'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6'

def reviewed_base_available():
    try:
        return subprocess.run(['git', 'cat-file', '-e', BASE + '^{commit}'], cwd=ROOT,
                              stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=10).returncode == 0
    except (OSError, subprocess.SubprocessError):
        return False

class DirectContractReviewTests(unittest.TestCase):
    def test_review_tracks_the_reviewed_plan5_snapshot(self):
        updated = 'ed3b98653d2348fbf8e4fd43496e768747e96712acda850c715de899b589e3ac'
        old = '9dcdb3557410b7a40038d0866ee1881cf7ec1bc4f63c837312efbf48dc4189fa'
        with patch.object(gate, 'direct_contract_digest', return_value=gate.DIRECT_REVIEW_CONTRACTS), \
             patch.object(gate, 'direct_evidence_digest', return_value=gate.DIRECT_REVIEW_EVIDENCE), \
             patch.object(gate, 'direct_source_digest', return_value=updated):
            self.assertTrue(gate.reviewed_direct_change(BASE, ROOT, True, BASE))
        with patch.object(gate, 'direct_contract_digest', return_value=gate.DIRECT_REVIEW_CONTRACTS), \
             patch.object(gate, 'direct_evidence_digest', return_value=gate.DIRECT_REVIEW_EVIDENCE), \
             patch.object(gate, 'direct_source_digest', return_value=old):
            self.assertFalse(gate.reviewed_direct_change(BASE, ROOT, True, BASE))

    def test_plan5_snapshot_pins_all_reviewed_inputs(self):
        self.assertEqual(gate.DIRECT_REVIEW_CONTRACTS, '8829dfe8d6aec44c04872ebbae7219720349c9f8a343fbf8c144b2ba20e8bed8')
        self.assertEqual(gate.DIRECT_REVIEW_EVIDENCE, '76eac91f863bcfd78087b8eec10510ad8e9004aeb2cd3029d45407bda1d98638')
        self.assertEqual(gate.DIRECT_REVIEW_SOURCE, 'ed3b98653d2348fbf8e4fd43496e768747e96712acda850c715de899b589e3ac')

    def test_review_is_explicit_and_bound_to_exact_base_and_contracts(self):
        with patch.object(gate, 'direct_source_digest', return_value=gate.DIRECT_REVIEW_SOURCE), \
             patch.object(gate, 'direct_evidence_digest', return_value=gate.DIRECT_REVIEW_EVIDENCE):
            self.assertTrue(gate.reviewed_direct_change(BASE, ROOT, True, BASE))
        self.assertFalse(gate.reviewed_direct_change(BASE, ROOT, False, BASE))
        self.assertFalse(gate.reviewed_direct_change(BASE, ROOT, True, '0' * 40))
        self.assertFalse(gate.reviewed_direct_change('0' * 40, ROOT, True, BASE))
        with patch.object(gate, 'direct_contract_digest', return_value='0' * 64):
            self.assertFalse(gate.reviewed_direct_change(BASE, ROOT, True, BASE))
        with patch.object(gate, 'direct_evidence_digest', return_value='0' * 64):
            self.assertFalse(gate.reviewed_direct_change(BASE, ROOT, True, BASE))
        with patch.object(gate, 'direct_source_digest', return_value='0' * 64), \
             patch.object(gate, 'direct_evidence_digest', return_value=gate.DIRECT_REVIEW_EVIDENCE):
            self.assertFalse(gate.reviewed_direct_change(BASE, ROOT, True, BASE))
        self.assertFalse(gate.reviewed_direct_change(BASE, ROOT, True, BASE, now=1802304000))

    def test_extra_or_modified_contract_changes_digest(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            shutil.copytree(ROOT / 'docs/contracts', root / 'docs/contracts')
            self.assertEqual(gate.direct_contract_digest(root), gate.DIRECT_REVIEW_CONTRACTS)
            extra = root / 'docs/contracts/unreviewed.schema.json'
            extra.write_text('{}')
            self.assertNotEqual(gate.direct_contract_digest(root), gate.DIRECT_REVIEW_CONTRACTS)
            extra.unlink()
            with (root / 'docs/contracts/direct-event.schema.json').open('a') as f:
                f.write(' ')
            self.assertNotEqual(gate.direct_contract_digest(root), gate.DIRECT_REVIEW_CONTRACTS)

    def test_contract_root_symlink_is_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / 'docs').mkdir()
            (root / 'docs/contracts').symlink_to(ROOT / 'docs/contracts', target_is_directory=True)
            with self.assertRaises(ValueError):
                gate.direct_contract_digest(root)

    def test_ignored_source_is_not_silently_reviewed(self):
        with patch.object(gate, 'git', return_value=b'src/hidden-injected.cs\0'):
            with self.assertRaises(ValueError):
                gate.direct_source_digest(ROOT)

    def test_clean_snapshot_rejects_mismatch_bad_package_and_failed_install(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            package = root / '.local/plan3-tools/corvus.json.cli.5.8.8.nupkg'
            package.parent.mkdir(parents=True)
            package.write_bytes(b'wrong package')
            dest = root / 'clone'
            with patch.object(gate, 'git', return_value=b'abc123'), \
                 patch.object(gate.subprocess, 'run'), \
                 patch.object(gate, 'reviewed_direct_change', return_value=False):
                with self.assertRaisesRegex(gate.GateError, 'CONTRACT_POLICY_REVIEW_REQUIRED'):
                    gate.prepare_direct_review_source(root, dest, BASE, BASE)

            with patch.object(gate, 'git', return_value=b'abc123'), \
                 patch.object(gate.subprocess, 'run'), \
                 patch.object(gate, 'reviewed_direct_change', return_value=True):
                with self.assertRaisesRegex(gate.GateError, 'SDK_TOOLCHAIN_REVIEW_REQUIRED'):
                    gate.prepare_direct_review_source(root, dest, BASE, BASE)
            def run(command, **kwargs):
                if command[0] == 'npm':
                    raise subprocess.CalledProcessError(1, command)
                return SimpleNamespace(returncode=0)
            with patch.object(gate, 'git', return_value=b'abc123'), \
                 patch.object(gate.subprocess, 'run', side_effect=run), \
                 patch.object(gate, 'reviewed_direct_change', return_value=True), \
                 patch.object(gate, 'sha', return_value='b023226e7cffe4b58578ed51c460424cfadfbfe4b223abae020b6e5960a68051'):
                with self.assertRaisesRegex(gate.GateError, 'SDK_TOOLCHAIN_REVIEW_REQUIRED'):
                    gate.prepare_direct_review_source(root, dest, BASE, BASE)

    def test_ci_emits_safe_direct_review_diagnostic(self):
        from scripts.ci.jobs import execute
        process = unittest.mock.Mock(returncode=0)
        process.communicate.return_value = (json.dumps({'reason': 'CONTRACT_BREAKING_REVIEWED',
            'directReview': {'basis': 'maintainer-reviewed-unreleased-direct-integration',
                             'independentVerification': False}, 'private': 'do-not-emit'}).encode(), b'')
        output = io.StringIO()
        with contextlib.redirect_stdout(output), patch('scripts.ci.jobs.subprocess.Popen', return_value=process):
            execute([sys.executable, 'scripts/contracts/compatibility.py'])
        self.assertEqual(json.loads(output.getvalue()), {'reasonToken': 'CONTRACT_BREAKING_REVIEWED',
                         'basis': 'maintainer-reviewed-unreleased-direct-integration', 'independentVerification': False})
        self.assertNotIn('private', output.getvalue())

    def test_reviewed_findings_are_exact_and_other_findings_fail_closed(self):
        report = json.loads((ROOT / 'tests/Contract/fixtures/direct-reviewed-findings.json').read_text())
        self.assertTrue(gate.direct_findings_approved('docs/contracts/crm-api.openapi.yaml', report))
        self.assertFalse(gate.direct_findings_approved('docs/contracts/platform-operations.openapi.yaml', report))
        self.assertFalse(gate.direct_findings_approved('docs/contracts/crm-api.openapi.yaml', report[:-1]))
        changed = copy.deepcopy(report)
        changed[0]['id'] = 'unexpected-breaking-change'
        self.assertFalse(gate.direct_findings_approved('docs/contracts/crm-api.openapi.yaml', changed))
        self.assertFalse(gate.direct_findings_approved('docs/contracts/crm-api.openapi.yaml', report + report[:1]))

    def test_sdk_result_and_packaged_consumers_are_required(self):
        checks = {'typescriptSurface': False, 'typescriptHistoricalConsumer': True,
                  'dotnetSurface': False, 'dotnetHistoricalConsumer': True}
        self.assertTrue(gate.direct_sdk_checks_approved({'sdkChecks': checks}))
        for key in checks:
            changed = dict(checks); changed[key] = not changed[key]
            self.assertFalse(gate.direct_sdk_checks_approved({'sdkChecks': changed}))
        self.assertFalse(gate.direct_sdk_checks_approved({}))
        self.assertFalse(gate.direct_consumers_passed(0, b'SDK_PACKAGE_BOUNDARY_OK\n'))
        self.assertFalse(gate.direct_consumers_passed(1, b'SDK_PACKAGE_BOUNDARY_OK\nPACKAGED_CONSUMERS_OK\n'))
        markers = (b'TYPESCRIPT_WIRE_OK\nOLD_201_ONLY_CONSUMER_OK\nNEW_UPSERT_CONSUMER_OK\n'
                   b'SDK_PACKAGE_BOUNDARY_OK\nPACKAGED_CONSUMERS_OK\nDOTNET_WIRE_OK\nDOTNET_WIRE_OK\n')
        self.assertTrue(gate.direct_consumers_passed(0, markers))

    def evaluate(self, *, findings_bad=False, sdk_bad=False, consumers_bad=False, enabled=True):
        paths = subprocess.check_output(['git', 'ls-tree', '-r', '--name-only', BASE, '--', 'docs/contracts'], cwd=ROOT, text=True).splitlines()
        findings = json.loads((ROOT / 'tests/Contract/fixtures/direct-reviewed-findings.json').read_text())
        if findings_bad:
            findings[0]['id'] = 'unreviewed-breaking-change'
        calls = []
        original_run = subprocess.run
        def run(command, **kwargs):
            calls.append(command)
            if command[0] == 'docker':
                data = findings if any('base/docs/contracts/crm-api.openapi.yaml' in x for x in command) else []
                return SimpleNamespace(returncode=int(bool(data)), stdout=json.dumps(data).encode())
            if command[:2] == ['bash', 'tests/ClientConsumers/run.sh']:
                markers = b'TYPESCRIPT_WIRE_OK\nOLD_201_ONLY_CONSUMER_OK\nNEW_UPSERT_CONSUMER_OK\nSDK_PACKAGE_BOUNDARY_OK\nPACKAGED_CONSUMERS_OK\nDOTNET_WIRE_OK\nDOTNET_WIRE_OK\n'
                return SimpleNamespace(returncode=int(consumers_bad), stdout=markers)
            return original_run(command, **kwargs)
        def compare(old, new, source, work, base_toolchain, report):
            report['sdkChecks'] = {'typescriptSurface': False, 'typescriptHistoricalConsumer': not sdk_bad,
                                   'dotnetSurface': False, 'dotnetHistoricalConsumer': True}
            return False
        with patch.object(gate, 'reviewed_direct_change', return_value=enabled), \
             patch.object(gate, 'prepare_direct_review_source', return_value=ROOT), \
             patch.object(gate.subprocess, 'run', side_effect=run), \
             patch.object(sdk_surface, 'prepare', return_value=ROOT), \
             patch.object(sdk_surface, 'compare', side_effect=compare):
            result = gate.evaluate_contract_snapshots(BASE, paths, ROOT, {},
                    {'dockerImage': 'fixture', 'breakOn': 'WARN'}, Path('/fixture/oasdiff'),
                    mvp_review=enabled, target=BASE)
        return result, calls

    @unittest.skipUnless(reviewed_base_available(), 'the reviewed direct contract base Git object is unavailable')
    def test_evaluator_runs_all_phases_and_labels_breaking(self):
        result, calls = self.evaluate()
        self.assertEqual(result['reason'], 'CONTRACT_BREAKING_REVIEWED')
        self.assertEqual(sum(c[0] == 'docker' for c in calls), 2)
        self.assertEqual(sum(c[:2] == ['bash', 'tests/ClientConsumers/run.sh'] for c in calls), 1)
        self.assertFalse(result['directReview']['independentVerification'])

    @unittest.skipUnless(reviewed_base_available(), 'the reviewed direct contract base Git object is unavailable')
    def test_evaluator_refuses_unreviewed_changes_and_failed_consumers(self):
        self.assertEqual(self.evaluate(enabled=False)[0]['reason'], 'SCHEMA_COMPATIBILITY_REVIEW_REQUIRED')
        self.assertEqual(self.evaluate(findings_bad=True)[0]['reason'], 'CONTRACT_BREAKING')
        self.assertEqual(self.evaluate(sdk_bad=True)[0]['reason'], 'SDK_SURFACE_INCOMPATIBLE')
        with self.assertRaisesRegex(gate.GateError, 'SDK_TOOLCHAIN_REVIEW_REQUIRED'):
            self.evaluate(consumers_bad=True)

if __name__ == '__main__':
    unittest.main()
