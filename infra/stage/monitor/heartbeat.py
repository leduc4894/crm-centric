"""Publish fixed operational measurements without giving the Worker backup credentials."""
import base64
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import ssl
import stat
import subprocess
import sys
import tempfile
import time
from urllib.parse import urlsplit
from uuid import uuid4

DOCKER = '/usr/bin/docker'
NAME = 'crm-demo-crm-db-1'
IDENTITY = ('[{{json .Id}},{{json .State.Running}},'
            '{{json (index .Config.Labels "com.docker.compose.project")}},'
            '{{json (index .Config.Labels "com.docker.compose.service")}}]')
ARCHIVE_SQL = """
SELECT CASE WHEN last_failed_time > last_archived_time THEN 0
            ELSE coalesce(floor(extract(epoch FROM last_archived_time))::bigint,0) END,
       (SELECT count(*) FROM pg_ls_dir('pg_wal/archive_status') f WHERE f LIKE '%.ready')
     , (SELECT system_identifier FROM pg_control_system())
FROM pg_stat_archiver
"""


def output(args, **kwargs):
    return subprocess.check_output(args, stderr=subprocess.DEVNULL, timeout=45, **kwargs)


def db(container, *args):
    return output([DOCKER, 'exec', '-u', 'postgres', container, *args]).decode().strip()


OPS_ERRORS = (IndexError, KeyError, OSError, TypeError, ValueError, subprocess.SubprocessError)
PROFILE = Path('/etc/crm-wal-monitor/backup-profile.json')


def private_json(path):
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    with os.fdopen(fd) as stream:
        info = os.fstat(fd)
        if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.geteuid()
                or stat.S_IMODE(info.st_mode) != 0o600 or info.st_size > 2048):
            raise ValueError
        return json.load(stream)


def verified_backup(raw, expected_system_id):
    stanza, = json.loads(raw)
    repo, = stanza['repo']
    current_db = max(stanza['db'], key=lambda d: d['id'])
    if (stanza['name'] != 'crm' or stanza['status']['code'] != 0 or stanza['cipher'] != 'aes-256-cbc'
            or repo['key'] != 1 or repo['cipher'] != 'aes-256-cbc' or repo['status']['code'] != 0
            or current_db['repo-key'] != 1 or current_db['system-id'] != expected_system_id):
        raise ValueError
    identity = {'repo-key':1, 'id':current_db['id']}
    return max((b['timestamp']['stop'] for b in stanza['backup'] if b['type'] == 'full'
                and b['error'] is False and b['database'] == identity), default=0)


def repository_sample(container, live_system_id):
    try:
        expected = private_json(PROFILE)
        path = '/etc/pgbackrest/pgbackrest.conf'
        operation = '/usr/local/bin/pgbackrest-wal-operation'
        hashes = db(container,'sha256sum',path,operation).splitlines()
        digest, writer = (line.split()[0] for line in hashes)
        if (set(expected) != {'configSha256','operationSha256','systemId'}
                or not all(re.fullmatch('[a-f0-9]{64}',h) for h in (digest,writer))
                or digest != expected['configSha256'] or writer != expected['operationSha256']
                or type(expected['systemId']) is not int or expected['systemId'] != live_system_id):
            raise ValueError
        settings = """SELECT current_setting('archive_mode') = 'on'
                      AND current_setting('archive_library') = ''
                      AND current_setting('archive_command') =
                          '/usr/local/bin/pgbackrest-wal-operation archive-push "%p"'"""
        if db(container,'psql','-XAt','-v','ON_ERROR_STOP=1','-d','postgres','-c',settings) != 't':
            raise ValueError
        raw = db(container,operation,'info')
    except OPS_ERRORS:
        return '', False, 0
    try:
        backup = verified_backup(raw,expected['systemId'])
        identity = f"crm-demo-wal-v2|{digest}|{writer}|{live_system_id}"
        return hashlib.sha256(identity.encode()).hexdigest(), True, backup
    except OPS_ERRORS:
        return '', False, 0


def job_result(operation, timer, service):
    if timer.get('LoadState') != 'loaded' or timer.get('Unit') != f'crm-wal@{operation}.service':
        return 'unknown', 0
    if not timer.get('ActiveState') or not timer.get('UnitFileState'):
        return 'unknown', 0
    if timer['ActiveState'] != 'active' or timer['UnitFileState'] != 'enabled':
        return 'disabled', 0
    if service.get('LoadState') != 'loaded' or not service.get('Result'):
        return 'unknown', 0
    if service.get('Result') != 'success' or service.get('ActiveState') == 'failed':
        return 'failed', 0
    if service.get('ActiveState') in ('activating','deactivating'):
        return 'running', 0
    stamp = service.get('ExecMainExitTimestamp','')
    if (service.get('ActiveState') != 'inactive' or service.get('ExecMainCode') != '1'
            or service.get('ExecMainStatus') != '0' or not re.fullmatch('@[1-9][0-9]*',stamp)
            or not re.fullmatch('[a-f0-9]{32}',service.get('InvocationID',''))):
        return 'unknown', 0
    return 'ok', int(stamp[1:])


