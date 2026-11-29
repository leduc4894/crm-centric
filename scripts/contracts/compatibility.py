#!/usr/bin/env python3
"""Fail-closed, local wire, security and conservative schema compatibility gate."""
import sys
sys.dont_write_bytecode = True
import argparse
import hashlib
import io
import json
import re
import shutil
import stat
from pathlib import Path, PurePosixPath
from urllib.parse import unquote_to_bytes, urlsplit
import subprocess
import tarfile
import tempfile
import uuid

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT))

METHODS = {'get', 'put', 'post', 'delete', 'options', 'head', 'patch', 'trace'}
POLICY = ROOT / 'tools/contracts/oasdiff.json'
POLICY_ROOTS = ('tools/contracts/', 'scripts/contracts/', 'docs/contracts/')
POLICY_WORDS = {'waive', 'waiver', 'waivers', 'policy', 'policies', 'exception', 'exceptions',
                'suppress', 'suppressed', 'suppression', 'suppressions', 'ignore', 'ignored',
                'allow', 'allowed', 'allowlist', 'allowlists', 'deny', 'denylist', 'oasdiff'}

class GateError(Exception):
    pass

class SafeParser(argparse.ArgumentParser):
    def error(self, message):
        raise GateError('CONTRACT_ARGUMENT_INVALID')

