"""Candidate-owned exact policy review never waives unrelated changes."""
import copy
import hashlib
import json
import tempfile
import subprocess
import shutil
import yaml
from unittest.mock import patch
import prerequisites
from scripts.contracts import compatibility
import unittest
from pathlib import Path
from scripts.ci import contract_review


class Wave3PolicyReviewTests(unittest.TestCase):
    def test_current_reviewed_adr_snapshot_rejects_tampering(self):
        repo = Path(__file__).resolve().parents[2]
        with tempfile.TemporaryDirectory() as directory:
            snapshot = Path(directory)
            shutil.copytree(repo / 'docs/contracts', snapshot / 'docs/contracts')
            for name in compatibility.WAVE3_EVIDENCE:
                target = snapshot / name
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(repo / name, target)
            self.assertTrue(compatibility.wave3_snapshot_matches(snapshot))
            adr = snapshot / 'docs/architecture/13-ADR-023-INSTALLATION-CONTRACT.md'
            adr.write_bytes(adr.read_bytes() + b' tampered')
            self.assertFalse(compatibility.wave3_snapshot_matches(snapshot))

    @unittest.skipUnless(prerequisites.OASDIFF[0], prerequisites.OASDIFF[1])
    def test_complete_gate_rejects_missing_consumer_or_changed_sdk(self):
        from scripts.contracts import sdk_surface
        repo = Path(__file__).resolve().parents[2]
        record = json.loads((repo/'tools/contracts/wave3-sdk-policy-review.json').read_text())
        expected = record['evidence']
        sdk_report = {'sdkSnapshotHashes':{'base':expected['base'], 'candidate':expected['candidate']},
                      'sdkEvaluatorToolchainHash':expected['evaluator'],
                      'sdkSurfaceDiffHashes':compatibility.WAVE3_SDK_DIFF_HASHES.copy(),
                      'sdkChecks':{'typescriptSurface':False,'typescriptHistoricalConsumer':True,
                                   'dotnetSurface':False,'dotnetHistoricalConsumer':True}}
        output = b'TYPESCRIPT_WIRE_OK\nDOTNET_WIRE_OK\nDOTNET_WIRE_OK\nOLD_201_ONLY_CONSUMER_OK\nNEW_UPSERT_CONSUMER_OK\nHISTORICAL_WEBHOOK_SOURCE_OK\nSDK_PACKAGE_BOUNDARY_OK\nPACKAGED_CONSUMERS_OK\n'
        real_run = subprocess.run
        def run_gate(consumer_output=output, corrupt=False, skip=False, contradictory=False):
            def compare(old, new, source, workspace, baseline, report):
                report.update(copy.deepcopy(sdk_report))
                if corrupt: report['sdkSurfaceDiffHashes']['dotnet/Crm.Client'] = '0'*64
                return True if contradictory else False
            def run(command, *args, **kwargs):
                if len(command)>1 and command[1:4] == ['-m','unittest','discover']:
                    n = 10 if 'test_wave3_security_contract.py' in command else 29
                    text = f'Ran {n} tests in 1.0s\n\n' + ('OK (skipped=1)\n' if skip else 'OK\n')
                    return subprocess.CompletedProcess(command,0,b'',text.encode())
                if command[:2] == ['bash','tests/ClientConsumers/run.sh']:
                    return subprocess.CompletedProcess(command,0,consumer_output,b'')
                return real_run(command,*args,**kwargs)
            with patch.object(sdk_surface,'prepare',return_value=object()), \
                 patch.object(sdk_surface,'compare',side_effect=compare), \
                 patch.object(compatibility.subprocess,'run',side_effect=run):
                return compatibility.run(contract_review.WAVE3_BASE,repo,{},True)['reason']
        self.assertEqual(run_gate(), 'CONTRACT_BREAKING_REVIEWED')
        self.assertEqual(run_gate(corrupt=True), 'SDK_SURFACE_INCOMPATIBLE')
        self.assertEqual(run_gate(contradictory=True), 'CONTRACT_BREAKING')
        with self.assertRaises(compatibility.GateError): run_gate(consumer_output=output.replace(b'HISTORICAL_WEBHOOK_SOURCE_OK\n',b''))
        with self.assertRaises(compatibility.GateError): run_gate(skip=True)

    def test_consumer_evidence_binds_all_files_and_rejects_symlink(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for name in ('tests/Contract/test_wave3_installation.py', 'tests/Contract/test_wave3_security_contract.py',
                         'tests/Contract/tools/consumer.py','tests/Contract/fixtures/vector.json','tests/ClientConsumers/run.sh'):
                p=root/name; p.parent.mkdir(parents=True, exist_ok=True); p.write_text(name)
            digest=compatibility.wave3_consumer_digest(root)
            build=root/'tests/Contract/fixtures/sdk/obj/project.assets.json'
            build.parent.mkdir(parents=True); build.write_text('local build output')
            self.assertEqual(digest, compatibility.wave3_consumer_digest(root))
            build.write_text('different local build output')
            self.assertEqual(digest, compatibility.wave3_consumer_digest(root))
            build.unlink(); build.symlink_to(root/'tests/ClientConsumers/run.sh')
            with self.assertRaises(ValueError): compatibility.wave3_consumer_digest(root)
            build.unlink()
            path=root/'tests/Contract/tools/consumer.py'; path.write_text('changed')
            self.assertNotEqual(digest, compatibility.wave3_consumer_digest(root))
            path.unlink(); path.symlink_to(root/'tests/ClientConsumers/run.sh')
            with self.assertRaises(ValueError): compatibility.wave3_consumer_digest(root)

    def test_sdk_evidence_must_be_exact_with_all_consumers(self):
        hashes = {'dotnet/Crm.Client':'a'*64, 'dotnet/Platform.Operations.Client':'b'*64,
                  'typescript/crm/index.ts':'c'*64, 'typescript/crm/schema.d.ts':'d'*64,
                  'typescript/operations/index.ts':'e'*64, 'typescript/operations/schema.d.ts':'f'*64}
        checks = {'typescriptSurface':False,'typescriptHistoricalConsumer':True,'dotnetSurface':False,'dotnetHistoricalConsumer':True}
        report = {'sdkSurfaceDiffHashes':hashes,'sdkChecks':checks}
        check = compatibility.wave3_sdk_review_matches
        self.assertTrue(check(report, hashes))
        for key in hashes:
            self.assertFalse(check(report | {'sdkSurfaceDiffHashes': hashes | {key:'0'*64}}, hashes))
        self.assertFalse(check(report | {'sdkSurfaceDiffHashes': hashes | {'extra':'0'*64}}, hashes))
        for key in checks:
            self.assertFalse(check(report | {'sdkChecks':checks | {key:None}}, hashes))
        self.assertFalse(check(report | {'sdkChecks':checks | {'typescriptHistoricalConsumer':False}}, hashes))

    def test_all_required_test_and_consumer_markers_are_required(self):
        check = compatibility.wave3_consumers_passed
        output = b'TYPESCRIPT_WIRE_OK\nDOTNET_WIRE_OK\nDOTNET_WIRE_OK\nOLD_201_ONLY_CONSUMER_OK\nNEW_UPSERT_CONSUMER_OK\nHISTORICAL_WEBHOOK_SOURCE_OK\nSDK_PACKAGE_BOUNDARY_OK\nPACKAGED_CONSUMERS_OK\n'
        self.assertTrue(check(0,output))
        self.assertFalse(check(1,output))
        self.assertFalse(check(0,output.replace(b'HISTORICAL_WEBHOOK_SOURCE_OK\n',b'')))
        self.assertFalse(check(0,output+b'PACKAGED_CONSUMERS_OK\n'))
        self.assertTrue(compatibility.wave3_unittest_passed(0, b'Ran 28 tests in 1.0s\n\nOK\n', 28))
        self.assertFalse(compatibility.wave3_unittest_passed(0, b'Ran 28 tests in 1.0s\n\nOK (skipped=1)\n', 28))

    @unittest.skipUnless(prerequisites.reviewed_git_history_available(contract_review.WAVE3_BASE),'the reviewed git history is unavailable')
    def test_current_reviewed_security_snapshot_only(self):
        repo = Path(__file__).resolve().parents[2]
        base = contract_review.WAVE3_BASE
        with tempfile.TemporaryDirectory() as directory:
            oldroot = Path(directory)
            paths = subprocess.check_output(['git','ls-tree','-r','--name-only',base,'--','docs/contracts'], cwd=repo, text=True).splitlines()
            for name in paths:
                target = oldroot / name; target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(subprocess.check_output(['git','show',f'{base}:{name}'], cwd=repo))
            old = yaml.safe_load((oldroot/'docs/contracts/crm-api.openapi.yaml').read_bytes())
            new = yaml.safe_load((repo/'docs/contracts/crm-api.openapi.yaml').read_bytes())
            self.assertTrue(compatibility.reviewed_wave3_security_change(base,'docs/contracts/crm-api.openapi.yaml',old,new,repo,True,now=1795737600,snapshot_base=oldroot))
            self.assertFalse(compatibility.reviewed_wave3_security_change(base,'docs/contracts/crm-api.openapi.yaml',old,new,repo,False,now=1795737600,snapshot_base=oldroot))

    def test_review_binds_exact_preflight_source(self):
        with tempfile.TemporaryDirectory() as directory:
            repo = Path(directory)
            record_path = repo / 'tools/contracts/wave3-sdk-policy-review.json'
            record_path.parent.mkdir(parents=True)
            source = repo / 'scripts/ci/contract_review.py'
            source.parent.mkdir(parents=True)
            source.write_text('reviewed preflight')
            record = {'version':1, 'status':'assistant-reviewed', 'independentVerification':False,
                      'scope':'sdk-input-bytes', 'expiresAt':1802304000,
                      'baseSha':contract_review.WAVE3_BASE, 'policyDelta':{},
                      'preflightSha256':hashlib.sha256(source.read_bytes()).hexdigest()}
            record_path.write_text(json.dumps(record))
            digest = hashlib.sha256(record_path.read_bytes()).hexdigest()
            anchor = repo / contract_review.WAVE3_ANCHOR
            anchor.write_text(json.dumps({'version':1,'recordSha256':digest}, sort_keys=True, indent=2)+'\n')
            old = {}; new = {str(record_path.relative_to(repo)):digest, contract_review.WAVE3_ANCHOR:hashlib.sha256(anchor.read_bytes()).hexdigest()}
            self.assertTrue(contract_review.approved_wave3(old,new,contract_review.WAVE3_BASE,repo,True,now=1000,trusted_record_sha=digest))
            self.assertTrue(compatibility.wave3_policy_inputs_match(repo, contract_review.WAVE3_BASE, old, new, now=1000))
            source.write_text('altered preflight')
            self.assertFalse(compatibility.wave3_policy_inputs_match(repo, contract_review.WAVE3_BASE, old, new, now=1000))
            # Simulate a modified preflight returning True in a fresh process:
            # the independent caller still rejects its source bytes first.
            with patch.object(compatibility, 'git', return_value=b''), \
                 patch.object(compatibility, 'current_policy_files', return_value={contract_review.WAVE3_RECORD, contract_review.WAVE3_ANCHOR}), \
                 patch.object(contract_review, 'approved_wave3', return_value=True), \
                 patch.object(contract_review, 'approved', return_value=False):
                with self.assertRaises(compatibility.GateError):
                    compatibility.check_baseline_configuration(repo, contract_review.WAVE3_BASE, True)
            self.assertFalse(contract_review.approved_wave3(old,new,contract_review.WAVE3_BASE,repo,True,now=1000,trusted_record_sha=digest))

    def test_exact_delta_and_trusted_record_required(self):
        with tempfile.TemporaryDirectory() as directory:
            repo = Path(directory)
            path = repo / 'tools/contracts/wave3-sdk-policy-review.json'
            path.parent.mkdir(parents=True)
            source = repo / 'scripts/ci/contract_review.py'
            source.parent.mkdir(parents=True)
            source.write_text('reviewed preflight')
            old = {'a':'old', 'same':'same'}
            new = {'a':'new', 'same':'same', str(path.relative_to(repo)):'placeholder'}
            record = {'version':1, 'status':'assistant-reviewed', 'independentVerification':False, 'scope':'sdk-input-bytes', 'expiresAt':1802304000, 'baseSha':'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6', 'preflightSha256':hashlib.sha256(source.read_bytes()).hexdigest(), 'policyDelta':{'a':['old','new']}}
            path.write_text(json.dumps(record))
            digest = hashlib.sha256(path.read_bytes()).hexdigest()
            new[str(path.relative_to(repo))] = digest
            anchor = repo / contract_review.WAVE3_ANCHOR
            anchor.write_text(json.dumps({'version':1,'recordSha256':digest}, sort_keys=True, indent=2)+'\n')
            new[contract_review.WAVE3_ANCHOR] = hashlib.sha256(anchor.read_bytes()).hexdigest()
            check = contract_review.approved_wave3
            self.assertTrue(check(old,new,'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6',repo,True,now=1000,trusted_record_sha=digest))
            self.assertFalse(check(old,new,'0'*40,repo,True,now=1000,trusted_record_sha=digest))
            self.assertFalse(check(old,new,'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6',repo,False,now=1000,trusted_record_sha=digest))
            self.assertFalse(check(old,new,'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6',repo,True,now=1802304000,trusted_record_sha=digest))
            self.assertFalse(check(old,new | {'extra':'drift'},'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6',repo,True,now=1000,trusted_record_sha=digest))
            self.assertFalse(check(old | {'a':'tampered'},new,'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6',repo,True,now=1000,trusted_record_sha=digest))
            self.assertFalse(check(old,new,'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6',repo,True,now=1000,trusted_record_sha='0'*64))
            anchor.write_text(json.dumps({'version':1,'recordSha256':'0'*64}, sort_keys=True, indent=2)+'\n')
            new[contract_review.WAVE3_ANCHOR] = hashlib.sha256(anchor.read_bytes()).hexdigest()
            self.assertFalse(check(old,new,'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6',repo,True,now=1000,trusted_record_sha=digest))
            path.write_text(path.read_text() + ' ')
            self.assertFalse(check(old,new,'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6',repo,True,now=1000,trusted_record_sha=digest))