def properties(unit, names):
    raw = output(['systemctl','show','--timestamp=unix',unit,'--property='+','.join(names)]).decode()
    return dict(line.split('=',1) for line in raw.splitlines())


def completion_during_run(operation, state, stamp, service):
    cache = Path('/var/lib/crm-wal-heartbeat') / (operation + '.json')
    if state not in ('ok','running'):
        return state, stamp
    try:
        boot = Path('/proc/sys/kernel/random/boot_id').read_text().strip()
        if state == 'ok':
            with tempfile.NamedTemporaryFile('w', dir=cache.parent, delete=False) as stream:
                temp = stream.name
                try:
                    json.dump({'boot':boot,'at':stamp},stream)
                    stream.flush()
                    os.fsync(stream.fileno())
                    os.replace(temp,cache)
                finally:
                    Path(temp).unlink(missing_ok=True)
        else:
            record = private_json(cache)
            start = service.get('ExecMainStartTimestamp','')
            if (record['boot'] != boot or type(record['at']) is not int
                    or not re.fullmatch('@[1-9][0-9]*',start)
                    or not 0 < record['at'] <= int(start[1:]) <= time.time()
                    or time.time() - int(start[1:]) > (210 if operation=='check' else 3630)):
                return 'unknown',0
            stamp = record['at']
    except OPS_ERRORS:
        if state == 'running':
            return 'unknown',0
    return state, stamp


def job_sample(operation):
    try:
        timer = properties(f'crm-wal-{operation}.timer',['LoadState','ActiveState','UnitFileState','Unit'])
        service = properties(f'crm-wal@{operation}.service',['LoadState','ActiveState','Result',
                             'ExecMainCode','ExecMainStatus','ExecMainExitTimestamp','ExecMainStartTimestamp','InvocationID'])
        state, stamp = job_result(operation,timer,service)
        return completion_during_run(operation,state,stamp,service)
    except OPS_ERRORS:
        return 'unknown',0


def collect(container, clock=time.time):
    wal, backlog, system_id = map(int, db(container, 'psql','-XAt','-v','ON_ERROR_STOP=1',
                               '-d','postgres','-c',ARCHIVE_SQL).split('|'))
    free = int(db(container, 'df','--output=avail','-B1','/var/lib/postgresql/18/docker').splitlines()[-1])
    profile, repository, backup = repository_sample(container,system_id)
    check_state, check_at = job_sample('check')
    backup_state, backup_at = job_sample('backup')
    return dict(version=2,source='crm-demo',at=int(clock()),backup=backup,wal=wal,
                backlog=backlog,free=free,repository=repository,profile=profile,
                checkState=check_state,checkAt=check_at,backupState=backup_state,backupAt=backup_at)


def sign(snapshot, keyfile):
    data = json.dumps(snapshot, separators=(',', ':'))
    keyfd = os.open(keyfile, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    try:
        info = os.fstat(keyfd)
        if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.geteuid()
                or stat.S_IMODE(info.st_mode) != 0o600):
            raise ValueError
        msgfd = os.memfd_create('heartbeat')
        try:
            os.write(msgfd, data.encode())
            os.lseek(msgfd, 0, os.SEEK_SET)
            signature = output(['openssl','pkeyutl','-sign','-rawin',
                                '-inkey',f'/proc/self/fd/{keyfd}','-in',f'/proc/self/fd/{msgfd}'],
                               pass_fds=(keyfd,msgfd))
        finally:
            os.close(msgfd)
    finally:
        os.close(keyfd)
    return json.dumps(dict(data=data,signature=base64.b64encode(signature).decode()))


def main():
    endpoint, keyfile = sys.argv[1:]
    url = urlsplit(endpoint)
    if (url.scheme != 'https' or not re.fullmatch(r'[a-z0-9.-]+',url.netloc)
            or url.path != '/heartbeat' or url.query or url.fragment):
        raise ValueError
    identity = json.loads(output([DOCKER,'container','inspect','--format',IDENTITY,NAME]))
    if (identity[1:] != [True,'crm-demo','crm-db'] or not re.fullmatch('[0-9a-f]{64}',identity[0])):
        raise ValueError
    snapshot = collect(identity[0])
    body = sign(snapshot,Path(keyfile)).encode()
    connection = http.client.HTTPSConnection(url.netloc, timeout=15, context=ssl.create_default_context())
    try:
        connection.request('POST', '/heartbeat', body, {'Content-Type':'application/json'})
        if connection.getresponse().status != 201:
            raise ValueError
    finally:
        connection.close()


if __name__ == '__main__':
    try:
        main()
    except (IndexError, KeyError, ValueError, OSError, TypeError, http.client.HTTPException, subprocess.SubprocessError):
        sys.exit(f'HEARTBEAT_PUBLICATION_FAILED correlation={uuid4()}')