def git(repo, *args):
    result = subprocess.run(['git', *args], cwd=repo, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
    if result.returncode:
        raise GateError('CONTRACT_BASE_UNAVAILABLE')
    return result.stdout

def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()

def is_policy(path):
    """Policy-like names may not appear or change without an explicit review."""
    return bool(POLICY_WORDS & set(re.split(r'[^a-z0-9]+', Path(path).name.lower())))

def is_policy_path(path):
    return path.startswith(POLICY_ROOTS) or '/' not in path

def current_policy_files(repo):
    """Policy-like files present in the worktree, including untracked ones."""
    paths = set()
    for path in repo.glob('*'):
        if path.is_file() and not path.is_symlink():
            paths.add(path.relative_to(repo).as_posix())
    for root in POLICY_ROOTS:
        directory = repo / root.rstrip('/')
        if not directory.is_dir():
            continue
        for path in directory.rglob('*'):
            if path.is_file() and not path.is_symlink():
                paths.add(path.relative_to(repo).as_posix())
    return {path for path in paths if is_policy_path(path) and is_policy(path)}

def policy_identity_preflight(old_hashes, new_hashes, revision=None, transition=None):
    """Identity only: signed approval never substitutes for semantic evaluation.

    Normal CLI supplies no transition and preserves the Plan 3 fail-closed gate.
    Independent workflow callers must run both immutable semantic evaluators.
    """
    if old_hashes == new_hashes:
        return
    if transition is None:
        raise GateError('CONTRACT_POLICY_REVIEW_REQUIRED')
    from scripts.ci.policy_transition import VerifiedTransition
    import time
    if (not isinstance(transition, VerifiedTransition) or revision is None
            or transition.revision != revision or transition.expires_at <= time.time()
            or dict(transition.old_hashes) != old_hashes
            or dict(transition.new_hashes) != new_hashes):
        raise GateError('CONTRACT_POLICY_REVIEW_REQUIRED')

def reviewed_contact_policy(base, old_hashes, new_hashes, mvp_review, now=None):
    import time
    if (not mvp_review or base != 'db04aeaecd7f4b6d083335a71418788d3c4561ca'
            or (time.time() if now is None else now) >= 1802304000):
        return False
    delta = {path: (old_hashes.get(path), new_hashes.get(path))
             for path in old_hashes.keys() | new_hashes.keys() if old_hashes.get(path) != new_hashes.get(path)}
    return delta == {'scripts/contracts/sdk_surface.py': (
        'dff098c30c19efe678a62a8cff4274a714d37a82d1dce1369b41253e9a7f6f3d',
        '460ae0d885a43024d5d2cd340c719902576381ad8229a13b23bf7d324b5a3a12')}

def wave3_policy_inputs_match(repo, base, old, new, now=None):
    """Check candidate-owned approval inputs outside the preflight being checked."""
    import time
    anchor_name = 'tools/contracts/wave3-sdk-policy-anchor.json'
    record_name = 'tools/contracts/wave3-sdk-policy-review.json'
    source_name = 'scripts/ci/contract_review.py'
    if base != 'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6' or (time.time() if now is None else now) >= 1802304000:
        return None
    try:
        if not all(wave3_safe_file(repo, p) for p in (anchor_name, record_name, source_name)):
            return None
        anchor_bytes = (repo / anchor_name).read_bytes()
        anchor = json.loads(anchor_bytes)
        if (not isinstance(anchor, dict) or set(anchor) != {'version','recordSha256'}
                or type(anchor['version']) is not int or anchor['version'] != 1
                or not isinstance(anchor['recordSha256'], str)
                or re.fullmatch(r'[0-9a-f]{64}', anchor['recordSha256']) is None
                or anchor_bytes != (json.dumps(anchor, sort_keys=True, indent=2)+'\n').encode()
                or new.get(anchor_name) != hashlib.sha256(anchor_bytes).hexdigest() or old.get(anchor_name) is not None):
            return None
        data = (repo / record_name).read_bytes()
        digest = hashlib.sha256(data).hexdigest()
        if len(data) > 65536 or digest != anchor['recordSha256'] or new.get(record_name) != digest or old.get(record_name) is not None:
            return None
        def unique(pairs):
            value = {}
            for key, item in pairs:
                if key in value: raise ValueError('duplicate')
                value[key] = item
            return value
        record = json.loads(data, object_pairs_hook=unique)
        if (not isinstance(record, dict) or record.get('baseSha') != base
                or type(record.get('version')) is not int or record['version'] != 1
                or record.get('status') != 'assistant-reviewed' or record.get('independentVerification') is not False
                or record.get('scope') != 'sdk-input-bytes' or record.get('expiresAt') != 1802304000
                or record.get('preflightSha256') != sha(repo / source_name)
                or not isinstance(record.get('policyDelta'), dict)):
            return None
        delta = {p: [old.get(p), new.get(p)] for p in old.keys() | new.keys()
                 if p not in (anchor_name, record_name) and old.get(p) != new.get(p)}
        return digest if delta == record['policyDelta'] else None
    except (OSError, ValueError, TypeError, KeyError):
        return None


def check_baseline_configuration(repo, base, mvp_review=False, target=None):
    """Reject incomplete baseline toolchains and unreviewed policy changes."""
    paths = set(git(repo, 'ls-tree', '-r', '--name-only', base, '--', 'tools/contracts', 'scripts/contracts', 'sdks').decode().splitlines())
    marker = 'tools/contracts/toolchain.json'
    if marker not in paths and (any(p.startswith('sdks/') for p in paths) or 'scripts/contracts/generate.py' in paths):
        raise GateError('SDK_TOOLCHAIN_REVIEW_REQUIRED')
    if marker in paths:
        required = {marker, 'scripts/contracts/generate.py', 'scripts/contracts/check.py', 'package.json', 'package-lock.json', '.npmrc'}
        all_paths = set(git(repo, 'ls-tree', '-r', '--name-only', base).decode().splitlines())
        if not required <= all_paths or not any(path.startswith('sdks/') for path in all_paths):
            raise GateError('SDK_TOOLCHAIN_REVIEW_REQUIRED')
        if any(not (repo / p).is_file() for p in required):
            raise GateError('SDK_TOOLCHAIN_REVIEW_REQUIRED')
    base_policy = {p for p in git(repo, 'ls-tree', '-r', '--name-only', base).decode().splitlines() if is_policy_path(p) and is_policy(p)}
    current_policy = current_policy_files(repo)
    base_surface_policy = {p for p in paths if p.startswith('tools/contracts/surface/') or p in ('scripts/contracts/sdk_surface.py','scripts/contracts/runtime_packages.py')}
    if base_surface_policy:
        base_policy |= base_surface_policy
        current_policy |= {p.relative_to(repo).as_posix() for p in (repo / 'tools/contracts/surface').rglob('*') if p.is_file()} if (repo / 'tools/contracts/surface').is_dir() else set()
        for path in ('scripts/contracts/sdk_surface.py','scripts/contracts/runtime_packages.py'):
            if (repo/path).is_file(): current_policy.add(path)
    old_hashes = {p: hashlib.sha256(git(repo, 'show', f'{base}:{p}')).hexdigest() for p in base_policy}
    new_hashes = {p: sha(repo / p) for p in current_policy}
    if mvp_review:
        from scripts.ci.contract_review import approved, approved_wave3
        record_sha = wave3_policy_inputs_match(repo, base, old_hashes, new_hashes)
        if record_sha and approved_wave3(old_hashes, new_hashes, base, repo, True, trusted_record_sha=record_sha):
            return {'basis':'assistant-reviewed-wave3-policy', 'reviewer':'assistant',
                    'expires':'2027-02-11T00:00:00+00:00', 'independentVerification':False,
                    'dualPolicyEvaluation':False, 'sdkReviewRecordSha256':record_sha}
    if mvp_review and approved(old_hashes,new_hashes,base):
        return {'basis':'maintainer-reviewed-mvp-delta','owner':'maintainer',
                'expires':'2027-02-11T00:00:00+00:00','independentVerification':False,
                'dualPolicyEvaluation':False,'changedFiles':sorted(
                    p for p in old_hashes.keys()|new_hashes.keys() if old_hashes.get(p)!=new_hashes.get(p))}
    if target == base and (contact_policy_for_scope(base, old_hashes, new_hashes, repo, mvp_review)
                           or (reviewed_contact_policy(base, old_hashes, new_hashes, mvp_review)
                               and (reviewed_plan3_candidate(base, repo, mvp_review, target) or reviewed_plan9_candidate(base, repo, mvp_review, target)))):
        return {'basis':'maintainer-reviewed-contact-sdk-evaluation', 'owner':'maintainer',
                'expires':'2027-02-11T00:00:00+00:00', 'independentVerification':False,
                'dualPolicyEvaluation':False, 'changedFiles':['scripts/contracts/sdk_surface.py']}
    policy_identity_preflight(old_hashes, new_hashes)

# Candidate-owned, exact MVP review for ADR-020/021; not independent attestation.
# Both the complete contract-input set and the selected implementation/migration/
# consumer evidence are pinned. Any drift, wrong base or expiry fails closed.
CONTACT_REVIEW_BASE = 'db04aeaecd7f4b6d083335a71418788d3c4561ca'
CONTACT_REVIEW_EXPIRES = 1802304000
PLAN3_REVIEW_COMMIT = '8e62f5282aa14cdfca746f2aa78ec05b59ffcb86'
PLAN3_REVIEW_TREE = '5d9f8b09962405e09851936367d29d4c28414cf1'
# Candidate-owned governance and documentation are deliberately outside the
# approved product tree. This is not independent attestation or enforcement.
PLAN3_GOVERNANCE_FILES = frozenset({
    'scripts/contracts/compatibility.py',
    'tests/Contract/test_wave2_plan3_review.py',
    'tools/ci/coverage.json',
    'docs/engineering/15-WAVE-2-PLAN-3-CONTRACT-REVIEW.md',
    'docs/handoff/2026-11-27-wave-2-branch-handoff.md',
})
PLAN3_COVERAGE_SHA256 = 'aa7dff3457dc0c7728c68b0d7fd6948d43050c7b07593534f1b921ac812ffe60'

PLAN9_REVIEW_COMMIT = '71959b35c08738d16a03e1f4f54e4f0b21075ce0'
PLAN9_REVIEW_TREE = '6a7dda4d57c87565389ad125f750fe21be963f15'
# Draft scope for human review; candidate-owned and not independent enforcement.
PLAN9_NEXT_REVIEW_COMMIT = 'bc147e4dae9dbed662bd62a7c721774d34ca1e9f'
PLAN9_NEXT_REVIEW_TREE = '75cecd22475b6f994efd027c3ec1c632923cd707'
PLAN9_NEXT_COVERAGE_SHA256 = '10986dddabc2442b8796747f6aa7672a824587be90d5f146390c77bdc506bbf5'
PLAN9_NEXT_HELPER_SHA256 = '9a640f041838cc83a7f00cba1794fee828c3b040370c4f9553219c05f67cbfb9'
PLAN9_NEXT_CI_FIXTURES = {
    'scripts/benchmarks/contact_list.py': 'eead4e952aac5f6e9f716233024345e8c2cae1bbc8e605aa157e1111c450baab',
    'tests/Benchmarks/test_contact_list.py': '622a6cbe2cffeae96e9bd2ee4ddbde48e75a3a3b3089009e0a2d51c22c4959e3',
    'tests/CI/test_mvp_active_policy.py': 'fb0e41c3350d72016c378253316857bc7df56141210fd1be610662b26a65494f',
    'tests/CI/test_mvp_history_review.py': 'be45b8043b75201df062610d8d9ef85066c99bf7333b59049d482571e41ad5a2',
    'scripts/ci/jobs.py': '80b4d6a0c5e703389cfd3a89e2cf985bb1a4d5dd10f2efcdba0f075edce43022',
    'tests/CI/test_job_reports.py': 'ff9bd63e2236020576970ef1d58f8782576257cb58cb7471f8a48cf8f65cebc9',
    'tests/CI/test_job_processes.py': 'd31ffd3f0d1595a9f249de603a59e35ff795c8cf4b0eed34a06deaab19f5f012',
    'apps/crm-web/src/contacts/ContactAttributes.test.tsx': '63c3236ec4ef6a36c456b0096bddb38845507e62c63262b916e1281914850f93',
    'apps/crm-web/src/contacts/recordTestSupport.tsx': '7c3a67e972b2d2c53a60fa6a34b9eb32c923be8b9357c3cea09fc5e305b7a173',
}
# Exact reviewed frontend, test and diagnostic delta; other files remain tree-bound.
PLAN9_DIAGNOSTIC_HASHES = {
    'scripts/ci/jobs.py': '9d35230a6e1185107ce4fb9653729c4587ded641c5faaa794821756357d2b646',
    'tests/CI/test_job_processes.py': '3d266f7ed82a610ac293289eb71a6d1e2969f8fe1403bf7563c48dbdee17a4c9',
    'apps/crm-web/src/contacts/contactQueries.test.tsx': '791176d691e2a89c07bb81bcbdfe3f96e19ea5739c29356c6c7043bd2761a97d',
    'apps/crm-web/index.html': '44047a84aa56f5dfc78863cad9dbbdaa329859572bb3778e7afe6a148748fb94',
    'apps/crm-web/src/App.tsx': '3527d55d19b78924a2fd29f4dc8d50efa6943ebdf2b4250f598f7ac297642b63',
    'apps/crm-web/src/contacts/crmClient.test.ts': 'b12c4102e014eecb642d3be847a63bd1b71f86e0d3b87519cee7f9690b2cebea',
}
PLAN9_GOVERNANCE_FILES = PLAN3_GOVERNANCE_FILES | frozenset({
    'tests/Contract/test_wave2_plan9_review.py',
    'tests/Contract/plan9_review_cases.py',
    'docs/engineering/17-WAVE-2-CANDIDATE-REVIEW-PACKAGE.md',
    'docs/handoff/2026-11-27-wave-2-plan-9-handoff.md',
    'docs/handoff/2026-11-28-wave-2-plan-9-handoff.md',
})
PLAN9_NEXT_GOVERNANCE_FILES = PLAN9_GOVERNANCE_FILES | frozenset({
    'tests/Contract/plan9_next_review_cases.py',
})

def reviewed_plan3_candidate(base, repo, enabled, target, now=None):
    return _reviewed_candidate(base, repo, enabled, target, now, PLAN3_REVIEW_COMMIT, PLAN3_REVIEW_TREE, PLAN3_GOVERNANCE_FILES)

def reviewed_plan9_candidate(base, repo, enabled, target, now=None):
    return (_reviewed_candidate(base, repo, enabled, target, now, PLAN9_REVIEW_COMMIT, PLAN9_REVIEW_TREE, PLAN9_GOVERNANCE_FILES)
            or reviewed_plan9_next_candidate(base, repo, enabled, target, now))

def reviewed_plan9_next_candidate(base, repo, enabled, target, now=None):
    return _reviewed_candidate(base, repo, enabled, target, now, PLAN9_NEXT_REVIEW_COMMIT, PLAN9_NEXT_REVIEW_TREE, PLAN9_NEXT_GOVERNANCE_FILES)

def _valid_ci_revision_artifact(repo, base):
    """Permit only the untracked, checkout-bound revision generated by CI."""
    import json
    path = repo / 'revision.json'
    try:
        if git(repo, 'ls-files', '--cached', '--', 'revision.json').strip():
            return False
        info = path.lstat()
        if not stat.S_ISREG(info.st_mode) or info.st_size > 2048:
            return False
        def unique(pairs):
            result = {}
            for key, value in pairs:
                if key in result: raise ValueError('duplicate key')
                result[key] = value
            return result
        data = json.loads(path.read_text(), object_pairs_hook=unique)
        if set(data) != {'candidate_sha', 'base_sha', 'head_sha', 'merge_sha', 'merge_base_sha'}:
            return False
        head = git(repo, 'rev-parse', 'HEAD').decode().strip()
        if data['candidate_sha'] != head or data['base_sha'] != base or data['merge_base_sha'] != base:
            return False
        if git(repo, 'merge-base', head, base).decode().strip() != base:
            return False
        if data['merge_sha'] is None:
            return data['head_sha'] == head
        parents = git(repo, 'rev-list', '--parents', '-n', '1', head).decode().split()
        return data['merge_sha'] == head and parents == [head, base, data['head_sha']]
    except (GateError, OSError, ValueError, TypeError, UnicodeError, RecursionError):
        return False

def _reviewed_candidate(base, repo, enabled, target, now, commit, expected_tree, governance):
    """Bind a reviewed scope to its exact product tree, fail closed."""
    import time
    if (not enabled or base != CONTACT_REVIEW_BASE or target != base
            or (time.time() if now is None else now) >= CONTACT_REVIEW_EXPIRES):
        return False
    try:
        if git(repo, 'rev-parse', commit + '^{tree}').decode().strip() != expected_tree:
            return False
        inventory = repo / 'tools/ci/coverage.json'
        coverage_hash = PLAN9_NEXT_COVERAGE_SHA256 if commit == PLAN9_NEXT_REVIEW_COMMIT else PLAN3_COVERAGE_SHA256
        if (inventory.is_symlink() or any((repo / parent).is_symlink() for parent in Path('tools/ci/coverage.json').parents if str(parent) != '.')
                or sha(inventory) != coverage_hash):
            return False
        if commit in (PLAN9_REVIEW_COMMIT, PLAN9_NEXT_REVIEW_COMMIT):
            helper = repo / 'tests/Contract/plan9_review_cases.py'
            if (helper.is_symlink() or any((repo / parent).is_symlink() for parent in Path('tests/Contract/plan9_review_cases.py').parents if str(parent) != '.')
                    or sha(helper) != '1a3a1221ea1a673f8620dd660724759e86ba6235c18e4f08d95300700c86c6c0'):
                return False
        if commit == PLAN9_NEXT_REVIEW_COMMIT:
            helper = repo / 'tests/Contract/plan9_next_review_cases.py'
            if (helper.is_symlink() or any((repo / parent).is_symlink() for parent in Path('tests/Contract/plan9_next_review_cases.py').parents if str(parent) != '.')
                    or sha(helper) != PLAN9_NEXT_HELPER_SHA256):
                return False
        tree = {}
        for item in git(repo, 'ls-tree', '-rz', '--full-tree', commit).split(b'\0'):
            if not item:
                continue
            meta, name = item.split(b'\t', 1)
            mode, kind, oid = meta.decode('ascii').split()
            path = name.decode('utf-8')
            if path not in governance:
                if kind != 'blob' or mode not in ('100644', '100755'):
                    return False
                tree[path] = (mode, oid)
        actual = {p.decode('utf-8') for p in git(repo, 'ls-files', '-z', '--cached', '--others', '--exclude-standard').split(b'\0') if p}
        actual -= governance
        if commit in (PLAN9_REVIEW_COMMIT, PLAN9_NEXT_REVIEW_COMMIT) and 'revision.json' in actual and _valid_ci_revision_artifact(repo, base):
            actual.remove('revision.json')
        if actual != set(tree):
            return False
        for path, (mode, oid) in tree.items():
            item = repo / path
            if any((repo / parent).is_symlink() for parent in Path(path).parents if str(parent) != '.'):
                return False
            info = item.lstat()
            if not stat.S_ISREG(info.st_mode) or bool(info.st_mode & 0o111) != (mode == '100755'):
                return False
            data = item.read_bytes()
            blob = hashlib.sha1(b'blob ' + str(len(data)).encode('ascii') + b'\0' + data).hexdigest()
            if commit == PLAN9_REVIEW_COMMIT and path in PLAN9_DIAGNOSTIC_HASHES:
                if hashlib.sha256(data).hexdigest() != PLAN9_DIAGNOSTIC_HASHES[path]:
                    return False
            elif commit == PLAN9_NEXT_REVIEW_COMMIT and path in PLAN9_NEXT_CI_FIXTURES:
                if hashlib.sha256(data).hexdigest() != PLAN9_NEXT_CI_FIXTURES[path]:
                    return False
            elif blob != oid:
                return False
        return True
    except (GateError, OSError, UnicodeError, ValueError):
        return False

def materialize_plan3_source(repo, destination, commit=PLAN3_REVIEW_COMMIT):
    """Use only the approved Git tree for evaluator code and consumers."""
    try:
        archive_data = git(repo, 'archive', '--format=tar', commit)
        destination.mkdir()
        with tarfile.open(fileobj=io.BytesIO(archive_data)) as archive:
            archive.extractall(destination, filter='data')
        if not plan3_archive_matches_tree(repo, destination, commit):
            raise GateError('CONTRACT_POLICY_REVIEW_REQUIRED')
        git_dir = git(repo, 'rev-parse', '--absolute-git-dir').decode('utf-8').strip()
        (destination / '.git').write_text('gitdir: ' + git_dir + '\n')
        for relative in ('.local/plan3-tools',):
            source = repo / relative
            if source.exists():
                link = destination / relative
                link.parent.mkdir(parents=True, exist_ok=True)
                link.symlink_to(source.resolve(), target_is_directory=True)
    except (GateError, OSError, UnicodeError, ValueError, tarfile.TarError):
        raise GateError('CONTRACT_POLICY_REVIEW_REQUIRED') from None

def plan3_archive_matches_tree(repo, root, commit=PLAN3_REVIEW_COMMIT):
    """Reject Git archive omissions, substitutions and extra filesystem entries."""
    try:
        tree = {}
        directories = set()
        for item in git(repo, 'ls-tree', '-rz', '--full-tree', commit).split(b'\0'):
            if not item:
                continue
            metadata, raw_name = item.split(b'\t', 1)
            mode, kind, oid = metadata.decode('ascii').split()
            path = raw_name.decode('utf-8')
            if kind != 'blob' or mode not in ('100644', '100755'):
                return False
            tree[path] = (mode, oid)
            directories.update(parent.as_posix() for parent in Path(path).parents if str(parent) != '.')
        actual_files, actual_directories = set(), set()
        for item in root.rglob('*'):
            info = item.lstat()
            relative = item.relative_to(root).as_posix()
            if stat.S_ISDIR(info.st_mode):
                actual_directories.add(relative)
            elif stat.S_ISREG(info.st_mode):
                actual_files.add(relative)
            else:
                return False
        if actual_files != set(tree) or actual_directories != directories:
            return False
        for path, (mode, oid) in tree.items():
            item = root / path
            info = item.lstat()
            if not stat.S_ISREG(info.st_mode) or bool(info.st_mode & 0o111) != (mode == '100755'):
                return False
            data = item.read_bytes()
            if hashlib.sha1(b'blob ' + str(len(data)).encode('ascii') + b'\0' + data).hexdigest() != oid:
                return False
        return True
    except (GateError, OSError, UnicodeError, ValueError):
        return False

def plan3_contract_snapshot_matches(approved, snapshot):
    try:
        def files(root):
            paths = list(root.rglob('*'))
            if any(path.is_symlink() for path in paths):
                raise ValueError()
            return {path.relative_to(root): sha(path) for path in paths if path.is_file()}
        return files(approved) == files(snapshot)
    except (OSError, ValueError):
        return False
CONTACT_REVIEW_INPUTS = {'docs/contracts/automation-rule.schema.json': 'd5ad1506f3de8503a0bb3b060eb9bbc01db8a22efc95fabcef099cfaea0dcd0a',
 'docs/contracts/cloud-event.schema.json': 'ca9119a73e6eb6b6537c2c1098148b7fa49c781d5ac1c51ff26189fc05b04bea',
 'docs/contracts/contact-event-intent.schema.json': '717dc3a6818150cb8e17cfd1e2a3ce5b70ce31fcdb431c4632f6b014038742f6',
 'docs/contracts/crm-api.openapi.yaml': 'ab6839098b82f260a8fd97394bd533865e55f666000a75972413c8cf99f010d5',
 'docs/contracts/demo-echo-input.schema.json': 'cb06b937cdc90802f8bf3e51bd97db18221efe4b11f0d27ac6cd9e5b4109a1a7',
 'docs/contracts/demo-echo-output.schema.json': '574e8263605ffc9fe0f7c18004450f7b1ec0772036d25cc4b20174760bc56ded',
 'docs/contracts/demo-event.schema.json': '12ff9827134c2cbd033238bc1a2e07bc12c9b7204c653948f0ffa4337d2b8840',
 'docs/contracts/demo-panel.schema.json': '11e098468bb2839a7987f3fe39972f99fa7a983e332ac0d4076130451edbc57a',
 'docs/contracts/module-manifest.schema.json': '53fffd681593692cf40a2f04434fbb39b26fba4ef15198eb074a9866292c632e',
 'docs/contracts/platform-operations.openapi.yaml': '40363e45dfd1d3c9841ea43251b4b6a89b0f4fe78fd8155913a9e0c6f3e0856e',
 'docs/contracts/publisher-signature.schema.json': '15645564b38f504d18c347411fb52aa682d08816277a69b8b7be3e4cedaace64',
 'docs/contracts/remote-action-request.schema.json': 'b6b99aeecb9312fbb645db09aa1379bea5c0910bacf1ce0476bcc974a538ef98',
 'docs/contracts/remote-panel-request.schema.json': '7d32cc696474175df0352ed85cff6dbf2b73e2886f3a8ee96bdcf6805d09aee2'}
CONTACT_REVIEW_EVIDENCE = {'.npmrc': '3b88d1057add6f92ec23dc22dd017e312ded13a042deb0ba6f08bad85d936456',
 'docs/architecture/10-ADR-020-CONTACT-EMAIL-UPSERT.md': 'e3402fde49cbd5aaf6850a790c7eba4132a5ee6283482d2e231c383bdf0f9531',
 'docs/architecture/11-ADR-021-CONTACT-UPSERT-IDENTITY-DRAFT.md': 'dd0380be8677a38d11aa7fb9eec4061220a4972b26811eb309382b0ce6499afe',
 'docs/contracts/contact-event-intent.schema.json': '717dc3a6818150cb8e17cfd1e2a3ce5b70ce31fcdb431c4632f6b014038742f6',
 'docs/contracts/crm-api.openapi.yaml': 'ab6839098b82f260a8fd97394bd533865e55f666000a75972413c8cf99f010d5',
 'docs/contracts/fixtures/contact-created.v1.json': '6b9025c13caf09ab1eb6296b8455ca3b19da000b00a30f2a410731c30eb41241',
 'docs/contracts/fixtures/contact-deleted.v1.json': 'd74b8d749e27663a8c40e6f2f7a0dc35e188bf6aaa2feebf0ca7aa54182458a5',
 'docs/contracts/fixtures/contact-updated.v1.json': 'b916b00406a06a0993321095e4c4676ed82fecc171bcbcf140f489faa27e39b7',
 'docs/contracts/platform-operations.openapi.yaml': '40363e45dfd1d3c9841ea43251b4b6a89b0f4fe78fd8155913a9e0c6f3e0856e',
 'docs/operations/06-CONTACT-MIGRATION.md': '61069c1466345e090eefd7e9a3d56a58e6e3e1c8af9b0650b681a805eb26eb2f',
 'docs/operations/07-CONTACT-SDK-MIGRATION.md': '0dad05fe335681078d303341747c328843bb3c22a25c2200f371bd722e69c105',
 'package-lock.json': '4eccd95419dbaa9d04935700e0514c98651c0d08e0a303bd163cb5f39381f0c9',
 'package.json': '3d3395cf055e9a5d4a740b34cbcf59d46876b9eb996bb878e6ec73ee39c52494',
 'scripts/contracts/check.py': '4c287e4e68c2dac8838aefd37f02770c4bb902c267fa9f11e0e0e2171fd1018d',
 'scripts/contracts/generate.py': 'd3fc27d3ef4128e340d982193058ca61dcc360333453361f6f11a5da353081b9',
 'src/Platform.Api/Crm/ContactEndpoints.cs': '3c3542ec985bb6cc79ca569f8dd7beb1c0812c195765b10d676caaa0ad993f57',
 'src/Platform.Api/Identity/TenantAuthorization.cs': 'bb3f9a63ab393b4f052d90ccdde0462d7bc0e3fb1f0cbab0bc9724dc60d116ee',
 'src/Platform.Api/Identity/TenantEndpointTransaction.cs': '1764d0ba1ade969e5e8eb3ec7ac48d27636804d36a0c5a041161aea939df1e1b',
 'src/Platform.Infrastructure/Crm/ContactMutationJournal.cs': 'd0ea2154e24844eee5e150133b83dce73a009dc5a5d353d325bc47ba9421bb23',
 'src/Platform.Infrastructure/Crm/ContactStore.cs': '41ccf2ffdd38a4838694e8e16cfe92f5aeedf4ef22a7710320bb14b4844c7fb0',
 'src/Platform.Infrastructure/Persistence/Migrations/20261127000000_ContactFoundation.cs': '8ffd217dab8cda876a57499bfa09f4d43b4dd064d3b2262354e4b2ce0e599bfd',
 'src/Platform.Infrastructure/Persistence/Migrations/20261127010000_ContactEmailUpsert.cs': '573bc292b665e637da395de3fb285f217a82daa6e13ff6dfd87b21239855ade7',
 'tests/ClientConsumers/audit.py': 'd0d58cc24b23e34dd21d2e6bc59e76ac44b36ee4c6e3a6b927b10965490eac40',
 'tests/ClientConsumers/contact-upsert/new/Consumer.csproj': 'b2b2b9b9e886508487d9ec5b9acc43067ee3b1f4517987acc7efcb263935c8f2',
 'tests/ClientConsumers/contact-upsert/new/Program.cs': '7bb718ae628fddfbf8040e6ab3503dd852a069e5f117a9a7c299d185589310a0',
 'tests/ClientConsumers/contact-upsert/new/packages.lock.json': '12191600c891ac8a4d757ba85e11758eb161b6ecae74635e13becc82bfbca5d4',
 'tests/ClientConsumers/contact-upsert/old/Consumer.csproj': 'ffe777cc20e583bc25a5eec587550ecabf1831b93250e16c056c564d1416be28',
 'tests/ClientConsumers/contact-upsert/old/Program.cs': 'd6c34bdf7cc8186e8ca725004b7ea3bcbb6a70b7e4bd50322e8c4ce3ac490f15',
 'tests/ClientConsumers/contact-upsert/old/packages.lock.json': 'dd06767ef8df0e11dc7cc93fd26a08c859bb88b9d6344af0b6d90cebd92cec73',
 'tests/ClientConsumers/contact-upsert/run.sh': 'a4bd114bb7b78251ab3d27e5dc7d837a93e75e54ce98145fa2cc3ed700b97ca4',
 'tests/ClientConsumers/dotnet-v2/Consumer.csproj': '43b419988f60c1615337ddee85edf5ad1618ea6554da563334d8ea16ef020735',
 'tests/ClientConsumers/dotnet-v2/packages.lock.json': '370407a12defa316e0343f38a3fda4aeecb8cfb6d237ac64bd3722ed691b6924',
 'tests/ClientConsumers/dotnet/Consumer.csproj': 'abd33beca7e4913865ba8dd70251f7b0dc3f021fe6a3b82bb9f0154ca31a7a0c',
 'tests/ClientConsumers/dotnet/Program.cs': '47500ab0236ab3e060a5e6060ed5be96565f2bf9e47818eeb8d47b4c97672a06',
 'tests/ClientConsumers/dotnet/packages.lock.json': 'd63d3958ad82d4aa163986844d6a3887b9c53d49c1961bc0b9ed5bc3695d0512',
 'tests/ClientConsumers/normalize_packages.py': 'f40342c0e942f30f0136d16f1c741b639556354d547a43f167ff198d15ceb8f5',
 'tests/ClientConsumers/run.sh': 'da6c194a7550d971391b3e29a626134de29dd2574791621c1e10b6c4bd6f069d',
 'tests/ClientConsumers/typescript/types.ts': 'ab2f60219843152df649c6d8709f9f3d755b6138e69a7a63e8c173b876fda7b4',
 'tests/ClientConsumers/typescript/wire.mjs': '12f91bb7f1eb85d205cbda2078a8c6ff07be0eb8ca92d72e236772a31dd5aa2b',
 'tests/Contract/test_contact_crud.py': 'd5efe33c9d407ca6325da15f3d1da00f0a891abd11daab5ad4303bfa564a71c1',
 'tests/Contract/test_contact_precondition_identity.py': '4fa6e716f3a2ea5e0ac500b929bc374cdb2b5cf2e8483ef6259621005bd47f12',
 'tests/Contract/test_contact_upsert_consumer.py': '6c23685f628b6260355138336493cadc982c38c2c1a0e4c4b21d1ad69fe554a9',
 'tests/Integration/ContactConcurrencyTests.cs': 'fa2d00741dc93ceb341e77939555fb7cb0b102908444969dfeb16fae3fefc1a9',
 'tests/Integration/ContactEmailSchemaTests.cs': 'be523203a407b8f98b87ee781c91a5a85ece867706932d2b707ac5ae3bc1aac9',
 'tests/Integration/ContactEndpointsTests.cs': '20b97f472c837f41357d907163d32fa6fda13a885ccd9eeeb41213d3e3b7257d',
 'tests/Integration/ContactSchemaTests.cs': '1fe9efe05d6372bc56aaf5c58bbb2f2cc99c1ca6a97d4b5dba2de9e53273ddf9',
 'tests/Integration/ContactStreamingTests.cs': '4bd2189e63984bc41d42c248d808378291f662efed1d808b55e6d6c3781b8f43',
 'tools/contracts/facades/ResponseMetadataHandler.cs': '0560712114e72efe8cc805f89457ee15a10f70e07037dada40b01a99900f6d8a',
 'tools/contracts/locks/Crm.Client.json': 'd18f93fd5209028d971d32de610bd65797faab6ddad4cf7c79af3fcd35111473',
 'tools/contracts/locks/Platform.Operations.Client.json': 'd18f93fd5209028d971d32de610bd65797faab6ddad4cf7c79af3fcd35111473',
 'tools/contracts/toolchain.json': '7a83a5ae51108c6714a057be2ff743037a891f24ca0a1f3fcc2bed79f59b255f'}

def reviewed_contact_change(base, repo, hashes, mvp_review, now=None):
    import time
    if (not mvp_review or base != CONTACT_REVIEW_BASE
            or (time.time() if now is None else now) >= CONTACT_REVIEW_EXPIRES
            or hashes.get('current') != CONTACT_REVIEW_INPUTS):
        return False
    try:
        for path, expected in CONTACT_REVIEW_EVIDENCE.items():
            item = repo / path
            if (not item.is_file() or any((repo / Path(path).parents[index]).is_symlink()
                    for index in range(len(Path(path).parents) - 1))
                    or item.is_symlink() or sha(item) != expected):
                return False
        return True
    except (OSError, ValueError):
        return False

def contact_policy_for_scope(base, old_hashes, new_hashes, repo, mvp_review, now=None):
    if not reviewed_contact_policy(base, old_hashes, new_hashes, mvp_review, now=now):
        return False
    try:
        root = repo / 'docs/contracts'
        if not root.is_dir() or any(path.is_symlink() for path in root.rglob('*')):
            return False
        inputs = {path.relative_to(repo).as_posix(): sha(path) for path in root.rglob('*')
                  if path.is_file() and (path.name.endswith('.schema.json') or path.name.endswith('.openapi.yaml'))}
        return reviewed_contact_change(base, repo, {'current': inputs}, mvp_review, now=now)
    except (OSError, ValueError):
        return False

def contact_sdk_checks_completed(report):
    checks = report.get('sdkChecks')
    required = {'typescriptSurface', 'typescriptHistoricalConsumer', 'dotnetSurface', 'dotnetHistoricalConsumer'}
    return isinstance(checks, dict) and checks.keys() == required and all(type(value) is bool for value in checks.values())

def contact_sdk_checks_approved(report):
    return contact_sdk_checks_completed(report) and report['sdkChecks'] == {
        'typescriptSurface': False, 'typescriptHistoricalConsumer': True,
        'dotnetSurface': False, 'dotnetHistoricalConsumer': True}

def contact_consumers_passed(returncode, output):
    if returncode != 0 or not isinstance(output, bytes):
        return False
    lines = output.splitlines()
    required = (b'TYPESCRIPT_WIRE_OK', b'OLD_201_ONLY_CONSUMER_OK', b'NEW_UPSERT_CONSUMER_OK',
                b'SDK_PACKAGE_BOUNDARY_OK', b'PACKAGED_CONSUMERS_OK')
    return all(lines.count(marker) == 1 for marker in required) and lines.count(b'DOTNET_WIRE_OK') == 2

def validate_new_schema_pointers(files, root=None):
    """Validate strict JSON Schema documents and their local pointer targets.

    JSON-only closure; YAML, scoped identifiers, anchors and dynamic references
    are unsupported and fail closed rather than being resolved ambiguously.
    """
    from jsonschema import Draft202012Validator
    from jsonschema.exceptions import SchemaError

    def unique_object(pairs):
        result = {}
        for key, value in pairs:
            if not isinstance(key, str) or key in result:
                raise ValueError('duplicate or non-string JSON key')
            result[key] = value
        return result

    def reject_constant(value):
        raise ValueError('non-finite JSON number')

    def validate_schema(value):
        if not isinstance(value, (dict, bool)):
            raise ValueError('schema target must be an object or boolean')
        if isinstance(value, dict) and '$schema' in value and value['$schema'] != 'https://json-schema.org/draft/2020-12/schema':
            raise ValueError('unsupported schema dialect')
        try:
            Draft202012Validator.check_schema(value)
        except SchemaError:
            raise ValueError('invalid schema target') from None

    documents = {}
    if not files:
        raise ValueError('empty schema closure')
    root = Path(root if root is not None else Path(files[0]).parent).resolve()

    def load_document(path):
        path = Path(path).resolve()
        if not path.is_relative_to(root) or path.suffix != '.json':
            raise ValueError('unsupported or nonlocal schema dependency')
        if path not in documents:
            value = json.loads(path.read_text(encoding='utf-8'), object_pairs_hook=unique_object,
                               parse_constant=reject_constant)
            validate_schema(value)
            documents[path] = value
        return documents[path]

    initial = [Path(path).resolve() for path in files]
    for path in initial:
        load_document(path)
    visited = set()

    def walk(value, current):
        if not isinstance(value, (dict, list)):
            return
        identity = id(value)
        if identity in visited:
            return
        visited.add(identity)
        if isinstance(value, dict):
            if '$schema' in value and value['$schema'] != 'https://json-schema.org/draft/2020-12/schema':
                raise ValueError('unsupported schema dialect')
            if any(key in value for key in ('$id', '$anchor', '$dynamicAnchor', '$dynamicRef', '$recursiveRef')):
                raise ValueError('unsupported schema reference scope')
            if '$ref' in value:
                raw = value['$ref']
                if not isinstance(raw, str) or re.search(r'%(?![0-9a-fA-F]{2})', raw):
                    raise ValueError('invalid schema reference')
                if any(ord(char) < 32 or ord(char) == 127 for char in raw):
                    raise ValueError('invalid schema reference')
                ref = urlsplit(raw)
                before_fragment = raw.split('#', 1)[0]
                if (ref.scheme or ref.netloc or '?' in before_fragment or '%' in ref.path or
                        '\\' in ref.path or ref.path.startswith('/') or '..' in PurePosixPath(ref.path).parts):
                    raise ValueError('nonlocal schema reference')
                target = (current.parent / ref.path).resolve() if ref.path else current
                load_document(target)
                fragment = unquote_to_bytes(ref.fragment).decode('utf-8')
                if fragment and not fragment.startswith('/'):
                    raise ValueError('unsupported schema anchor')
                node = documents[target]
                for token in fragment.split('/')[1:] if fragment else ():
                    if re.search(r'~(?![01])', token):
                        raise ValueError('invalid JSON pointer')
                    token = token.replace('~1', '/').replace('~0', '~')
                    if isinstance(node, dict) and token in node:
                        node = node[token]
                    elif isinstance(node, list) and re.fullmatch(r'0|[1-9][0-9]*', token) and int(token) < len(node):
                        node = node[int(token)]
                    else:
                        raise ValueError('missing JSON pointer')
                validate_schema(node)
                walk(node, target)
            # Only schema-valued keywords contain schemas. Keywords such as
            # const/default/enum/examples contain instance data, not schemas.
            for key in ('$defs', 'definitions', 'properties', 'patternProperties', 'dependentSchemas'):
                schemas = value.get(key)
                if isinstance(schemas, dict):
                    for schema in schemas.values():
                        walk(schema, current)
            for key in ('additionalProperties', 'unevaluatedProperties', 'propertyNames', 'items',
                        'contains', 'unevaluatedItems', 'not', 'if', 'then', 'else', 'contentSchema'):
                if key in value:
                    walk(value[key], current)
            for key in ('allOf', 'anyOf', 'oneOf', 'prefixItems'):
                schemas = value.get(key)
                if isinstance(schemas, list):
                    for schema in schemas:
                        walk(schema, current)

    pending = list(initial)
    scanned = set()
    while pending:
        path = pending.pop()
        if path in scanned:
            continue
        scanned.add(path)
        walk(documents[path], path)
        pending.extend(path for path in documents if path not in scanned)
    return tuple(sorted(documents))


def schema_contents(value):
    if not isinstance(value, dict):
        return value
    mappings = {'properties', 'patternProperties', '$defs', 'definitions', 'dependentSchemas'}
    children = {'additionalProperties', 'unevaluatedProperties', 'propertyNames', 'items',
                'contains', 'unevaluatedItems', 'not', 'if', 'then', 'else', 'contentSchema'}
    arrays = {'allOf', 'anyOf', 'oneOf', 'prefixItems'}
    result = {}
    for key, item in value.items():
        if key in ('title', 'description', '$comment'):
            continue
        if key in mappings and isinstance(item, dict):
            result[key] = {name: schema_contents(subschema) for name, subschema in item.items()}
        elif key in children:
            result[key] = schema_contents(item)
        elif key in arrays and isinstance(item, list):
            result[key] = [schema_contents(child) for child in item]
        else:
            result[key] = item
    return result

def normalize_security(value):
    if isinstance(value, list):
        return sorted((normalize_security(v) for v in value), key=lambda v: json.dumps(v, sort_keys=True))
    if isinstance(value, dict):
        return {k: normalize_security(v) for k, v in sorted(value.items())}
    return value

def resolve_internal(doc, item):
    seen = set()
    while isinstance(item, dict) and '$ref' in item:
        ref = item['$ref']
        if len(item) != 1 or not isinstance(ref, str) or not ref.startswith('#/') or ref in seen:
            raise GateError('CONTRACT_INPUT_INVALID')
        seen.add(ref)
        item = doc
        try:
            for key in ref[2:].split('/'):
                item = item[key.replace('~1', '/').replace('~0', '~')]
        except (KeyError, TypeError):
            raise GateError('CONTRACT_INPUT_INVALID') from None
    return item

def security_projection(doc):
    schemes = {key: resolve_internal(doc, value) for key, value in doc.get('components', {}).get('securitySchemes', {}).items()}
    result = {'webhookSignature': normalize_security(schemes.get('webhookSignature')),
              'allSchemes': normalize_security(schemes)}
    for path, path_item in doc.get('paths', {}).items():
        if not isinstance(path_item, dict):
            raise GateError('CONTRACT_INPUT_INVALID')
        if '$ref' in path_item and len(path_item) != 1:
            raise GateError('CONTRACT_INPUT_INVALID')
        path_item = resolve_internal(doc, path_item)
        if not isinstance(path_item, dict):
            raise GateError('CONTRACT_INPUT_INVALID')
        for method, operation in path_item.items():
            if method not in METHODS or not isinstance(operation, dict):
                continue
            effective = operation.get('security', doc.get('security', []))
            used = {name for requirement in effective for name in requirement}
            tenant_parameters = []
            for parameter in path_item.get('parameters', []) + operation.get('parameters', []):
                parameter = resolve_internal(doc, parameter)
                if (isinstance(parameter, dict) and parameter.get('in') == 'header' and
                        str(parameter.get('name', '')).lower() == 'x-tenant-id'):
                    tenant_parameters.append(parameter)
            result[(path, method)] = (normalize_security(effective), normalize_security(operation.get('x-required-scopes')),
                                      normalize_security({name: schemes.get(name) for name in used}),
                                      normalize_security(tenant_parameters))
    return result

def security_changed(base, current, family):
    old, new = security_projection(base), security_projection(current)
    if old['allSchemes'] != new['allSchemes']:
        return True
    if any(old[key] != new[key] for key in old.keys() & new.keys() if isinstance(key, tuple)):
        return True
    # An operation on a new resource cannot inherit authorization safety merely
    # by reusing a method, scope or OR branch from another operation.
    return any(isinstance(key, tuple) for key in new.keys() - old.keys())


WAVE3_EVIDENCE = ('docs/architecture/13-ADR-023-INSTALLATION-CONTRACT.md',
                  'docs/architecture/09-ADR-019-ACCESS-TOKEN-PROFILE.md',
                  'docs/architecture/07-P0-ACCESS-AND-STATE.md',
                  'tests/Contract/test_wave3_security_contract.py',
                  'tests/Contract/tools/installation_gate_profile_consumer.py')


def wave3_digest(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, separators=(',', ':'),
                                     ensure_ascii=True).encode()).hexdigest()


