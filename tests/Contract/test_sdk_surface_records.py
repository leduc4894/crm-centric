"""Reject incomplete or self-contradictory SDK scanner records."""
import copy
import unittest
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

    def test_dotnet_records_are_complete_sorted_unique_and_consistent(self):
        value = {'compatible':False, 'removed':['method:A'], 'added':['method:B']}
        self.assertEqual(value, sdk_surface.validate_dotnet_report(value))
        for changed in ({'compatible':False}, value | {'compatible':True},
                        value | {'removed':['b','a']}, value | {'added':['x','x']},
                        value | {'removed':['x'],'added':['x']}):
            with self.subTest(changed=changed), self.assertRaises(ValueError):
                sdk_surface.validate_dotnet_report(changed)
