import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from scripts.ci.publication import public_coverage_policy, public_suite_cases
from scripts.ci.summary import ReportError

class PublicationRedactionTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.path = Path(self.directory.name)/'coverage.json'
        self.document = {'jobs':{'backend':['suite']},'suites':{'suite':{'minimum':2,'required':['public-required']}}}
        self.path.write_text(json.dumps(self.document))
        self.path_patch = patch('scripts.ci.summary.POLICY_PATH',self.path)
        self.pin_patch = patch('scripts.ci.publication.PUBLIC_COVERAGE_SHA256',hashlib.sha256(self.path.read_bytes()).hexdigest())
        self.path_patch.start();self.pin_patch.start()
        self.addCleanup(self.path_patch.stop);self.addCleanup(self.pin_patch.stop)

    def test_private_theory_names_are_opaque_and_redaction_is_idempotent(self):
        policy=public_coverage_policy()
        raw=[{'id':'public-required','outcome':'passed'},
             {'id':'Theory(private-sentinel)','outcome':'passed'},
             {'id':'Theory(other-private-sentinel)','outcome':'failed'}]
        safe=public_suite_cases('suite',raw,policy)
        self.assertEqual(['public-required','ci-redacted-case-00000001','ci-redacted-case-00000002'],[x['id'] for x in safe])
        self.assertEqual(['passed','passed','failed'],[x['outcome'] for x in safe])
        self.assertEqual(safe,public_suite_cases('suite',safe,policy))
        self.assertNotIn('private-sentinel',json.dumps(safe))

    def test_raw_duplicate_missing_and_skipped_still_fail(self):
        policy=public_coverage_policy()
        for cases in ([{'id':'public-required','outcome':'passed'},{'id':'public-required','outcome':'passed'}],
                      [{'id':'missing','outcome':'passed'},{'id':'other','outcome':'passed'}],
                      [{'id':'public-required','outcome':'passed'},{'id':'other','outcome':'skipped'}]):
            with self.subTest(cases=cases),self.assertRaises(ReportError):public_suite_cases('suite',cases,policy)

    def test_changed_policy_and_reserved_required_name_fail_closed(self):
        self.path.write_text(self.path.read_text()+' ')
        with self.assertRaises(ReportError):public_coverage_policy()
        self.document['suites']['suite']['required']=['ci-redacted-case-00000000']
        self.path.write_text(json.dumps(self.document))
        with patch('scripts.ci.publication.PUBLIC_COVERAGE_SHA256',hashlib.sha256(self.path.read_bytes()).hexdigest()):
            with self.assertRaises(ReportError):public_coverage_policy()

    def test_spoofed_opaque_prefix_is_reassigned_and_never_collides(self):
        policy=public_coverage_policy()
        raw=[{'id':'ci-redacted-case-00000001','outcome':'passed'}, {'id':'public-required','outcome':'passed'}]
        self.assertEqual(['ci-redacted-case-00000000','public-required'],[x['id'] for x in public_suite_cases('suite',raw,policy)])