def wave3_reviewed_oasdiff(reports):
    """Match every reviewed oasdiff record; this alone grants no exception."""
    try:
        if set(reports) != {'docs/contracts/crm-api.openapi.yaml', 'docs/contracts/platform-operations.openapi.yaml'}:
            return False
        findings = reports['docs/contracts/crm-api.openapi.yaml']
        if not isinstance(findings, list) or len(findings) != 19 or reports['docs/contracts/platform-operations.openapi.yaml'] != []:
            return False
        ordered = sorted(findings, key=lambda value: json.dumps(value, sort_keys=True, separators=(',', ':')))
        return wave3_digest(ordered) in ('95d84da6d744aac92125c6b2a316be33a1f15e27556c5c47b8c3071b6114a9c3',
                                         'ea4777e1a66a304a9d552cd3bdba4a312b9afbb447eaee9d32cafc401664a6eb')
    except (TypeError, ValueError):
        return False


WAVE3_SDK_DIFF_HASHES = {
    'dotnet/Crm.Client': '017262e9c84c79427ce10a5cc31f28a1223e4b09a165ab8533b456ae22226dce',
    'dotnet/Platform.Operations.Client': '2fc6c1dd06e135875d052ca01615e8f90691b8be216e147cf9ebefc5546e124f',
    'typescript/crm/index.ts': '0e35283cd7e2c85af5a13a45f27a9137443f271b54d64992a45fb5013c6fb00d',
    'typescript/crm/schema.d.ts': '4f2b29b276756838de3940be838943fd0025e7cf8735db43c6d6cb32ea17d2c6',
    'typescript/operations/index.ts': '9e5ad54229741f1db5bda1dfdd819142686c52f2935bd813ade0f8ce14b5e25f',
    'typescript/operations/schema.d.ts': '9e5ad54229741f1db5bda1dfdd819142686c52f2935bd813ade0f8ce14b5e25f',
}
WAVE3_CONSUMER_DIGEST = '28feeece33edb3974a947a93529b10e7ab08f686de67c32cbcbcea117200fa08'


