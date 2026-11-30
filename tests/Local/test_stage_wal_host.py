import importlib.util
import io
import json
from pathlib import Path
import subprocess
import unittest
from unittest.mock import patch
from contextlib import redirect_stderr

SCRIPT = Path(__file__).resolve().parents[2] / 'infra/stage/wal_host.py'


class WalHostTests(unittest.TestCase):
    def setUp(self):
        spec = importlib.util.spec_from_file_location('wal_host', SCRIPT)
        self.module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(self.module)
        self.container = {'Id': 'a' * 64, 'Name': '/crm-demo-crm-db-1', 'State': {'Running': True},
                          'Config': {'Labels': {'com.docker.compose.project': 'crm-demo',
                                                'com.docker.compose.service': 'crm-db'}}}

    def invoke(self, responses, operation='check'):
        errors = io.StringIO()
        with patch.object(self.module.subprocess, 'run', side_effect=responses) as docker, redirect_stderr(errors):
            code = self.module.execute([operation])
        return code, errors.getvalue(), docker

    def inspection(self):
        labels = self.container['Config']['Labels']
        fields = [self.container['Id'], self.container['Name'], self.container['State']['Running'],
                  labels['com.docker.compose.project'], labels['com.docker.compose.service']]
        return subprocess.CompletedProcess([], 0, stdout=json.dumps(fields).encode())

    def test_stopped_container_returns_correlated_failure_and_never_executes(self):
        self.container['State']['Running'] = False
        code, message, docker = self.invoke([self.inspection()])
        self.assertEqual(code, 1)
        self.assertRegex(message, r'^WAL_CONTAINER_STOPPED correlation=[0-9a-f-]{36}\n$')
        self.assertEqual(docker.call_count, 1)

    def test_wrong_project_is_rejected(self):
        self.container['Config']['Labels']['com.docker.compose.project'] = 'other'
        code, message, docker = self.invoke([self.inspection()])
        self.assertEqual(code, 1)
        self.assertRegex(message, r'^WAL_CONTAINER_IDENTITY_INVALID correlation=')
        self.assertEqual(docker.call_count, 1)

    def test_failed_inspect_or_exec_does_not_expose_docker_errors(self):
        failure = subprocess.CalledProcessError(1, ['private-fixture-value'])
        for replies in ([failure], [self.inspection(), failure]):
            code, message, _ = self.invoke(replies)
            self.assertEqual(code, 1)
            self.assertRegex(message, r'^WAL_DOCKER_(INSPECT|EXEC)_FAILED correlation=[0-9a-f-]{36}\n$')

    def test_success_executes_verified_immutable_id(self):
        ok = subprocess.CompletedProcess([], 0)
        code, message, docker = self.invoke([self.inspection(), ok], 'backup')
        self.assertEqual((code, message), (0, ''))
        self.assertIn(self.container['Id'], docker.call_args.args[0])
        self.assertEqual(docker.call_args.args[0][-1], 'backup')

    def test_timer_runs_error_reporter_even_when_docker_fails_to_start(self):
        from configparser import ConfigParser
        unit = ConfigParser(interpolation=None)
        unit.read(SCRIPT.parent / 'systemd/crm-wal@.service')
        self.assertIn('docker.service', unit['Unit']['After'].split())
        self.assertIn('docker.service', unit['Unit'].get('Wants', '').split())
        self.assertNotIn('docker.service', unit['Unit'].get('Requires', '').split())
        self.assertIn('crm-stage-wal-host.py', unit['Service']['ExecStart'])

    def test_docker_unavailable_returns_correlated_inspect_failure(self):
        code, message, docker = self.invoke([FileNotFoundError('private-fixture-value')])
        self.assertEqual(code, 1)
        self.assertRegex(message, r'^WAL_DOCKER_INSPECT_FAILED correlation=[0-9a-f-]{36}\n$')
        self.assertEqual(docker.call_count, 1)
