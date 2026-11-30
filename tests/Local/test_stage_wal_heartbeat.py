import importlib.util
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

STAGE = Path(__file__).resolve().parents[2] / 'infra/stage'


class HeartbeatTests(unittest.TestCase):
    def setUp(self):
        spec = importlib.util.spec_from_file_location('heartbeat', STAGE / 'monitor/heartbeat.py')
        self.module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(self.module)

    def test_source_uses_completed_full_and_reports_repo_offline(self):
        with patch.object(self.module,'db',side_effect=['20|3|551','Avail\n15400000000']), \
             patch.object(self.module,'repository_sample',return_value=(False,False,0)), \
             patch.object(self.module,'job_sample',return_value=('unknown',0)):
            snapshot = self.module.collect('id', lambda:60)
        self.assertEqual((snapshot['repository'],snapshot['backup']), (False, 0))
        self.assertEqual((snapshot['wal'],snapshot['backlog']), (20,3))

    def test_real_openssl_signature_and_private_key_permissions(self):
        with tempfile.TemporaryDirectory() as tmp:
            key=Path(tmp)/'key'
            subprocess.run(['openssl','genpkey','-algorithm','ED25519','-out',str(key)],check=True)
            key.chmod(0o600)
            signed=self.module.sign({'example':1},key)
            self.assertEqual(json.loads(signed)['data'],'{"example":1}')
            key.chmod(0o644)
            with self.assertRaises(ValueError):
                self.module.sign({'example':1},key)

    def test_timestamp_follows_observation(self):
        order = []
        def read(_container, command, *args):
            order.append(command)
            return {'psql':'60|0|551','df':'Avail\n15400000000','pgbackrest':'[{"name":"crm","status":{"code":0},"backup":[]}]'}[command]
        def clock():
            order.append('clock')
            return 60.9
        with patch.object(self.module, 'db', side_effect=read), patch.object(self.module,'job_sample',return_value=('unknown',0)):
            sample=self.module.collect('id',clock)
        self.assertEqual(sample['at'],60)
        self.assertEqual(order[-1],'clock')

    def test_wrong_repository_and_failed_jobs_cannot_pass(self):
        stanza={'name':'crm','status':{'code':0},'cipher':'aes-256-cbc',
                'db':[{'id':1,'repo-key':1,'system-id':551}],
                'repo':[{'key':1,'cipher':'aes-256-cbc','status':{'code':0}}],
                'backup':[{'type':'full','error':False,'timestamp':{'stop':40},'database':{'id':1,'repo-key':1}}]}
        self.assertEqual(self.module.verified_backup(json.dumps([stanza]),551),40)
        with self.assertRaises(ValueError):
            self.module.verified_backup(json.dumps([stanza]),999)
        timer={'ActiveState':'active','UnitFileState':'enabled','LoadState':'loaded','Unit':'crm-wal@check.service'}
        service={'LoadState':'loaded','Result':'exit-code','ActiveState':'failed'}
        self.assertEqual(self.module.job_result('check',timer,service),('failed',0))
        self.assertEqual(self.module.job_result('check',dict(timer,UnitFileState='disabled'),service),('disabled',0))

    def test_pinned_config_precedes_repo_read_and_unknown_exits_fail_closed(self):
        expected={'configSha256':'a'*64,'systemId':123}
        with patch.object(self.module,'private_json',return_value=expected), patch.object(
                self.module,'db',return_value='b'*64+'  /etc/pgbackrest/pgbackrest.conf') as run:
            self.assertEqual(self.module.repository_sample('id',123),('',False,0))
            self.assertEqual(run.call_count,1)
        timer={'ActiveState':'active','UnitFileState':'enabled','LoadState':'loaded','Unit':'crm-wal@backup.service'}
        service={'LoadState':'loaded','Result':'success','ActiveState':'inactive','ExecMainExitTimestamp':'@100',
                 'ExecMainCode':'1','ExecMainStatus':'0','InvocationID':'a'*32}
        self.assertEqual(self.module.job_result('backup',timer,service),('ok',100))
        self.assertEqual(self.module.job_result('backup',timer,dict(service,ExecMainExitTimestamp='')),('unknown',0))
        self.assertEqual(self.module.job_result('backup',timer,dict(service,ExecMainStatus='1')),('unknown',0))

    def test_running_job_requires_prior_observed_success_this_boot_and_time_limit(self):
        from time import time
        start=int(time())-2
        boot=Path('/proc/sys/kernel/random/boot_id').read_text().strip()
        current={'ExecMainStartTimestamp':'@'+str(start)}
        for marker, expected in [
            ({'boot':boot,'at':start-1},('running',start-1)),
            ({'boot':'previous-boot','at':start-1},('unknown',0)),
            ({'boot':boot,'at':start+1},('unknown',0)),
        ]:
            with patch.object(self.module,'private_json',return_value=marker):
                self.assertEqual(self.module.completion_during_run('check','running',0,current),expected)
        with patch.object(self.module,'private_json',return_value={'boot':boot,'at':start-1000}):
            self.assertEqual(self.module.completion_during_run('check','running',0,
                             {'ExecMainStartTimestamp':'@'+str(start-300)}),('unknown',0))

    def test_observer_requires_installed_writer_and_actual_archive_command(self):
        pin={'configSha256':'a'*64,'operationSha256':'b'*64,'systemId':551}
        checksums=pin['configSha256']+'  /etc/pgbackrest/pgbackrest.conf\n'+pin['operationSha256']+'  /usr/local/bin/pgbackrest-wal-operation'
        with patch.object(self.module,'private_json',return_value=pin):
            for responses in ([checksums.replace('b'*64,'c'*64)], [checksums,'f']):
                with patch.object(self.module,'db',side_effect=responses) as run:
                    self.assertEqual(self.module.repository_sample('id',551),('',False,0))
                    self.assertEqual(run.call_count,len(responses))
            with patch.object(self.module,'db',side_effect=[checksums,'t','fake info']) as run, \
                 patch.object(self.module,'verified_backup',return_value=40):
                profile, reachable, last=self.module.repository_sample('id',551)
                self.assertTrue(profile and reachable)
                self.assertEqual(last,40)
                self.assertEqual(run.call_args.args,('id','/usr/local/bin/pgbackrest-wal-operation','info'))