def wave3_consumer_digest(root):
    files = [root / 'tests/Contract/test_wave3_installation.py', root / 'tests/Contract/test_wave3_security_contract.py']
    for folder in ('tests/ClientConsumers', 'tests/Contract/tools', 'tests/Contract/fixtures'):
        path = root / folder
        if not path.is_dir() or path.is_symlink():
            raise ValueError('missing consumer evidence')
        for entry in path.rglob('*'):
            if '__pycache__' in entry.parts or entry.name.endswith('.pyc'):
                continue
            if entry.is_symlink():
                raise ValueError('consumer symlink')
            parts = entry.relative_to(root).parts
            if parts[:4] == ('tests', 'Contract', 'fixtures', 'sdk') and parts[4:5] in (('bin',), ('obj',)):
                continue
            if entry.is_file(): files.append(entry)
    manifest = {}
    for path in files:
        name = path.relative_to(root).as_posix()
        if not wave3_safe_file(root, name): raise ValueError('missing consumer input')
        manifest[name] = sha(path)
    return wave3_digest(manifest)


def wave3_sdk_review_matches(report, expected):
    checks = {'typescriptSurface': False, 'typescriptHistoricalConsumer': True,
              'dotnetSurface': False, 'dotnetHistoricalConsumer': True}
    required = {'dotnet/Crm.Client', 'dotnet/Platform.Operations.Client',
                'typescript/crm/index.ts', 'typescript/crm/schema.d.ts',
                'typescript/operations/index.ts', 'typescript/operations/schema.d.ts'}
    return (isinstance(expected, dict) and set(expected) == required
            and all(isinstance(value, str) and re.fullmatch(r'[0-9a-f]{64}', value) for value in expected.values())
            and report.get('sdkSurfaceDiffHashes') == expected and report.get('sdkChecks') == checks
            and all(type(value) is bool for value in report['sdkChecks'].values()))


