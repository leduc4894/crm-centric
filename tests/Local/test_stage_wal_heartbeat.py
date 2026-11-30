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
        result = self.module.full_backup(json.dumps([{'name':'crm', 'status':{'code':0}, 'backup':[
            {'type':'full','timestamp':{'stop':30},'error':False},
            {'type':'diff','timestamp':{'stop':50},'error':False}]}]))
        self.assertEqual(result, 30)
        with patch.object(self.module, 'db', side_effect=['20|3','Avail\n15400000000',TimeoutError()]):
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
            return {'psql':'60|0','df':'Avail\n15400000000','pgbackrest':'[{"name":"crm","status":{"code":0},"backup":[]}]'}[command]
        def clock():
            order.append('clock')
            return 60.9
        with patch.object(self.module, 'db', side_effect=read):
            sample=self.module.collect('id',clock)
        self.assertEqual(sample['at'],60)
        self.assertEqual(order[-1],'clock')
