"""Regressions for exact harness inputs and cancellation-safe publication."""
import json
from pathlib import Path
import tempfile
import unittest
from xml.sax.saxutils import quoteattr
from unittest.mock import patch

from scripts.ci.summary import RunIdentity, ReportError

class JobReportTests(unittest.TestCase):
    def test_unittest_report_does_not_leave_bytecode_in_discovered_tests(self):
        import os, subprocess, sys
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            tests = root / 'suite'
            tests.mkdir()
            (tests / 'helper.py').write_text('VALUE = 1\n')
            (tests / 'child_helper.py').write_text('VALUE = 2\n')
            (tests / 'test_probe.py').write_text('import unittest, helper, subprocess, sys\nfrom pathlib import Path\nclass Probe(unittest.TestCase):\n def test_value(self):\n  self.assertEqual(helper.VALUE, 1)\n  subprocess.run([sys.executable, "-c", "import child_helper"], cwd=Path(__file__).parent, check=True)\n')
            output = root / 'report.json'
            env = dict(os.environ)
            env.pop('PYTHONDONTWRITEBYTECODE', None)
            env.pop('PYTHONPYCACHEPREFIX', None)
            result = subprocess.run([sys.executable, '-m', 'scripts.ci.unittest_report', str(tests), str(output)], capture_output=True, env=env)
            self.assertEqual(0, result.returncode)
            self.assertEqual(['passed'], [case['outcome'] for case in json.loads(output.read_text())])
            self.assertFalse(list(tests.rglob('*.pyc')))

    def test_backend_discovery_requires_every_wave2_integration_class(self):
        from scripts.ci.summary import validate_coverage
        policy=json.loads(Path('tools/ci/coverage.json').read_text())
        required=policy['suites']['non-compose']['required']
        classes=('BenchmarkSeedTests','ContactCursorTests','ContactEmailSchemaTests',
                 'ContactEndpointsTests','ContactListTests','ContactSchemaTests',
                 'ContactTagFoundationTests','CrmCollectionCursorTests',
                 'CustomFieldEndpointsTests','CustomFieldSchemaTests','TagEndpointsTests',
                 'TagFieldConcurrencyTests','TimelineConcurrencyTests','TimelineEndpointsTests',
                 'TimelineSchemaTests')
        cases=[{'id':name,'outcome':'passed'} for name in required]
        for name in classes:
            prefix='Integration.'+name+'.'
            with self.subTest(integration_class=name):
                self.assertTrue(any(row['id'].startswith(prefix) for row in cases))
                with self.assertRaises(ReportError):
                    validate_coverage('non-compose',[row for row in cases if not row['id'].startswith(prefix)],policy)

    def test_ci_suite_prepares_offline_semantic_dependencies(self):
        from scripts.ci.jobs import ci_tests_prerequisites
        image=json.loads(Path('tools/contracts/toolchain.json').read_text())['dotnetImage']
        self.assertEqual([
            ['npm','ci','--ignore-scripts','--no-audit','--no-fund'],
            ['docker','pull',image],
        ],ci_tests_prerequisites())

    def test_backend_discovers_local_and_independent_example_suites(self):
        from scripts.ci.jobs import run_backend_python_suites
        calls = []
        run_backend_python_suites(lambda name, directory: calls.append((name, directory)))
        self.assertEqual([('local', 'tests/Local'), ('examples', 'tests/Examples')], calls)

    def test_plan7_security_and_parity_tests_are_required(self):
        policy = json.loads(Path('tools/ci/coverage.json').read_text())
        required = policy['suites']
        self.assertIn('Integration.DirectProjectionWorkerSecurityTests.HostedProjectionRejectsUnverifiedDatabaseTlsBeforeConnecting', required['non-compose']['required'])
        self.assertIn('Integration.DirectTimelineProjectionTests.HostedProjectionProcessesPersistedTenantWorkWithRestrictedRole', required['non-compose']['required'])
        for name in ('test_both_runtime_tables_match', 'test_mismatch_is_rejected', 'test_missing_duplicate_and_invalid_tables_are_rejected'):
            self.assertIn('test_direct_leap_second_parity.LeapSecondParityTests.' + name, required['contract']['required'])
        self.assertIn('test_job_reports.JobReportTests.test_backend_discovers_local_and_independent_example_suites', required['ci']['required'])

    def test_ci_python_suites_both_run_when_first_fails(self):
        from scripts.ci.jobs import JobError, run_ci_python_suites
        calls=[]
        def run(name, directory):
            calls.append((name, directory))
            if name == 'ci': raise JobError('CI_COMMAND_FAILED')
        with self.assertRaises(JobError): run_ci_python_suites(run)
        self.assertEqual([('ci','tests/CI'),('benchmark','tests/Benchmarks')], calls)

    def test_harnesses_receive_exact_identity_and_real_browser(self):
        from scripts.ci.jobs import plan3_commands
        identity=RunIdentity('run','1','a'*40,'b'*40,None)
        commands=plan3_commands(identity)
        self.assertEqual(len(commands),5)
        self.assertIn(['bash','tests/Plan3/clean-export.sh','--sha','a'*40,
                       '--base-ref','b'*40,'--with-browser'],commands)
        for harness in ('negative-cases.sh','aggregate-reporting.sh'):
            self.assertIn(['bash','tests/Plan3/'+harness,'--base-ref','b'*40],commands)

    def test_interruption_during_validation_cannot_publish_raw_native_payload(self):
        from scripts.ci.jobs import publish_report
        identity=RunIdentity('run','1','a'*40,'b'*40,None)
        with tempfile.TemporaryDirectory() as directory:
            output=Path(directory)/'summary.json'
            report={'job':'backend','suites':[{'name':'non-compose','format':'trx',
                       'report':'synthetic-native-secret-sentinel'}]}
            def interrupt(kind,path,expected,mode="hardening"):
                self.assertNotEqual(path,output)
                self.assertIn('synthetic-native-secret-sentinel',path.read_text())
                self.assertFalse(output.exists())
                raise KeyboardInterrupt
            with patch('scripts.ci.jobs.parse_report',side_effect=interrupt):
                with self.assertRaises(KeyboardInterrupt):publish_report(report,output,identity)
            self.assertFalse(output.exists())

    def test_valid_native_payload_is_normalized_before_atomic_publication(self):
        from scripts.ci.jobs import publish_report
        from scripts.ci.image_identity import ImageIdentity
        from test_image_identity import evidence
        identity=RunIdentity('123','1','a'*40,'b'*40,None)
        policy=json.loads(Path('tools/ci/coverage.json').read_text())
        native=policy['suites']['non-compose']['required']
        local=policy['suites']['local']['required']
        examples=policy['suites']['examples']['required'] + [f'example-{i}' for i in range(policy['suites']['examples']['minimum'] - len(policy['suites']['examples']['required']))]
        trx='<TestRun><Results>'+''.join('<UnitTestResult testName='+quoteattr(name)+' outcome="Passed" />' for name in native)+'</Results><ResultSummary outcome="Completed"><Counters total="'+str(len(native))+'" passed="'+str(len(native))+'" failed="0" /></ResultSummary><Output>synthetic-native-secret-sentinel</Output></TestRun>'
        report={'job':'backend','identity':vars(identity),'status':'success','command_id':'backend',
                'elapsed_seconds':1,'tools':{'python':'3.15.2'},'artifacts':[],
                'suites':[{'name':'non-compose','format':'trx','report':trx},
                          {'name':'local','tests':[{'id':name,'outcome':'passed'} for name in local]},
                          {'name':'examples','tests':[{'id':name,'outcome':'passed'} for name in examples]}]}
        image=ImageIdentity('backend','123','sha256:'+'c'*64,'linux/amd64',None)
        report['image_evidence']=[{'role':'runtime','testedIdentity':vars(image),'scan':evidence(image)}]
        with tempfile.TemporaryDirectory() as directory:
            output=Path(directory)/'summary.json'
            publish_report(report,output,identity)
            text=output.read_text()
            self.assertNotIn('synthetic-native-secret-sentinel',text)
            self.assertNotIn('<TestRun>',text)
            self.assertEqual(json.loads(text)['total'],len(native)+len(local)+len(examples))