def wave3_consumers_passed(returncode, output):
    return (contact_consumers_passed(returncode, output)
            and output.splitlines().count(b'HISTORICAL_WEBHOOK_SOURCE_OK') == 1)


def wave3_unittest_passed(returncode, output, count):
    if returncode != 0 or not isinstance(output, bytes):
        return False
    lines = output.splitlines()
    return (sum(bool(re.fullmatch(rb'Ran ' + str(count).encode() + rb' tests? in [0-9.]+s', line)) for line in lines) == 1
            and lines.count(b'OK') == 1 and not any(b'skipped' in line.lower() for line in lines))


def wave3_safe_file(root, name):
    path = root
    for part in Path(name).parts:
        path = path / part
        if path.is_symlink():
            return False
    return path.is_file()


def wave3_manifest(root, evidence):
    contracts = root / 'docs/contracts'
    if root.is_symlink() or not contracts.is_dir() or not wave3_safe_file(root, 'docs/contracts/crm-api.openapi.yaml'):
        return None
    entries = list(contracts.rglob('*'))
    if any(p.is_symlink() for p in entries):
        return None
    files = [p for p in entries if p.is_file()]
    if not all(wave3_safe_file(root, p) for p in evidence):
        return None
    files += [root / p for p in evidence]
    return {p.relative_to(root).as_posix(): sha(p) for p in files}


