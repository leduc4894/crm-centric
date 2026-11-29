"""Reject incomplete or self-contradictory SDK scanner records."""
import copy
import hashlib
import json
import unittest
import tempfile
from pathlib import Path
from scripts.contracts import sdk_surface


class SurfaceRecordTests(unittest.TestCase):
    def test_typescript_records_are_complete_consistent_and_canonical(self):
        value = {'compatible': False, 'differences': [
            {'kind':'removed','path':'operations.get','segments':['operations','get'],
             'before':{'type':'string','optional':False}}]}
        self.assertEqual(value, sdk_surface.validate_typescript_report(value))
        for changed in ({'compatible':False}, value | {'compatible':True},
                        value | {'differences':value['differences']*2},
                        value | {'differences':[{'kind':'changed','path':'x','segments':['x']}]}):
            with self.subTest(changed=changed), self.assertRaises(ValueError):
                sdk_surface.validate_typescript_report(changed)

    def test_hash_changes_for_every_record_detail_and_extra_member(self):
        value = {'compatible':False, 'removed':['method:A'], 'added':['method:B']}
        digest = sdk_surface.surface_digest(value)
        for changed in (value | {'removed':['method:X']}, value | {'added':['method:B','method:C']},
                        value | {'compatible':True}):
            self.assertNotEqual(digest, sdk_surface.surface_digest(changed))
        self.assertEqual(digest, sdk_surface.surface_digest(dict(reversed(list(value.items())))))

    def test_generated_tree_and_toolchain_bytes_bind_review(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            sdk = root / 'sdks/typescript/crm/schema.d.ts'
            sdk.parent.mkdir(parents=True)
            sdk.write_text('export type Alias = { name: string };')
            for name in ('.npmrc', '.node-version', 'global.json', 'package.json', 'package-lock.json',
                         'scripts/contracts/generate.py', 'tools/contracts/toolchain.json', 'docs/contracts/crm-api.openapi.yaml'):
                path = root / name; path.parent.mkdir(parents=True, exist_ok=True); path.write_text(name)
            expected = sdk_surface.sdk_snapshot_hashes(root)
            self.assertEqual(expected['toolchain'], sdk_surface.sdk_snapshot_hashes(root, toolchain_only=True)['toolchain'])
            sdk.unlink()
            (root / 'docs/contracts/crm-api.openapi.yaml').unlink()
            self.assertEqual(expected['toolchain'], sdk_surface.sdk_snapshot_hashes(root, toolchain_only=True)['toolchain'])
            sdk.write_text('export type Alias = { name: string };')
            (root / 'docs/contracts/crm-api.openapi.yaml').write_text('docs/contracts/crm-api.openapi.yaml')
            record = root / 'tools/contracts/wave3-sdk-policy-review.json'
            record.write_text('{"status":"draft"}')
            self.assertEqual(expected, sdk_surface.sdk_snapshot_hashes(root))
            anchor = root / 'tools/contracts/wave3-sdk-policy-anchor.json'
            anchor.write_text('{"version":1}')
            self.assertEqual(expected, sdk_surface.sdk_snapshot_hashes(root))
            from scripts.contracts import compatibility
            self.assertTrue(compatibility.is_policy(anchor.name))
            self.assertTrue(compatibility.is_policy_path(record.relative_to(root).as_posix()))
            self.assertTrue(compatibility.is_policy(record.name))
            self.assertTrue(sdk_surface.reviewed_sdk_bytes_match(expected, expected))
            # Alias display names can remain unchanged even when definitions differ.
            sdk.write_text('export type Alias = { name: number };')
            self.assertFalse(sdk_surface.reviewed_sdk_bytes_match(expected, sdk_surface.sdk_snapshot_hashes(root)))
            sdk.write_text('export type Alias = { name: string };')
            extra = root / 'sdks/typescript/crm/unreviewed.d.ts'; extra.write_text('export type Extra = string;')
            self.assertFalse(sdk_surface.reviewed_sdk_bytes_match(expected, sdk_surface.sdk_snapshot_hashes(root)))
            extra.unlink()
            dist = root / 'sdks/typescript/crm/dist'; dist.mkdir(); (dist / 'build.js').write_text('generated build')
            with self.assertRaises(ValueError): sdk_surface.sdk_snapshot_hashes(root)
            self.assertEqual(expected, sdk_surface.sdk_snapshot_hashes(root, allow_build=True))
            (dist / 'build.js').unlink(); dist.rmdir()
            link = root / 'tools/contracts/shortcut'; link.symlink_to(root / 'package.json')
            with self.assertRaises(ValueError): sdk_surface.sdk_snapshot_hashes(root)
            link.unlink()
            tool = root / 'tools/contracts/toolchain.json'; tool.write_text('modified')
            self.assertFalse(sdk_surface.reviewed_sdk_bytes_match(expected, sdk_surface.sdk_snapshot_hashes(root)))
            self.assertFalse(sdk_surface.reviewed_sdk_bytes_match(expected, {}))
            (root / 'docs/contracts/crm-api.openapi.yaml').write_text('changed base')
            self.assertFalse(sdk_surface.reviewed_sdk_bytes_match(expected, sdk_surface.sdk_snapshot_hashes(root)))
            tool.unlink()
            with self.assertRaises(ValueError): sdk_surface.sdk_snapshot_hashes(root)

    def test_review_requires_both_snapshots_and_evaluator_identity(self):
        a = {'contracts':'a'*64, 'sdk':'b'*64, 'toolchain':'c'*64}
        b = {'contracts':'d'*64, 'sdk':'e'*64, 'toolchain':'f'*64}
        expected = {'base':a, 'candidate':b, 'evaluator':'1'*64}
        actual = {'sdkSnapshotHashes':{'base':a, 'candidate':b}, 'sdkEvaluatorToolchainHash':'1'*64}
        self.assertTrue(sdk_surface.reviewed_sdk_evidence_match(expected, actual))
        for changed in ({}, actual | {'sdkEvaluatorToolchainHash':'2'*64},
                        actual | {'sdkSnapshotHashes':{'base':b, 'candidate':b}},
                        actual | {'sdkSnapshotHashes':{'base':a}}):
            self.assertFalse(sdk_surface.reviewed_sdk_evidence_match(expected, changed))
        self.assertFalse(sdk_surface.reviewed_sdk_evidence_match({}, actual))

    def test_versioned_review_record_requires_exact_authority_and_expiry(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = root / 'tools/contracts/wave3-sdk-policy-review.json'
            path.parent.mkdir(parents=True)
            a = {'contracts':'a'*64, 'sdk':'b'*64, 'toolchain':'c'*64}
            b = {'contracts':'d'*64, 'sdk':'e'*64, 'toolchain':'f'*64}
            evidence = {'base':a, 'candidate':b, 'evaluator':'1'*64}
            record = {'version':1, 'status':'assistant-reviewed', 'independentVerification':False,
                      'baseSha':'2'*40, 'expiresAt':2000, 'scope':'sdk-input-bytes', 'evidence':evidence}
            path.write_text(json.dumps(record))
            digest = hashlib.sha256(path.read_bytes()).hexdigest()
            report = {'sdkSnapshotHashes':{'base':a, 'candidate':b}, 'sdkEvaluatorToolchainHash':'1'*64}
            check = sdk_surface.reviewed_sdk_record_match
            self.assertTrue(check(root, '2'*40, report, digest, now=1000))
            self.assertFalse(check(root, '3'*40, report, digest, now=1000))
            self.assertFalse(check(root, '2'*40, report, digest, now=2000))
            self.assertFalse(check(root, '2'*40, report, None, now=1000))
            self.assertFalse(check(root, '2'*40, report | {'sdkEvaluatorToolchainHash':'4'*64}, digest, now=1000))
            for change in ({'status':'draft'}, {'independentVerification':True}, {'scope':'sdk-and-breaking'}, {'version':True}):
                altered = record | change
                path.write_text(json.dumps(altered))
                altered_digest = hashlib.sha256(path.read_bytes()).hexdigest()
                self.assertFalse(check(root, '2'*40, report, altered_digest, now=1000))
            path.write_text('{"version":1,"version":1}')
            self.assertFalse(check(root, '2'*40, report, hashlib.sha256(path.read_bytes()).hexdigest(), now=1000))
            path.write_text(json.dumps(record) + ' ')
            self.assertFalse(check(root, '2'*40, report, digest, now=1000))
            path.unlink()
            self.assertFalse(check(root, '2'*40, report, digest, now=1000))

    def test_dotnet_records_are_complete_sorted_unique_and_consistent(self):
        value = {'compatible':False, 'removed':['method:A'], 'added':['method:B']}
        self.assertEqual(value, sdk_surface.validate_dotnet_report(value))
        for changed in ({'compatible':False}, value | {'compatible':True},
                        value | {'removed':['b','a']}, value | {'added':['x','x']},
                        value | {'removed':['x'],'added':['x']}):
            with self.subTest(changed=changed), self.assertRaises(ValueError):
                sdk_surface.validate_dotnet_report(changed)
