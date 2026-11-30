import json
import subprocess
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]

class StageIdentityTests(unittest.TestCase):
    def test_realm_limits_browser_login_to_demo_https_origin(self):
        realm = json.loads((ROOT / 'infra/stage/crm-demo-realm.json').read_text())
        self.assertEqual('crm-demo', realm['realm'])
        self.assertFalse(realm['registrationAllowed'])
        web = next(c for c in realm['clients'] if c['clientId'] == 'crm-web-demo')
        self.assertEqual(['https://crmdemo.ducinvest.com/auth/callback'], web['redirectUris'])
        self.assertEqual(['https://crmdemo.ducinvest.com'], web['webOrigins'])
        self.assertEqual('S256', web['attributes']['pkce.code.challenge.method'])
        self.assertFalse(web['directAccessGrantsEnabled'])
        self.assertFalse(web['implicitFlowEnabled'])

    def test_keycloak_entrypoint_rejects_invalid_host_without_leaking_input(self):
        script = ROOT / 'infra/stage/keycloak.sh'
        result = subprocess.run(['bash', str(script), 'start', '--optimized', '--import-realm'],
            env={'PATH': '/usr/bin:/bin', 'KC_HOSTNAME': 'http://not-secure.invalid'}, capture_output=True, text=True)
        self.assertNotEqual(0, result.returncode)
        self.assertIn('STAGE_CONFIGURATION_INVALID', result.stderr)
        self.assertNotIn('not-secure.invalid', result.stderr)

class StageComposeTests(unittest.TestCase):
    def test_stage_uses_public_https_issuer_and_private_listeners(self):
        import os
        env = os.environ.copy()
        env.update(LOCAL_STACK_PROJECT='crm-stage-test', LOCAL_STACK_STATE_DIR='/tmp/crm-stage-test', LOCAL_UID='1000', LOCAL_GID='1000')
        result = subprocess.run(['docker','compose','--env-file',str(ROOT/'infra/compose/images.lock.env'),'-f',str(ROOT/'compose.yaml'),'-f',str(ROOT/'infra/stage/compose.yaml'),'config','--format','json'], cwd=ROOT, env=env, capture_output=True, text=True)
        self.assertEqual(0,result.returncode,result.stderr)
        services = json.loads(result.stdout)['services']
        api = services['crm-api']
        self.assertEqual('Production', api['environment']['ASPNETCORE_ENVIRONMENT'])
        self.assertEqual('https://authdemo.ducinvest.com/realms/crm-demo', api['environment']['Oidc__Issuer'])
        self.assertEqual('/run/secrets/idp_tls_bundle', api['environment']['SSL_CERT_FILE'])
        self.assertEqual('127.0.0.1', api['ports'][0]['host_ip'])
        identity = services['keycloak']
        self.assertEqual(str(ROOT), identity['build']['context'])
        self.assertEqual('https://authdemo.ducinvest.com', identity['environment']['KC_HOSTNAME'])
        self.assertEqual(['start','--optimized','--import-realm'],identity['command'])
        self.assertEqual('127.0.0.1',identity['ports'][0]['host_ip'])

if __name__ == '__main__': unittest.main()