class BrowserProvisioningTests(unittest.TestCase):
    def test_privileged_dependencies_are_setup_and_runner_verifies_real_browser(self):
        setup=Path('scripts/ci/setup.sh').read_text()
        runner=Path('scripts/ci/jobs.py').read_text()
        self.assertIn('--with-deps',setup)
        self.assertNotIn('--with-deps',runner)
        self.assertIn('chromium.launch',runner)
        self.assertIn('browser.close',runner)

class MvpExecutionTests(unittest.TestCase):
    def test_mvp_scope_removes_inherited_image_hooks_and_restores_environment(self):
        import os
        from scripts.ci.jobs import execution_mode
        with patch.dict(os.environ,{'CI_IMAGE_EVIDENCE':'unavailable','CI_IMAGE_JOB':'backend'}):
            with execution_mode('mvp','backend',Path('/unused')):
                self.assertNotIn('CI_IMAGE_EVIDENCE',os.environ)
                self.assertNotIn('CI_IMAGE_JOB',os.environ)
            self.assertEqual(os.environ['CI_IMAGE_EVIDENCE'],'unavailable')
        with execution_mode('hardening','backend',Path('/evidence')):
            self.assertEqual(os.environ['CI_IMAGE_EVIDENCE'],'/evidence')

    def test_mvp_setup_does_not_provision_scanners_for_test_jobs(self):
        # Shell execution with inert prerequisite commands proves the branch,
        # without installing tools or requiring scanner downloads.
        import subprocess
        with tempfile.TemporaryDirectory() as directory:
            script=Path(directory)/'setup.sh'
            source=Path('scripts/ci/setup.sh').read_text()
            start=source.index('if [[ "${2:-hardening}"')
            end=source.index('case "${1:-}"')
            script.write_text('set -eu\npython() { echo "$*"; }\n'+source[start:end])
            for job in ('backend','compose','contracts-sdk','web-browser'):
                result=subprocess.run(['bash',str(script),job,'mvp'],capture_output=True,text=True)
                self.assertEqual(result.returncode,0)
                self.assertNotIn('provision_scanners',result.stdout)
