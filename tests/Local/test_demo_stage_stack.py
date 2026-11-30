import json
import os
from pathlib import Path
import subprocess
import unittest

ROOT = Path(__file__).resolve().parents[2]
STACK = ROOT / 'infra/stage/demo-module'


class StageModuleStackTests(unittest.TestCase):
    def test_isolated_topology_and_file_only_configuration(self):
        env = dict(os.environ, DEMO_PROFILE_DIR='/operator/module', DEMO_MODULE_IMAGE='fixture:local',
                   DEMO_INSTALLATION_ID='11111111-1111-4111-8111-111111111111',
                   DEMO_MANIFEST_SHA256='a' * 64, DEMO_DB_VOLUME='selected-volume', DEMO_DB_WITNESS_DIR='/operator/independent')
        raw = subprocess.check_output(['docker', 'compose', '-f', STACK / 'compose.yaml',
                                       'config', '--format', 'json'], env=env)
        config = json.loads(raw)
        self.assertEqual(set(config['services']), {'module-db', 'receiver'})
        database, receiver = (config['services'][name] for name in ('module-db', 'receiver'))
        self.assertEqual(config['volumes']['data'],{'name':'selected-volume','external':True})
        self.assertFalse(database.get('ports'))
        self.assertTrue(config['networks']['storage']['internal'])
        self.assertEqual(receiver['ports'][0]['host_ip'], '127.0.0.1')
        self.assertEqual(database['user'], '999:999')
        self.assertEqual(receiver['user'], '10001:10001')
        for service in (database, receiver):
            self.assertTrue(service['read_only'])
            self.assertFalse(any('password' in name.lower() for name in service['environment']))
            for mount in service['volumes']:
                if mount['type'] == 'bind':
                    self.assertTrue(mount['read_only'])
                    self.assertFalse(mount['bind']['create_host_path'])


    def test_optimized_python_rejects_drill_before_docker(self):
        result=subprocess.run(['python3','-O',ROOT/'tests/Local/demo_stage_drill.py','--help'],capture_output=True,text=True)
        self.assertNotEqual(result.returncode,0)
        self.assertIn('DEMO_DRILL_OPTIMIZATION_UNSUPPORTED',result.stderr)
