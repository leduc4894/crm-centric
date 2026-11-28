"""Exact assistant-reviewed contract only; never evidence of runtime enforcement."""
import copy
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

import yaml
from scripts.contracts import compatibility

ROOT = Path(__file__).resolve().parents[2]
BASE = 'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6'
OPENAPI = 'docs/contracts/crm-api.openapi.yaml'


class Wave3SecurityReviewTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.repo = Path(self.tmp.name)
        for dirname in ('docs/contracts',):
            shutil.copytree(ROOT / dirname, self.repo / dirname)
        for filename in ('docs/architecture/13-ADR-023-INSTALLATION-CONTRACT.md',
                         'docs/architecture/09-ADR-019-ACCESS-TOKEN-PROFILE.md',
                         'tests/Contract/test_wave3_security_contract.py',
                         'tests/Contract/tools/installation_gate_profile_consumer.py'):
            dest = self.repo / filename
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / filename, dest)
        self.old = yaml.safe_load(subprocess.check_output(['git', 'show', f'{BASE}:{OPENAPI}'], cwd=ROOT))
        self.new = yaml.safe_load((self.repo / OPENAPI).read_bytes())

    def reviewed(self, base=BASE, enabled=True, now=1795737600, old=None, new=None):
        return compatibility.reviewed_security_change(base, OPENAPI, old or self.old,
                                                       new or self.new, self.repo, enabled, now=now)

    def test_mutable_workspace_cannot_provide_review_authority(self):
        # A live worktree is not the snapshot consumed by oasdiff and can be
        # swapped back after review; absent a protected owner it must fail closed.
        self.assertFalse(self.reviewed())

    def test_role_policy_change_invalidates_review(self):
        path = self.repo / 'docs/architecture/07-P0-ACCESS-AND-STATE.md'
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes((ROOT / 'docs/architecture/07-P0-ACCESS-AND-STATE.md').read_bytes() + b' ')
        self.assertFalse(self.reviewed())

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
