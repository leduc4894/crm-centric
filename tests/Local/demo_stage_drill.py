"""Run only against a disposable local Compose project, supplying an already built receiver image."""
import argparse
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import subprocess
import tempfile
import time
import uuid

ROOT = Path(__file__).resolve().parents[2]
STACK = ROOT / 'infra/stage/demo-module'
PG = 'postgres@sha256:f1ea2a1a4fb7b68d4836be1fdcb8a6466a89b072158bf9d97663600538c294c5'
DOMAIN = 'moduledemo.ducinvest.com'


def run(*args, env=None, check=True):
    result = subprocess.run(args, env=env, capture_output=True, text=True, timeout=90)
    if check and result.returncode:
        # Subprocess diagnostics may depend on secret file contents.
        raise RuntimeError(f'{args[0]} failed ({result.returncode})')
    return result


def issue(root, name, common_name, use, authority):
    key, cert = root / (name + '.key'), root / (name + '.crt')
    run('openssl', 'req', '-new', '-newkey', 'rsa:2048', '-nodes', '-subj', '/CN=' + common_name,
        '-keyout', key, '-out', root / 'request')
    (root / 'extensions').write_text(f'basicConstraints=CA:FALSE\nextendedKeyUsage={use}\nsubjectAltName=DNS:{common_name}\n')
    run('openssl', 'x509', '-req', '-in', root / 'request', '-CA', root / (authority + '.crt'),
        '-CAkey', root / (authority + '.key'), '-CAcreateserial', '-days', '1',
        '-extfile', root / 'extensions', '-out', cert)


