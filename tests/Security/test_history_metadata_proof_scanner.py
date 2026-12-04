"""Pinned-scanner source proof is evidence only; it does not approve findings."""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from scripts.ci.finding_adjudication import finding_id
from scripts.ci.history_metadata_proof import ProofContext, ProofTarget, verify_provenance

ROOT = Path(__file__).resolve().parents[2]
TOOLS = Path(os.environ.get('CI_SCANNER_ROOT', ROOT / '.local/task5')).resolve()


class PinnedHistoryProofTests(unittest.TestCase):
    def test_real_git_scanner_finding_binds_public_source_and_rejects_mutation(self):
        pin=json.loads((ROOT/'tools/ci/toolchain.json').read_text())['scanners']['gitleaks']
        binary=TOOLS/'bin/gitleaks'; rules=ROOT/'tools/ci/gitleaks.toml'
        self.assertTrue(binary.is_file(),'pinned Gitleaks prerequisite missing')
        self.assertEqual(pin['executableSha256'],hashlib.sha256(binary.read_bytes()).hexdigest())
        self.assertEqual(pin['version'],subprocess.check_output([str(binary),'version'],text=True,timeout=15).strip())
        with tempfile.TemporaryDirectory(prefix='proof-scanner-') as directory:
            root=Path(directory)
            def git(*args):
                return subprocess.check_output(['git','-C',str(root),*args],stderr=subprocess.DEVNULL)
            git('init','-q','--initial-branch=master');git('config','core.autocrlf','false')
            git('config','user.name','Synthetic Test');git('config','user.email','synthetic@example.invalid')
            (root/'README').write_text('base\n');git('add','.');git('commit','-qm','base');base=git('rev-parse','HEAD').decode().strip()
            source=b'public synthetic contract\n'; contract='docs/contracts/crm-api.openapi.yaml'; document='sdks/dotnet/Crm.Client/provenance.json'
            (root/contract).parent.mkdir(parents=True);(root/contract).write_bytes(source)
            (root/document).parent.mkdir(parents=True);(root/document).write_text(json.dumps({'inputHashes':{'crm-api.openapi.yaml':hashlib.sha256(source).hexdigest()}},indent=2)+'\n')
            git('add','.');git('commit','-qm','synthetic metadata');candidate=git('rev-parse','HEAD').decode().strip()
            report=root/'scanner-report.json'
            args=[str(binary),'git',str(root),'--log-opts=--full-history --diff-merges=separate '+base+'..'+candidate,'--config',str(rules),'--no-banner','--redact=100','--ignore-gitleaks-allow','--gitleaks-ignore-path=/dev/null','--exit-code=0','--report-format=json','--report-path',str(report)]
            subprocess.run(args,cwd=root,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,check=True,timeout=45)
            rows=json.loads(report.read_text()); self.assertEqual(1,len(rows)); row=rows[0]
            class Reader:
                def in_range(self,commit,old,new):return (commit,old,new)==(candidate,base,candidate)
                def read_blob(self,commit,path):
                    parts=git('ls-tree',commit,'--',path).decode().strip().split(None,3)
                    if len(parts)!=4 or parts[1]!='blob' or parts[3]!=path:raise ValueError()
                    return parts[2],git('show',commit+':'+path),parts[0]
            reader=Reader();oid,_,_=reader.read_blob(candidate,document);coid,_,_=reader.read_blob(candidate,contract)
            context=ProofContext(base,candidate,pin['version'],hashlib.sha256(rules.read_bytes()).hexdigest(),pin['executableSha256'])
            target=ProofTarget(finding_id(row),candidate,document,oid,contract,coid,context)
            self.assertTrue(verify_provenance(row,target,context,reader,1))
            altered={**row,'EndColumn':9999}
            self.assertFalse(verify_provenance(altered,ProofTarget(finding_id(altered),candidate,document,oid,contract,coid,context),context,reader,1))

    def test_modified_crlf_and_merge_records_match_same_commit_sources(self):
        pin=json.loads((ROOT/'tools/ci/toolchain.json').read_text())['scanners']['gitleaks']
        binary=TOOLS/'bin/gitleaks'; rules=ROOT/'tools/ci/gitleaks.toml'
        self.assertTrue(binary.is_file(),'pinned Gitleaks prerequisite missing')
        self.assertEqual(pin['executableSha256'],hashlib.sha256(binary.read_bytes()).hexdigest())
        with tempfile.TemporaryDirectory(prefix='proof-merge-') as directory:
            root=Path(directory)
            def git(*args):return subprocess.check_output(['git','-C',str(root),*args],stderr=subprocess.DEVNULL)
            git('init','-q','--initial-branch=master');git('config','core.autocrlf','false')
            git('config','user.name','Synthetic Test');git('config','user.email','synthetic@example.invalid')
            contract='docs/contracts/crm-api.openapi.yaml';document='sdks/dotnet/Crm.Client/provenance.json';source=b'public synthetic contract\n'
            (root/contract).parent.mkdir(parents=True);(root/contract).write_bytes(source)
            (root/document).parent.mkdir(parents=True)
            def payload(value):return (json.dumps({'marker':'\u2028','inputHashes':{'crm-api.openapi.yaml':value}},indent=2,ensure_ascii=False)+'\n').replace('\n','\r\n').encode()
            (root/document).write_bytes(payload('0'*64));git('add','.');git('commit','-qm','base');base=git('rev-parse','HEAD').decode().strip()
            git('checkout','-qb','feature');body=payload(hashlib.sha256(source).hexdigest());(root/document).write_bytes(body);git('add','.');git('commit','-qm','feature');feature=git('rev-parse','HEAD').decode().strip()
            git('checkout','-q','master');(root/'other').write_text('independent\n');git('add','.');git('commit','-qm','main');git('merge','--no-ff','-qm','merge','feature');candidate=git('rev-parse','HEAD').decode().strip()
            self.assertEqual(body,git('show',feature+':'+document));self.assertEqual(body,git('show',candidate+':'+document))
            report=root/'scanner-report.json'
            args=[str(binary),'git',str(root),'--log-opts=--full-history --diff-merges=separate '+base+'..'+candidate,'--config',str(rules),'--no-banner','--redact=100','--ignore-gitleaks-allow','--gitleaks-ignore-path=/dev/null','--exit-code=0','--report-format=json','--report-path',str(report)]
            subprocess.run(args,cwd=root,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,check=True,timeout=45)
            rows=json.loads(report.read_text());self.assertEqual(2,len(rows));self.assertEqual({feature,candidate},{r['Commit'] for r in rows})
            class Reader:
                def in_range(self,commit,old,new):return commit in {feature,candidate} and old==base and new==candidate
                def read_blob(self,commit,path):
                    parts=git('ls-tree',commit,'--',path).decode().strip().split(None,3)
                    if len(parts)!=4 or parts[1]!='blob' or parts[3]!=path:raise ValueError()
                    return parts[2],git('show',commit+':'+path),parts[0]
            reader=Reader(); context=ProofContext(base,candidate,pin['version'],hashlib.sha256(rules.read_bytes()).hexdigest(),pin['executableSha256'])
            for row in rows:
                commit=row['Commit'];oid,_,_=reader.read_blob(commit,document);coid,_,_=reader.read_blob(commit,contract)
                target=ProofTarget(finding_id(row),commit,document,oid,contract,coid,context)
                self.assertTrue(verify_provenance(row,target,context,reader,1))
                self.assertFalse(verify_provenance(row,target,context,reader,2))
            unsafe='{"inputHashes": {\n  "crm-api.openapi.yaml": "'+hashlib.sha256(source).hexdigest()+'", "extra": "synthetic"\n}}\n'
            (root/document).write_text(unsafe);git('add','.');git('commit','-qm','synthetic adjacent member');bad_commit=git('rev-parse','HEAD').decode().strip()
            bad_report=root/'bad-report.json'
            bad_args=[str(binary),'git',str(root),'--log-opts=--full-history --diff-merges=separate '+candidate+'..'+bad_commit,'--config',str(rules),'--no-banner','--redact=100','--ignore-gitleaks-allow','--gitleaks-ignore-path=/dev/null','--exit-code=0','--report-format=json','--report-path',str(bad_report)]
            subprocess.run(bad_args,cwd=root,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,check=True,timeout=45)
            bad_rows=json.loads(bad_report.read_text());self.assertEqual(1,len(bad_rows));bad=bad_rows[0]
            class BadReader(Reader):
                def in_range(self,commit,old,new):return (commit,old,new)==(bad_commit,candidate,bad_commit)
            bad_reader=BadReader();oid,_,_=bad_reader.read_blob(bad_commit,document);coid,_,_=bad_reader.read_blob(bad_commit,contract)
            bad_context=ProofContext(candidate,bad_commit,pin['version'],hashlib.sha256(rules.read_bytes()).hexdigest(),pin['executableSha256'])
            bad_target=ProofTarget(finding_id(bad),bad_commit,document,oid,contract,coid,bad_context)
            self.assertFalse(verify_provenance(bad,bad_target,bad_context,bad_reader,1))