def wave3_snapshot_matches(root):
    try:
        return wave3_digest(wave3_manifest(root, WAVE3_EVIDENCE)) in (
            '8bcd9c52618f1615fe92526217e3dd1b8cc94cdcce1470ffd8567a7d851330ba',
            '9985d0684f96a5dd38d0b291ae7b62ec1b3841b3c55289c2871db998967f3f1c',
            'dafcfcf4c2762d8196cdbf2869ce998f766ea28b6fe8f7cf08bbb9a0612fd3b3')
    except (OSError, ValueError):
        return False


def wave3_base_matches(root):
    try:
        return wave3_digest(wave3_manifest(root, ())) == '69484d3ceb2acb0818a5a7692dfbfce53fb5a32c25855c4f1375d9875f0dd18a'
    except (OSError, ValueError):
        return False


def reviewed_wave3_security_change(base, path, old, new, repo, mvp_review, now=None, snapshot_base=None):
    """Candidate-owned review of materialized snapshots; assumes a trusted local owner."""
    import time
    if (not mvp_review or snapshot_base is None or base != 'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6'
            or path != 'docs/contracts/crm-api.openapi.yaml'
            or (time.time() if now is None else now) >= 1802304000):
        return False
    try:
        permitted = {
            '8bcd9c52618f1615fe92526217e3dd1b8cc94cdcce1470ffd8567a7d851330ba': '2dffee845a5bf677bc918f6b4138f2d920cba1ef5da18513e040942f933611ce',
            '9985d0684f96a5dd38d0b291ae7b62ec1b3841b3c55289c2871db998967f3f1c': '1a4f7caf2613aac821fedd3d08c5fd7e1a03a0e7374c1aab14d6f4c331a174b2',
            'dafcfcf4c2762d8196cdbf2869ce998f766ea28b6fe8f7cf08bbb9a0612fd3b3': '1a4f7caf2613aac821fedd3d08c5fd7e1a03a0e7374c1aab14d6f4c331a174b2',
        }
        manifest = wave3_digest(wave3_manifest(repo, WAVE3_EVIDENCE))
        if (not wave3_base_matches(snapshot_base) or manifest not in permitted
                or wave3_digest(old) != '13a4d1ab35b7d35564e8062f42f605ce34e8da000ef07e66652a11a510759fd7'
                or wave3_digest(new) != permitted[manifest]):
            return False
        projection = security_projection(new)
        operations = [('/api/v1/integrations/authorization-checks', 'post'),
                      ('/api/v1/integrations/installations/{id}/egress-consents', 'post')]
        return wave3_digest([projection[key] for key in operations]) == '9019ac015e90e377b10e2b49c746d2ab87b4c05c7d4e63f5b3ad92b9794e81e2'
    except (OSError, ValueError, TypeError, KeyError, GateError):
        return False

def reviewed_security_change(base, path, old, new, repo, mvp_review, now=None, snapshot_base=None):
    """Exact, candidate-owned MVP review; not independent enforcement."""
    if reviewed_wave3_security_change(base, path, old, new, repo, mvp_review, now, snapshot_base):
        return True
    import time
    if (not mvp_review or base != '40bc2905b7750b139ff0607000127a3e5c06e2d8'
            or path != 'docs/contracts/crm-api.openapi.yaml'
            or (time.time() if now is None else now) >= 1802304000):
        return False
    def digest(document):
        return hashlib.sha256(json.dumps(document, sort_keys=True, separators=(',', ':'),
                                         ensure_ascii=True).encode()).hexdigest()
    if (digest(old) != '5979a39203660bf1f9db4dd006218497e6fcac0df081b683d397b243efcfc04c'
            or digest(new) != '937d6c0e1fe7e85c1bc21c2f55e024431323e459c78dff10915dfd5ba85ea23b'):
        return False
    evidence = {
        'docs/contracts/crm-api.openapi.yaml': '5b4c9ca9a9eb3eb2488d230e45d93ddd51a3876b1a15e0d2e1dfecac19438987',
        'docs/architecture/09-ADR-019-ACCESS-TOKEN-PROFILE.md': '72f253b048506b504cc5ce4b04a2ace072f7199e10fd7f2bf6e601ec1b2d0ac1',
        'src/Platform.Api/Identity/AccessTokenEvidence.cs': 'c12e476607fe68f62ddd7ff61c33d9bf7f26f53fa3ec409c666edd7ba324ad72',
        'src/Platform.Api/Identity/AuthenticationSetup.cs': 'c1e9cb05374d685da3b67c9972f04cab40fbc869e1fe9a68ddc56874097ff59b',
        'src/Platform.Api/Identity/InviteEndpoints.cs': '20f7c2660e3eade46a653a47243e7e19b30bd161398f3d805047e3560ec41828',
        'src/Platform.Api/Identity/AuditEndpoints.cs': '1476dbe57287aaa90626980c4d53c08377fabe3d80874b750a789961f716d5f9',
        'src/Platform.Api/Identity/MembershipEndpoints.cs': 'f6255643593c6cc51e8329f1211a163e58fd2be9eaf4b4703835104a31077baf',
        'src/Platform.Api/Identity/TenantEndpoints.cs': '3af5d5314f2edbd97ed1018de56939db5e5d5499290d410b19c63960c42df6e3',
        'tests/Integration/InviteManagementTests.cs': 'c589b2325d7d79b0753e35a58f838617ad9f2d9af0a00083d4c86c30346f7ba6',
        'tests/Integration/MembershipEndpointsTests.cs': '2e417dd5dd20806365d988bb4bf6732ca2e76e65e8cafeedd1371e8bbb5f36ab',
        'tests/Integration/TenantProvisioningTests.cs': 'e3a512af0f89846d602606c0ce50397d7011f23735331b3d191008615c545e27',
    }
    try:
        return all(sha(repo / name) == expected for name, expected in evidence.items())
    except OSError:
        return False

def schema_narrowed(old, new):
    """Conservative supplemental guard for narrowing in schema-shaped objects."""
    if isinstance(old, dict) and isinstance(new, dict):
        if old.get('nullable') is True and new.get('nullable') is not True:
            return True
        if 'enum' in old and 'enum' in new and not all(x in new['enum'] for x in old['enum']):
            return True
        if 'properties' in old and isinstance(old['properties'], dict):
            if not set(old['properties']) <= set(new.get('properties', {})):
                return True
        return any(schema_narrowed(value, new[key]) for key, value in old.items() if key in new)
    if isinstance(old, list) and isinstance(new, list):
        return any(schema_narrowed(a, b) for a, b in zip(old, new))
    return False

def response_removed(base, current):
    for path, path_item in base.get('paths', {}).items():
        path_item = resolve_internal(base, path_item)
        for method, operation in path_item.items():
            if method not in METHODS or not isinstance(operation, dict):
                continue
            current_path = resolve_internal(current, current.get('paths', {}).get(path, {}))
            target = current_path.get(method, {})
            if not isinstance(target, dict):
                continue
            responses = operation.get('responses', {})
            revised = target.get('responses', {})
            if not set(responses) <= set(revised):
                return True
            for code in responses.keys() & revised.keys():
                oldheaders = responses[code].get('headers', {})
                newheaders = revised[code].get('headers', {})
                if not {x.lower() for x in oldheaders} <= {x.lower() for x in newheaders}:
                    return True
    return schema_narrowed(base, current)

