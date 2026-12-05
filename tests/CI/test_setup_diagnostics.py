"""Setup failures report a fixed stage without echoing native command output."""
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
import uuid

ROOT = Path(__file__).resolve().parents[2]


class SetupDiagnosticsTests(unittest.TestCase):
    def test_failures_report_fixed_stage_without_command_output(self):
        with tempfile.TemporaryDirectory() as directory:
            bindir = Path(directory)
            programs = {
                'npm': '''#!/bin/sh
if [ "$FAKE_FAIL_STAGE" = npm-global ] && [ "$1" = install ]; then echo synthetic-secret-sentinel >&2; exit 1; fi
if [ "$FAKE_FAIL_STAGE" = browser-packages ] && [ "$1" = ci ]; then exit 1; fi
if [ "$FAKE_FAIL_STAGE" = browser-deps ] && [ "$1" = exec ]; then echo synthetic-secret-sentinel >&2; exit 1; fi
exit 0
''',
                'sudo': '''#!/bin/sh
if [ "$FAKE_FAIL_STAGE" = docker-apt ] && [ "$1" = apt-get ] && [ "$2" = update ]; then exit 1; fi
if [ "$FAKE_FAIL_STAGE" = docker-service ] && [ "$1" = systemctl ]; then exit 1; fi
exit 0
''',
                'curl': '#!/bin/sh\n[ "$FAKE_FAIL_STAGE" != docker-key ]\n',
                'gpg': '#!/bin/sh\nprintf "fpr:::::::::9DC858229FC7DD38854AE2D88D81803C0EBFCD88:\\n"\n',
                'python': '''#!/bin/sh
if [ "$FAKE_FAIL_STAGE" = python-dependencies ] && [ "$1" = -m ] && [ "$2" = pip ]; then exit 1; fi
if [ "$FAKE_FAIL_STAGE" = contract-toolchain ] && [ "$1" = -m ] && [ "$2" = scripts.ci.provision_contracts ]; then exit 1; fi
if [ "$FAKE_FAIL_STAGE" = scanners ] && [ "$1" = -m ] && [ "$2" = scripts.ci.provision_scanners ]; then exit 1; fi
exit 0
''',
            }
            for name, content in programs.items():
                path = bindir / name
                path.write_text(content)
                path.chmod(0o755)
            for stage in ('npm-global', 'docker-key', 'docker-apt', 'docker-service',
                          'python-dependencies', 'contract-toolchain', 'scanners',
                          'browser-packages', 'browser-deps'):
                with self.subTest(stage=stage):
                    env = {**os.environ, 'PATH': str(bindir) + os.pathsep + os.defpath,
                           'FAKE_FAIL_STAGE': stage}
                    job = 'ci-tests' if stage == 'scanners' else 'web-browser'
                    result = subprocess.run(['bash', str(ROOT / 'scripts/ci/setup.sh'), job, 'mvp'],
                                            cwd=ROOT, env=env, text=True, capture_output=True, timeout=15)
                    self.assertNotEqual(0, result.returncode)
                    self.assertNotIn('synthetic-secret-sentinel', result.stdout + result.stderr)
                    diagnostic = json.loads(result.stdout.strip())
                    self.assertEqual('CI_SETUP_FAILED', diagnostic['reasonToken'])
                    self.assertEqual(stage, diagnostic['setupStage'])
                    self.assertEqual(str(uuid.UUID(diagnostic['correlationId'])), diagnostic['correlationId'])

            env = {**os.environ, 'PATH': str(bindir) + os.pathsep + os.defpath,
                   'FAKE_FAIL_STAGE': 'none'}
            result = subprocess.run(['bash', str(ROOT / 'scripts/ci/setup.sh'), 'web-browser', 'mvp'],
                                    cwd=ROOT, env=env, text=True, capture_output=True, timeout=15)
            self.assertEqual(0, result.returncode)
            self.assertNotIn('CI_SETUP_FAILED', result.stdout + result.stderr)


if __name__ == '__main__':
    unittest.main()
