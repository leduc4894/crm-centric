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