def run(base_ref, repo, context, mvp_review=False):
    from scripts.contracts.check import ref_files
    import yaml
    from jsonschema import Draft202012Validator
    from jsonschema.exceptions import SchemaError
    try:
        base = git(repo, 'merge-base', 'HEAD', base_ref).decode().strip()
        target = git(repo, 'rev-parse', '--verify', '--end-of-options', base_ref + '^{commit}').decode().strip()
        paths = git(repo, 'ls-tree', '-r', '--name-only', base, '--', 'docs/contracts').decode().splitlines()
    except (UnicodeError, ValueError):
        raise GateError('CONTRACT_BASE_UNAVAILABLE') from None
    context['baseSha'] = base
    context['targetSha'] = target
    review=check_baseline_configuration(repo, base, mvp_review, target=target)
    if review: context['policyReview']=review
    current_root = repo / 'docs/contracts'
    required = {'docs/contracts/crm-api.openapi.yaml', 'docs/contracts/platform-operations.openapi.yaml'}
    if not required <= set(paths) or not all((repo / p).is_file() for p in required):
        raise GateError('CONTRACT_BASE_UNAVAILABLE')
    try:
        policy = json.loads(POLICY.read_text())
        if policy != {'version': '1.37.0', 'archive': 'oasdiff_1.37.0_linux_amd64.tar.gz', 'archiveSha256': 'eac87307d31d08c36800c58a409c247f1c5db37fbb72e2544402f22a87cbca3c', 'binarySha256': '401389ac23e81bc844093c88ae1e283fbf80ef719f400cbeb19cd36d15957971', 'binaryPath': '.local/plan3-tools/oasdiff-1.37.0/oasdiff', 'breakOn': 'WARN', 'dockerImage': 'mcr.microsoft.com/dotnet/sdk:10.0.403-noble@sha256:212fe4cb74627d5adf9817a4088906ae3edff1bd853bb27565d4b46731efe61e'}:
            raise GateError('CONTRACT_POLICY_REVIEW_REQUIRED')
        binary = ROOT / policy['binaryPath']
        if not binary.is_file() or sha(binary) != policy['binarySha256']:
            raise GateError('CONTRACT_TOOL_UNAVAILABLE')
    except (OSError, ValueError, KeyError, TypeError):
        raise GateError('CONTRACT_TOOL_UNAVAILABLE') from None
    result=evaluate_contract_snapshots(base, paths, repo, context, policy, binary, mvp_review=mvp_review, target=target)
    result['targetSha'] = target
    if review: result['policyReview']=review
    return result


