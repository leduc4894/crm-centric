"""A source proof is not an authorization or a scanner verdict."""
from dataclasses import replace
import hashlib
import json
import unittest
from scripts.ci.finding_adjudication import finding_id
from scripts.ci.history_metadata_proof import ProofContext, ProofTarget, verify_provenance


def blob(data):
    return hashlib.sha1(b'blob '+str(len(data)).encode()+b'\0'+data).hexdigest()


class Reader:
    def __init__(self, commit, objects): self.commit, self.objects = commit, objects
    def in_range(self, commit, base, candidate): return commit == self.commit and base == 'a'*40 and candidate == 'b'*40
    def read_blob(self, commit, path):
        if commit != self.commit: raise ValueError()
        data = self.objects[path]
        return blob(data), data, "100644"


class HistoryMetadataProofTests(unittest.TestCase):
    def setUp(self):
        self.commit='c'*40; self.path='sdks/dotnet/Crm.Client/provenance.json'; self.contract='crm-api.openapi.yaml'
        self.contract_path='docs/contracts/'+self.contract; self.source=b'public synthetic contract\n'
        self.value=hashlib.sha256(self.source).hexdigest()
        self.document=json.dumps({'inputHashes':{self.contract:self.value}},indent=2).encode()+b'\n'
        self.line=3; self.context=ProofContext('a'*40,'b'*40,'8.30.1','d'*64,'e'*64)
        self.record={'Commit':self.commit,'File':self.path,'RuleID':'generic-api-key','StartLine':3,'EndLine':3,'StartColumn':6,'EndColumn':94,'Secret':'REDACTED','Match':self.contract+'": "REDACTED"'}
        self.reader=Reader(self.commit,{self.path:self.document,self.contract_path:self.source})
        self.target=ProofTarget(finding_id(self.record),self.commit,self.path,blob(self.document),self.contract_path,blob(self.source),self.context)
    def verify(self,record=None,target=None,context=None,reader=None,count=1):
        return verify_provenance(record or self.record,target or self.target,context or self.context,reader or self.reader,count)
    def test_matching_public_contract_metadata_has_source_proof(self):
        self.assertTrue(self.verify())
    def test_untrusted_context_identity_and_duplicate_never_prove(self):
        self.assertFalse(self.verify(count=2))
        self.assertFalse(self.verify(context=replace(self.context,candidate='f'*40)))
        self.assertFalse(self.verify(target=replace(self.target,document_blob='0'*40)))
        self.assertFalse(self.verify(record={**self.record,'Commit':'f'*40}))
    def test_changed_source_or_extra_member_stays_blocked_even_with_new_record_id(self):
        self.reader.objects[self.contract_path]=b'different source'
        self.assertFalse(self.verify())
        self.reader.objects[self.contract_path]=self.source
        line=b'    "'+self.contract.encode()+b'": "'+self.value.encode()+b'", "extra": "synthetic"\n'
        bad=b'{"inputHashes": {\n'+line+b'}}\n';self.reader.objects[self.path]=bad
        forged={**self.record,'StartLine':2,'EndLine':2};target=replace(self.target,finding_id=finding_id(forged),document_blob=blob(bad))
        self.assertFalse(self.verify(forged,target))
    def test_ambiguous_json_and_forged_redaction_stay_blocked(self):
        member=b'    "'+self.contract.encode()+b'": "'+self.value.encode()+b'"'
        bad=b'{\n  "inputHashes": {\n'+member+b',\n'+member+b'\n  }\n}\n'
        self.reader.objects[self.path]=bad
        row={**self.record,'StartLine':4,'EndLine':4};target=replace(self.target,finding_id=finding_id(row),document_blob=blob(bad))
        self.assertFalse(self.verify(row,target))
        self.reader.objects[self.path]=self.document
        forged={**self.record,'Match':'REDACTED'};target=replace(self.target,finding_id=finding_id(forged))
        self.assertFalse(self.verify(forged,target))
    def test_unicode_separator_inside_previous_json_string_is_not_a_line_break(self):
        text=json.dumps({'marker':'\u2028','inputHashes':{self.contract:self.value}},indent=2,ensure_ascii=False)+'\n'
        data=text.encode('utf-8'); self.reader.objects[self.path]=data
        row={**self.record,'StartLine':4,'EndLine':4}; target=replace(self.target,finding_id=finding_id(row),document_blob=blob(data))
        self.assertTrue(self.verify(row,target))
    def test_reader_exception_fails_closed_without_disclosing_error(self):
        class Broken(Reader):
            def read_blob(self,commit,path): raise RuntimeError('private diagnostic')
        self.assertFalse(self.verify(reader=Broken(self.commit,{})))
    def test_non_regular_git_mode_and_out_of_range_commit_are_rejected(self):
        class Symlink(Reader):
            def read_blob(self,commit,path):
                oid,data,_=super().read_blob(commit,path);return oid,data,'120000'
        class OutOfRange(Reader):
            def in_range(self,commit,base,candidate): return False
        self.assertFalse(self.verify(reader=Symlink(self.commit,self.reader.objects)))
        self.assertFalse(self.verify(reader=OutOfRange(self.commit,self.reader.objects)))
        self.assertFalse(self.verify(count=0))

    def test_nonfinite_native_record_is_not_valid_scanner_evidence(self):
        row={**self.record,'Entropy':float('nan')}
        self.assertFalse(self.verify(row,replace(self.target,finding_id=finding_id(row))))
        oversized={**self.record,'Description':'x'*65_537}
        self.assertFalse(self.verify(oversized,replace(self.target,finding_id=finding_id(oversized))))

    def test_invalid_ranges_paths_and_missing_objects_stay_blocked(self):
        for field,value in [('StartColumn',0),('EndColumn',9999),('StartLine',True),('EndLine',4)]:
            row={**self.record,field:value};self.assertFalse(self.verify(row,replace(self.target,finding_id=finding_id(row))))
        self.assertFalse(self.verify(target=replace(self.target,contract_path='docs/contracts/../other')))
        del self.reader.objects[self.contract_path]
        self.assertFalse(self.verify())