def drill(image):
    run('docker', 'image', 'inspect', image)
    project = 'receiver-test-' + uuid.uuid4().hex[:12]
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp)
        profile = root / 'profile'
        receiver, db, generation = (profile / name for name in ('receiver', 'db', 'generation'))
        for directory in (receiver, db, generation):
            directory.mkdir(parents=True, mode=0o700)
        for ca in ('dbca', 'webca'):
            run('openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
                '-subj', '/CN=' + ca, '-keyout', root / (ca + '.key'), '-out', root / (ca + '.crt'))
        issue(root, 'dbserver', 'module-db', 'serverAuth', 'dbca')
        issue(root, 'dbclient', 'demo_runtime', 'clientAuth', 'dbca')
        issue(root, 'webserver', DOMAIN, 'serverAuth', 'webca')
        for src, dest in [('dbserver.crt', db/'server.crt'), ('dbserver.key', db/'server.key'),
                          ('dbca.crt', db/'client-ca.crt'), ('webserver.crt', receiver/'tls.crt'),
                          ('webserver.key', receiver/'tls.key'), ('dbclient.crt', receiver/'db.crt'),
                          ('dbclient.key', receiver/'db.key'), ('dbca.crt', receiver/'db-ca.crt')]:
            shutil.copyfile(root/src, dest)
            dest.chmod(0o600)
        (generation/'challenge.key').write_bytes(secrets.token_bytes(32))
        (generation/'challenge.key').chmod(0o600)
        (receiver/'appsettings.json').write_text('{}')
        shutil.copyfile(STACK/'receiver-actions.example.json',receiver/'actions.json')
        (receiver/'database').write_text('Host=module-db;Database=demo;Username=demo_runtime;SSL Mode=VerifyFull;'
                                         'Root Certificate=/run/receiver/db-ca.crt;SSL Certificate=/run/receiver/db.crt;'
                                         'SSL Key=/run/receiver/db.key')
        (receiver/'database').chmod(0o600)
        issue(root,'gateclient','fixture-gate-client','clientAuth','webca')
        (receiver/'gate-password').write_text(secrets.token_hex(24))
        (receiver/'gate-password').chmod(0o600)
        run('openssl','pkcs12','-export','-in',root/'gateclient.crt','-inkey',root/'gateclient.key',
            '-out',receiver/'gate.p12','-passout','file:'+str(receiver/'gate-password'))
        (receiver/'gate.p12').chmod(0o600)
        with socket.socket() as sock:
            sock.bind(('127.0.0.1', 0))
            port = str(sock.getsockname()[1])
        installation = str(uuid.uuid4())
        env = dict(os.environ, DEMO_PROFILE_DIR=str(profile), DEMO_MODULE_IMAGE=image,
                   DEMO_INSTALLATION_ID=installation, DEMO_MANIFEST_SHA256='a'*64, DEMO_HTTPS_PORT=port)
        def compose(*args, check=True, override=None):
            return run('docker', 'compose', '-p', project, '-f', str(STACK/'compose.yaml'), *args,
                       env=env | (override or {}), check=check)
        def owner(*args):
            run('docker', 'run', '--rm', '--network', 'none', '-v', f'{profile}:/fixture',
                '--entrypoint', 'chown', PG, '-R', *args)
        try:
            owner('999:999', '/fixture/db')
            owner('10001:10001', '/fixture/receiver', '/fixture/generation')
            compose('up', '-d', '--pull', 'never', '--wait', '--wait-timeout', '60')
            def web(path, *args):
                return run('curl', '--noproxy', '*', '--silent', '--show-error', '--max-time', '3',
                           '--resolve', f'{DOMAIN}:{port}:127.0.0.1', '--cacert', root/'webca.crt',
                           '--write-out', '\n%{http_code}', *args, f'https://{DOMAIN}:{port}{path}', check=False)
            for _ in range(40):
                response = web('/health')
                if response.stdout.endswith('\n200'):
                    break
                time.sleep(.2)
            assert response.stdout.endswith('\n200') and json.loads(response.stdout[:-4]) == {'status':'ok'}, 'HTTPS health'
            wrong_tls=run('curl','--noproxy','*','--silent','--max-time','3','--resolve',
                          f'wrong.invalid:{port}:127.0.0.1','--cacert',root/'webca.crt',
                          f'https://wrong.invalid:{port}/health',check=False)
            assert wrong_tls.returncode==60, 'wrong receiver TLS hostname must fail verification'
            denial = web('/api/v1/actions/echo', '-X', 'POST')
            assert denial.stdout.endswith('\n503') and json.loads(denial.stdout[:-4])['reasonToken']=='INTEGRATION_AUTH_UNAVAILABLE'
            network = project + '_storage'
            def sql(query, host='module-db', address=None, client_cert=True):
                uri = f'host={host} port=5432 dbname=demo user=demo_runtime sslmode=verify-full sslrootcert=/client/ca'
                mounts = ['-v', f'{receiver}/db-ca.crt:/client/ca:ro']
                if client_cert:
                    mounts += ['-v', f'{receiver}/db.crt:/client/cert:ro', '-v', f'{receiver}/db.key:/client/key:ro']
                    uri += ' sslcert=/client/cert sslkey=/client/key'
                if address:
                    uri += ' hostaddr=' + address
                return run('docker', 'run', '--rm', '--read-only', '--user', '10001:10001',
                           '--network', network, *mounts, '--entrypoint', 'psql', PG, '-XAtq',
                           '-v', 'ON_ERROR_STOP=1', '-d', uri, '-c', query, check=False)
            evidence = sql("SELECT current_user,ssl,client_dn,has_table_privilege(current_user,'demo.echo_effects','SELECT'),"
                           "has_function_privilege(current_user,'demo.apply_echo(uuid,uuid,text,text,text)','EXECUTE') "
                           "FROM pg_stat_ssl WHERE pid=pg_backend_pid()")
            assert evidence.stdout.strip()=='demo_runtime|t|/CN=demo_runtime|f|t', 'mTLS/least privilege'
            assert sql('SELECT * FROM demo.installation').returncode != 0
            assert sql('SELECT 1', client_cert=False).returncode != 0
            cid = compose('ps', '-q', 'module-db').stdout.strip()
            address = json.loads(run('docker', 'inspect', '--format', '{{json .NetworkSettings.Networks}}', cid).stdout)[network]['IPAddress']
            assert sql('SELECT 1',host='wrong.example',address=address).returncode != 0
            def local(query):
                return compose('exec', '-T', 'module-db', 'psql', '-XAtq', '-h', '/tmp/db',
                               '-d', 'demo', '-c', query).stdout.strip()
            assert local("SELECT id FROM demo.installation")==installation
            assert local("SELECT count(*) FROM demo.echo_effects")=='0'
            compose('stop','receiver')
            run('docker','run','--rm','--network','none','--user','10001:10001','-v',f'{receiver}:/fixture',
                '--entrypoint','cp',PG,'/fixture/actions.json','/fixture/appsettings.json')
            compose('up','-d','--pull','never','--wait','receiver')
            for _ in range(40):
                denied=web('/api/v1/actions/echo','-X','POST')
                if denied.stdout.endswith('\n401'):
                    break
                time.sleep(.2)
            assert denied.stdout.endswith('\n401'), 'production action profile loaded and requires issuer token'
            assert local('SELECT count(*) FROM demo.echo_effects')=='0'
            compose('stop', 'receiver', 'module-db')
            mismatch = compose('up','-d','--wait','--wait-timeout','25','module-db',
                               override={'DEMO_INSTALLATION_ID':str(uuid.uuid4())},check=False)
            assert mismatch.returncode != 0, 'changed binding must keep listener closed'
            errors=compose('logs','--no-color','module-db').stdout
            assert 'DEMO_DB_INSTALLATION_MISMATCH ' in errors, 'expected correlated installation mismatch'
            restored=compose('up','-d','--pull','never','--wait','--wait-timeout','30','module-db',check=False)
            if restored.returncode:
                logs=compose('logs','--no-color','module-db',check=False).stdout
                for reason in ('DEMO_DB_INSTALLATION_MISMATCH','could not start server','Permission denied','Address already in use','already exists'):
                    if reason in logs:
                        print('fixture restart diagnostic:',reason)
                raise RuntimeError('original database binding did not restart')
            assert local('SELECT id FROM demo.installation')==installation
            assert local('SELECT count(*) FROM demo.echo_effects')=='0'
            print('PASS local production HTTPS, unavailable action, loaded gated profile denies unauthenticated action, certificate-only VerifyFull DB, restricted role, zero effects, wrong installation and restart')
        finally:
            compose('down', '-v', '--remove-orphans')
            owner(f'{os.getuid()}:{os.getgid()}', '/fixture')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--image', required=True)
    drill(parser.parse_args().image)