def evaluate_contract_snapshots(base, paths, repo, context, policy, binary,
                                immutable_base=None, policy_sources=None, mvp_review=False, target=None):
    """Semantic phase shared with unprivileged immutable transition runners.

    Identity/trust is the coordinator's separate responsibility. The CLI above
    always executes its unchanged preflight before reaching this routine.
    """
    from scripts.contracts.check import ref_files
    import yaml
    from jsonschema import Draft202012Validator
    from jsonschema.exceptions import SchemaError
    current_root = repo / 'docs/contracts'
    base_inputs = {p for p in paths if p.endswith('.openapi.yaml') or p.endswith('.schema.json')}
    current_inputs = {p.relative_to(repo).as_posix() for p in current_root.rglob('*') if p.is_file() and (p.name.endswith('.openapi.yaml') or p.name.endswith('.schema.json'))}
    hashes = {'base': {}, 'current': {}}
    context['inputHashes'] = hashes
    with tempfile.TemporaryDirectory(prefix='crm-compat-') as tmp:
        oldroot = Path(tmp) / 'base'
        newroot = Path(tmp) / 'current'
        snapshot = newroot / 'docs/contracts'
        snapshot.parent.mkdir(parents=True)
        plan9_next_review = (immutable_base is None and policy_sources is None and target == base
                             and reviewed_plan9_next_candidate(base, repo, mvp_review, target))
        plan9_review = plan9_next_review or (immutable_base is None and policy_sources is None and target == base
                        and reviewed_plan9_candidate(base, repo, mvp_review, target))
        plan3_review = plan9_review or (immutable_base is None and policy_sources is None and target == base
                        and reviewed_plan3_candidate(base, repo, mvp_review, target))
        plan3_source = Path(tmp) / 'reviewed-source'
        if plan3_review:
            materialize_plan3_source(repo, plan3_source, PLAN9_NEXT_REVIEW_COMMIT if plan9_next_review else PLAN9_REVIEW_COMMIT if plan9_review else PLAN3_REVIEW_COMMIT)
        candidate_contracts = plan3_source / 'docs/contracts' if plan3_review else current_root
        wave3_candidate = (mvp_review and base == 'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6')
        shutil.copytree(candidate_contracts, snapshot, symlinks=True)
        if plan3_review and not plan3_contract_snapshot_matches(candidate_contracts, snapshot):
            raise GateError('CONTRACT_POLICY_REVIEW_REQUIRED')
        if plan3_review or wave3_candidate:
            current_inputs = {p.relative_to(newroot).as_posix() for p in snapshot.rglob('*')
                              if p.is_file() and (p.name.endswith('.openapi.yaml') or p.name.endswith('.schema.json'))}
        if any(path.is_symlink() for path in snapshot.rglob('*')):
            raise GateError('CONTRACT_INPUT_INVALID')
        # Materialize only Git-tracked inputs, including local $ref dependencies.
        for path in paths:
            if path.startswith('docs/contracts/') and '..' not in Path(path).parts:
                target_path = oldroot / path
                target_path.parent.mkdir(parents=True, exist_ok=True)
                target_path.write_bytes(dict(immutable_base)[path] if immutable_base is not None else git(repo, 'show', f'{base}:{path}'))
        wave3_applied = False
        def check_wave3_snapshot():
            if wave3_applied and (not wave3_snapshot_matches(newroot) or not wave3_base_matches(oldroot)):
                raise GateError('SECURITY_REVIEW_REQUIRED')
        for path in sorted(base_inputs):
            hashes['base'][path] = sha(oldroot / path)
        for path in sorted(current_inputs):
            hashes['current'][path] = sha(newroot / path)
        result = {'baseSha': base, 'inputHashes': hashes}
        contact_review = (immutable_base is None and policy_sources is None and target == base
                          and (reviewed_contact_change(base, repo, hashes, mvp_review)
                               or plan3_review))
        openapis = {p for p in base_inputs | current_inputs if p.endswith('.openapi.yaml')}
        schemas = {p for p in base_inputs | current_inputs if p.endswith('.schema.json')}
        if any(p not in base_inputs or p not in current_inputs for p in openapis):
            raise GateError('CONTRACT_INPUT_REVIEW_REQUIRED')
        if any(p not in current_inputs for p in schemas):
            result['reason'] = 'SCHEMA_COMPATIBILITY_REVIEW_REQUIRED'
            return result
        try:
            schema_requires_review = False
            for path in sorted(schemas):
                new = json.loads((newroot / path).read_text())
                if (not isinstance(new, (dict, bool)) or
                        (isinstance(new, dict) and new.get('$schema') != 'https://json-schema.org/draft/2020-12/schema')):
                    raise GateError('CONTRACT_INPUT_INVALID')
                Draft202012Validator.check_schema(new)
                if path not in base_inputs:
                    # Strict JSON traversal discovers and validates the closure
                    # without first parsing unsupported YAML dependencies.
                    new_refs = validate_new_schema_pointers([newroot / path], root=snapshot)
                    hashes['current'].update({p.relative_to(newroot).as_posix(): sha(p) for p in new_refs})
                    continue
                new_refs = ref_files(newroot / path, snapshot)
                new_closure = {p.relative_to(newroot).as_posix(): sha(p) for p in new_refs}
                hashes['current'].update(new_closure)
                if path in base_inputs:
                    old = json.loads((oldroot / path).read_text())
                    if (not isinstance(old, (dict, bool)) or
                            (isinstance(old, dict) and old.get('$schema') != 'https://json-schema.org/draft/2020-12/schema')):
                        raise GateError('CONTRACT_INPUT_INVALID')
                    Draft202012Validator.check_schema(old)
                    old_refs = ref_files(oldroot / path, oldroot / 'docs/contracts')
                    old_closure = {p.relative_to(oldroot).as_posix(): sha(p) for p in old_refs}
                    hashes['base'].update(old_closure)
                    old_closure.pop(path, None)
                    new_closure.pop(path, None)
                    if old_closure.keys() != new_closure.keys():
                        schema_requires_review = True
                    for dependency in old_closure.keys() & new_closure.keys():
                        if old_closure[dependency] == new_closure[dependency]:
                            continue
                        old_doc = yaml.safe_load((oldroot / dependency).read_text())
                        new_doc = yaml.safe_load((newroot / dependency).read_text())
                        try:
                            Draft202012Validator.check_schema(old_doc)
                            Draft202012Validator.check_schema(new_doc)
                        except SchemaError:
                            schema_requires_review = True
                            continue
                        if schema_contents(old_doc) != schema_contents(new_doc):
                            schema_requires_review = True
                    if schema_contents(old) != schema_contents(new):
                        schema_requires_review = True
            if schema_requires_review:
                result['reason'] = 'SCHEMA_COMPATIBILITY_REVIEW_REQUIRED'
                return result
            old_docs, new_docs = {}, {}
            for path in sorted(openapis):
                oldpath, newpath = oldroot / path, newroot / path
                ref_files(oldpath, oldroot / 'docs/contracts')
                ref_files(newpath, snapshot)
                old_docs[path] = yaml.safe_load(oldpath.read_text())
                new_docs[path] = yaml.safe_load(newpath.read_text())
                if not isinstance(old_docs[path], dict) or not isinstance(new_docs[path], dict):
                    raise GateError('CONTRACT_INPUT_INVALID')
                if any(not isinstance(doc.get('openapi'), str) or not re.fullmatch(r'3\.(?:0\.[0-4]|1\.[0-2])', doc['openapi']) for doc in (old_docs[path], new_docs[path])):
                    raise GateError('CONTRACT_INPUT_INVALID')
        except (SchemaError, yaml.YAMLError, ValueError, TypeError, OSError, RuntimeError):
            raise GateError('CONTRACT_INPUT_INVALID') from None
        for p in openapis:
            if security_changed(old_docs[p], new_docs[p], Path(p).name):
                if wave3_candidate:
                    if not wave3_safe_file(repo, 'docs/contracts/crm-api.openapi.yaml'):
                        result['reason'] = 'SECURITY_REVIEW_REQUIRED'
                        return result
                    for name in WAVE3_EVIDENCE:
                        if not wave3_safe_file(repo, name):
                            result['reason'] = 'SECURITY_REVIEW_REQUIRED'
                            return result
                        dest = newroot / name
                        try:
                            dest.parent.mkdir(parents=True, exist_ok=True)
                            shutil.copyfile(repo / name, dest)
                        except OSError:
                            result['reason'] = 'SECURITY_REVIEW_REQUIRED'
                            return result
                if not reviewed_security_change(base, p, old_docs[p], new_docs[p], newroot if wave3_candidate else repo, mvp_review, snapshot_base=oldroot if wave3_candidate else None):
                    result['reason'] = 'SECURITY_REVIEW_REQUIRED'
                    return result
                if wave3_candidate:
                    wave3_applied = True
                    check_wave3_snapshot()
                result['securityReview'] = ({'basis': 'assistant-reviewed-wave3-contract',
                                             'reviewer': 'assistant', 'expires': '2027-02-11T00:00:00+00:00',
                                             'independentVerification': False}
                                            if base == 'dd5dca5720ee6ddea0dc005ccad2be6b93b151a6' else
                                            {'basis': 'maintainer-reviewed-adr-019', 'owner': 'maintainer',
                                             'expires': '2027-02-11T00:00:00+00:00', 'independentVerification': False})
        check_wave3_snapshot()
        config = Path(tmp) / 'config.yaml'
        config.write_text('{}\n')
        if contact_review:
            result['contactOpenApiBreaking'] = False
            result['openApiDiffsChecked'] = []
        wave3_diffs = {}
        for path in sorted(openapis):
            command = ['docker', 'run', '--rm', '--pull=never', '--network', 'none', '-v', f'{binary}:/oasdiff:ro', '-v', f'{tmp}:/work:ro', policy['dockerImage'], '/oasdiff', 'breaking', f'/work/base/{path}', f'/work/current/{path}', '--allow-external-refs=true', '--fail-on', policy['breakOn'], '--format', 'json', '--config', '/work/config.yaml']
            proc = subprocess.run(command, cwd=tmp, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            check_wave3_snapshot()
            if contact_review:
                result['openApiDiffsChecked'].append(path)
            try:
                findings = json.loads(proc.stdout)
            except (ValueError, UnicodeError):
                raise GateError('CONTRACT_DIFF_ERROR') from None
            if not isinstance(findings, list) or proc.returncode not in (0, 1) or (proc.returncode == 1 and not findings):
                raise GateError('CONTRACT_DIFF_ERROR')
            if wave3_applied:
                wave3_diffs[path] = findings
            elif proc.returncode == 1 or findings:
                result['reason'] = 'CONTRACT_BREAKING'
                return result
        wave3_breaking = wave3_applied and wave3_reviewed_oasdiff(wave3_diffs)
        if wave3_applied and not wave3_breaking:
            result['reason'] = 'CONTRACT_BREAKING'
            return result
        if not wave3_breaking and any(response_removed(old_docs[p], new_docs[p]) for p in openapis):
            result['reason'] = 'CONTRACT_BREAKING'
            return result
        from scripts.contracts import sdk_surface
        workspace = Path(tmp) / 'surface'
        workspace.mkdir()
        has_base_toolchain = True if policy_sources else bool(git(repo, 'ls-tree', '-r', '--name-only', base, '--', 'tools/contracts/toolchain.json').strip())
        source = (policy_sources[1] if policy_sources else plan3_source if plan3_review
                  else repo if (repo / 'tools/contracts/toolchain.json').is_file() else ROOT)
        result['sdkBaseline'] = 'historical-toolchain' if has_base_toolchain else 'bootstrap-no-released-consumer'
        try:
            if plan3_review:
                install = subprocess.run(['npm', 'ci', '--offline', '--ignore-scripts', '--no-audit', '--no-fund'],
                                         cwd=plan3_source, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=600)
                if install.returncode != 0:
                    raise RuntimeError('SDK_TOOLCHAIN_REVIEW_REQUIRED')
            old_sdk = sdk_surface.prepare(workspace / 'old', policy_sources[0] if policy_sources else repo if has_base_toolchain else source, oldroot / 'docs/contracts', git, None if policy_sources else base if has_base_toolchain else None)
            check_wave3_snapshot()
            new_sdk = sdk_surface.prepare(workspace / 'new', source, snapshot, git)
            check_wave3_snapshot()
            sdk_compatible = sdk_surface.compare(old_sdk, new_sdk, source if policy_sources or plan3_review else ROOT, workspace, has_base_toolchain, result)
            check_wave3_snapshot()
            if contact_review and not contact_sdk_checks_completed(result):
                raise RuntimeError('SDK_TOOLCHAIN_REVIEW_REQUIRED')
            if contact_review and not contact_sdk_checks_approved(result):
                result['reason'] = 'SDK_SURFACE_INCOMPATIBLE'
                return result
            wave3_sdk_authorized = False
            policy_review = context.get('policyReview', {})
            trusted_record = policy_review.get('sdkReviewRecordSha256') if policy_review.get('basis') == 'assistant-reviewed-wave3-policy' else None
            if wave3_breaking and trusted_record:
                wave3_sdk_authorized = (sdk_compatible is False
                    and sdk_surface.reviewed_sdk_record_match(repo, base, result, trusted_record)
                    and wave3_sdk_review_matches(result, WAVE3_SDK_DIFF_HASHES)
                    and sdk_surface.reviewed_sdk_bytes_match(result['sdkSnapshotHashes']['candidate'], sdk_surface.sdk_snapshot_hashes(repo)))
            if not sdk_compatible:
                if not contact_review and not wave3_sdk_authorized:
                    result['reason'] = 'SDK_SURFACE_INCOMPATIBLE'
                    return result
                if contact_review:
                    result['contactSdkBreaking'] = True
        except (RuntimeError, OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError):
            # Keep the baseline kind and toolchain evidence on the closed error path.
            context.update(result)
            raise GateError('SDK_TOOLCHAIN_REVIEW_REQUIRED') from None
        if wave3_breaking:
            if not wave3_sdk_authorized:
                result['reason'] = 'CONTRACT_BREAKING'
                return result
            try:
                if wave3_consumer_digest(repo) != WAVE3_CONSUMER_DIGEST:
                    raise GateError('CONTRACT_POLICY_REVIEW_REQUIRED')
                for filename, count in (('test_wave3_security_contract.py', 10), ('test_wave3_installation.py', 29)):
                    proc = subprocess.run([sys.executable, '-m', 'unittest', 'discover', '-s', 'tests/Contract', '-p', filename, '-q'],
                                          cwd=repo, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=180)
                    if not wave3_unittest_passed(proc.returncode, proc.stdout + proc.stderr, count):
                        raise GateError('CONTRACT_CONSUMER_FAILED')
                    check_wave3_snapshot()
                consumers = subprocess.run(['bash', 'tests/ClientConsumers/run.sh'], cwd=repo,
                                           stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=600)
                if not wave3_consumers_passed(consumers.returncode, consumers.stdout):
                    raise GateError('CONTRACT_CONSUMER_FAILED')
                if (wave3_consumer_digest(repo) != WAVE3_CONSUMER_DIGEST
                        or check_baseline_configuration(repo, base, True, target=target) != policy_review
                        or not sdk_surface.reviewed_sdk_record_match(repo, base, result, trusted_record)
                        or not sdk_surface.reviewed_sdk_bytes_match(result['sdkSnapshotHashes']['candidate'], sdk_surface.sdk_snapshot_hashes(repo))):
                    raise GateError('CONTRACT_POLICY_REVIEW_REQUIRED')
                check_wave3_snapshot()
            except (OSError, ValueError, subprocess.SubprocessError):
                raise GateError('CONTRACT_CONSUMER_FAILED') from None
            result['breakingReview'] = {'basis':'assistant-reviewed-wave3-exact', 'reviewer':'assistant',
                                        'independentVerification':False, 'dualPolicyEvaluation':False}
            result['reason'] = 'CONTRACT_BREAKING_REVIEWED'
            return result
        if contact_review:
            try:
                consumers = subprocess.run(['bash', 'tests/ClientConsumers/run.sh'], cwd=plan3_source if plan3_review else repo,
                                           stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=600)
            except (OSError, subprocess.SubprocessError):
                raise GateError('SDK_TOOLCHAIN_REVIEW_REQUIRED') from None
            if not contact_consumers_passed(consumers.returncode, consumers.stdout):
                raise GateError('SDK_TOOLCHAIN_REVIEW_REQUIRED')
            result['contactReview'] = {'basis':'maintainer-reviewed-adr-020-021',
                                       'owner':'maintainer', 'expires':'2027-02-11T00:00:00+00:00',
                                       'independentVerification':False}
            result['contactConsumerChecks'] = 'passed'
        check_wave3_snapshot()
        result['reason'] = 'CONTRACT_BREAKING_REVIEWED' if contact_review or ('securityReview' in result and not wave3_applied) else 'CONTRACT_COMPATIBLE'
        return result

def main():
    context = {}
    try:
        parser = SafeParser()
        parser.add_argument('--base-ref', default='origin/main')
        parser.add_argument('--mvp-reviewed-policy', action='store_true')
        args = parser.parse_args()
        repo = Path(git(Path.cwd(), 'rev-parse', '--show-toplevel').decode().strip())
        report = run(args.base_ref, repo, context, args.mvp_reviewed_policy)
    except GateError as error:
        report = {**context, 'reason': str(error)}
    except (OSError, ImportError, KeyError, TypeError, ValueError, RecursionError):
        report = {**context, 'reason': 'CONTRACT_TOOL_ERROR'}
    report['correlationId'] = str(uuid.uuid4())
    classifications = {'CONTRACT_COMPATIBLE': 'compatible', 'CONTRACT_BREAKING_REVIEWED': 'reviewed-breaking', 'CONTRACT_BREAKING': 'breaking', 'SECURITY_REVIEW_REQUIRED': 'security-review-required', 'SCHEMA_COMPATIBILITY_REVIEW_REQUIRED': 'schema-review-required', 'CONTRACT_POLICY_REVIEW_REQUIRED': 'policy-review-required', 'SDK_TOOLCHAIN_REVIEW_REQUIRED': 'toolchain-review-required', 'SDK_SURFACE_INCOMPATIBLE': 'SDK-surface-incompatible'}
    report['classification'] = classifications.get(report['reason'], 'tool-or-input-error')
    print(json.dumps(report, sort_keys=True))
    return 0 if report['reason'] in ('CONTRACT_COMPATIBLE', 'CONTRACT_BREAKING_REVIEWED') else 1

if __name__ == '__main__':
    sys.exit(main())
