import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from scripts.ci.summary import validate_coverage
from scripts.ci.summary import RunIdentity, ReportError, parse_report

IDENTITY = RunIdentity('123', '1', 'a'*40, 'b'*40, None)

def report(job='backend'):
    from scripts.ci.image_identity import ImageIdentity
    from test_image_identity import evidence
    image=ImageIdentity(job,IDENTITY.run_id,'sha256:'+'c'*64,'linux/amd64',None)
    records=[{'role':'runtime','testedIdentity':vars(image),'scan':evidence(image)}] if job=='backend' else []
    return dict(identity=dict(IDENTITY.__dict__), job=job, command_id='unit', status='success',
                elapsed_seconds=1, tools={'python':'3'}, artifacts=[],image_evidence=records,
                suites=[dict(name='local', tests=[dict(id='required', outcome='passed')])])

class SummaryTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        policy = Path(self.directory.name)/'policy.json'
        policy.write_text(json.dumps({'jobs':{'backend':['local']}, 'suites':{
            'local':{'minimum':1,'required':['required']}}}))
        self.patcher = patch('scripts.ci.summary.POLICY_PATH', policy)
        self.patcher.start()
        self.addCleanup(self.patcher.stop)

    def test_mvp_absent_images_are_not_evaluated_but_tests_remain_required(self):
        import copy
        data=report();data.pop('image_evidence')
        data['image_hardening']={'status':'not-evaluated'}
        with tempfile.TemporaryDirectory() as directory:
            path=Path(directory)/'report.json'
            def parse(value):
                path.write_text(json.dumps(value))
                return parse_report('normalized',path,IDENTITY,mode='mvp')
            self.assertEqual(parse(data).passed,1)
            for change in ('failed','skipped','missing','sha','clearance'):
                bad=copy.deepcopy(data)
                if change in ('failed','skipped'):bad['suites'][0]['tests'][0]['outcome']=change
                elif change=='missing':bad['suites']=[]
                elif change=='sha':bad['identity']['candidate_sha']='f'*40
                else:bad['image_hardening']['status']='pass'
                with self.subTest(change=change),self.assertRaises(ReportError):parse(bad)
            with self.assertRaises(ReportError):parse_report('normalized',path,IDENTITY,mode='unknown')

    def test_required_identity_cannot_be_replaced(self):
        data=report()
        data['suites'][0]['tests'][0]['id']='replacement'
        with self.assertRaises(ReportError): self.parse(data)

    def parse(self, data):
        with tempfile.TemporaryDirectory() as directory:
            path=Path(directory)/'report.json'
            path.write_text(json.dumps(data))
            return parse_report('normalized', path, IDENTITY)

    def test_valid_and_additional_tests(self):
        data=report()
        data['suites'][0]['tests'].append(dict(id='new', outcome='passed'))
        self.assertEqual(self.parse(data).total, 2)

    def test_malformed_wrong_run_sha_duplicate_and_skip(self):
        mutations=[lambda d:d.update(identity={}),
                   lambda d:d['identity'].update(run_id='other'),
                   lambda d:d['identity'].update(candidate_sha='c'*40),
                   lambda d:d['suites'][0]['tests'].append(d['suites'][0]['tests'][0]),
                   lambda d:d['suites'][0]['tests'][0].update(outcome='skipped'),
                   lambda d:d['suites'][0].update(tests=[])]
        for mutate in mutations:
            with self.subTest(mutate=mutate):
                data=report(); mutate(data)
                with self.assertRaises(ReportError) as error:self.parse(data)
                self.assertTrue(error.exception.reason_token.startswith('CI_'))
                self.assertTrue(error.exception.correlation_id)

    def test_simulation_allows_added_pass_but_rejects_removed_or_skipped_required(self):
        from scripts.ci.summary import validate_simulation
        policy={'suites':{'contract':{'minimum':2, 'required':['mod.C.test_pass','mod.C.test_skip']}},
                'simulation_skips':{'mod.C.test_skip':'missing prerequisite'}}
        output="test_pass (mod.C.test_pass) ... ok\ntest_skip (mod.C.test_skip) ... skipped 'missing prerequisite'\n"
        validate_simulation(output+"test_new (mod.C.test_new) ... ok\n", policy)
        for bad in (output.splitlines()[0], output.replace('missing prerequisite','unexplained'),
                    output.replace('test_pass (mod.C.test_pass) ... ok',
                                   "test_pass (mod.C.test_pass) ... skipped 'missing prerequisite'")):
            with self.assertRaises(ReportError): validate_simulation(bad,policy)

    def test_gitless_simulation_skips_never_authorize_real_suite_skips(self):
        policy = json.loads(Path('tools/ci/coverage.json').read_text())
        names = (
            'test_direct_contract_review.DirectContractReviewTests.test_evaluator_runs_all_phases_and_labels_breaking',
            'test_direct_contract_review.DirectContractReviewTests.test_evaluator_refuses_unreviewed_changes_and_failed_consumers',
            'test_direct_sdk_generation.DirectSdkGenerationTests.test_canonical_generation_hides_unsafe_typed_operation_and_keeps_v1',
        )
        self.assertTrue(set(names) <= set(policy['simulation_skips']))
        real_policy = {'suites': {'contract': {'minimum': 1, 'required': []}}}
        for name in names:
            with self.subTest(name=name), self.assertRaises(ReportError):
                validate_coverage('contract', [{'id': name, 'outcome': 'skipped'}], real_policy)

    def test_native_parsers_reject_empty_partial_and_skipped_reports(self):
        from scripts.ci.summary import parse_cases
        trx='<TestRun><Results><UnitTestResult testName="required" outcome="Passed" /></Results><ResultSummary><Counters total="1" passed="1" failed="0" /></ResultSummary></TestRun>'
        self.assertEqual(parse_cases('trx',trx),[{'id':'required','outcome':'passed'}])
        vitest={'numTotalTests':1,'testResults':[{'name':'/repo/apps/crm-web/a.test.ts',
            'assertionResults':[{'ancestorTitles':['suite'],'title':'case','status':'passed'}]}]}
        self.assertEqual(parse_cases('vitest',vitest)[0]['id'], 'apps/crm-web/a.test.ts::suite > case')
        browser={'stats':{'expected':1,'unexpected':0,'skipped':0,'flaky':0},'suites':[{'file':'test.spec.ts','specs':[{'title':'case','tests':[
            {'projectName':'chromium','expectedStatus':'passed','status':'expected','results':[{'status':'passed'}]}]}]}]}
        self.assertEqual(parse_cases('playwright',browser)[0]['outcome'],'passed')
        for kind,data in [('trx',trx.replace('total="1"','total="2"')),
                          ('trx',trx.replace('Passed','NotExecuted')),
                          ('vitest',dict(vitest,numTotalTests=2)),
                          ('playwright',{'suites':[]}),('unknown',{})]:
            with self.subTest(kind=kind):
                with self.assertRaises(ReportError):parse_cases(kind,data)

    def test_native_trx_is_validated_inside_run_bound_envelope(self):
        data=report()
        data['suites']=[dict(name='local',format='trx',report=
            '<TestRun><Results><UnitTestResult testName="required" outcome="Passed" />'
            '</Results><ResultSummary><Counters total="1" passed="1" failed="0" />'
            '</ResultSummary></TestRun>')]
        self.assertEqual(self.parse(data).passed,1)
        data['suites'][0]['report']=data['suites'][0]['report'].replace('required','removed')
        with self.assertRaises(ReportError): self.parse(data)

    def test_native_global_errors_cannot_hide_behind_passing_tests(self):
        from scripts.ci.summary import parse_cases
        vitest={'numTotalTests':1,'success':False,'testResults':[{'name':'apps/crm-web/a.test.ts',
            'assertionResults':[{'ancestorTitles':[],'title':'case','status':'passed'}]}]}
        browser={'errors':[{'message':'untrusted'}],'suites':[{'file':'test.spec.ts',
            'specs':[{'title':'case','tests':[{'projectName':'chromium','expectedStatus':'passed',
                                            'results':[{'status':'passed'}]}]}]}]}
        trx='<TestRun><Results><UnitTestResult testName="required" outcome="Passed" /></Results><ResultSummary outcome="Failed"><Counters total="1" passed="1" failed="0" error="1" /></ResultSummary></TestRun>'
        for kind,data in [('trx',trx),('vitest',vitest),('playwright',browser)]:
            with self.subTest(kind=kind):
                with self.assertRaises(ReportError):parse_cases(kind,data)

    def test_playwright_reconciles_stats_and_case_status(self):
        import copy
        from scripts.ci.summary import parse_cases
        browser={'stats':{'expected':1,'unexpected':0,'skipped':0,'flaky':0},
                 'suites':[{'file':'test.spec.ts','specs':[{'title':'case','tests':[
                     {'projectName':'chromium','expectedStatus':'passed','status':'expected',
                      'results':[{'status':'passed'}]}]}]}]}
        self.assertEqual(parse_cases('playwright',browser)[0]['outcome'],'passed')
        bad_stats=[{'expected':1,'unexpected':1,'skipped':1,'flaky':0},
                   {'expected':1,'unexpected':1,'skipped':0,'flaky':0},
                   {'expected':0,'unexpected':1,'skipped':0,'flaky':0},
                   {'expected':2,'unexpected':0,'skipped':0,'flaky':0},
                   {'expected':1,'unexpected':0,'skipped':0,'flaky':1},
                   {'expected':True,'unexpected':0,'skipped':0,'flaky':0},
                   {'expected':-1,'unexpected':0,'skipped':0,'flaky':0}, {}]
        for stats in bad_stats:
            with self.subTest(stats=stats):
                bad=copy.deepcopy(browser);bad['stats']=stats
                with self.assertRaises(ReportError):parse_cases('playwright',bad)
        for status in ('unexpected','skipped','flaky',None):
            bad=copy.deepcopy(browser);bad['suites'][0]['specs'][0]['tests'][0]['status']=status
            with self.subTest(status=status):
                with self.assertRaises(ReportError):parse_cases('playwright',bad)
        bad=copy.deepcopy(browser);del bad['stats']
        with self.assertRaises(ReportError):parse_cases('playwright',bad)

    def test_huge_elapsed_integer_fails_with_safe_report_error(self):
        data=report();data['elapsed_seconds']=10**400
        with self.assertRaises(ReportError) as failure:self.parse(data)
        self.assertTrue(failure.exception.reason_token.startswith('CI_'))
        self.assertTrue(failure.exception.correlation_id)

    def test_missing_and_raw_payload_are_safe(self):
        with self.assertRaises(ReportError) as error:
            parse_report('normalized', Path('/missing'), IDENTITY)
        self.assertNotIn('/missing', str(error.exception))
        with self.assertRaises(ReportError): self.parse({'secret':'SENTINEL'})

class MigrationCoveragePolicyTests(unittest.TestCase):
    def test_policy_requires_current_migration_schema_test(self):
        root = Path(__file__).resolve().parents[2]
        policy = json.loads((root / 'tools/ci/coverage.json').read_text())
        required = policy['suites']['non-compose']['required']
        current = 'Integration.MigrationTests.Up_creates_platform_schema_and_history'
        previous = 'Integration.MigrationTests.Up_creates_only_technical_schema_and_history'
        self.assertIn(current, required)
        self.assertNotIn(previous, required)
        self.assertIn('Task Up_creates_platform_schema_and_history()',
                      (root / 'tests/Integration/MigrationTests.cs').read_text())
