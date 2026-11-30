"""Publish fixed operational measurements without giving the Worker backup credentials."""
import base64
import http.client
import json
import os
from pathlib import Path
import re
import ssl
import stat
import subprocess
import sys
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
FROM pg_stat_archiver
"""


def output(args, **kwargs):
    return subprocess.check_output(args, stderr=subprocess.DEVNULL, timeout=45, **kwargs)


def db(container, *args):
    return output([DOCKER, 'exec', '-u', 'postgres', container, *args]).decode().strip()


def full_backup(raw):
    stanza, = json.loads(raw)
    if stanza['name'] != 'crm' or stanza['status']['code'] != 0:
        raise ValueError
    return max((b['timestamp']['stop'] for b in stanza['backup']
                if b['type'] == 'full' and b['error'] is False), default=0)


def collect(container, clock=time.time):
    wal, backlog = map(int, db(container, 'psql','-XAt','-v','ON_ERROR_STOP=1',
                               '-d','postgres','-c',ARCHIVE_SQL).split('|'))
    free = int(db(container, 'df','--output=avail','-B1','/var/lib/postgresql/18/docker').splitlines()[-1])
    try:
        backup = full_backup(db(container, 'pgbackrest','--stanza=crm','--output=json','info'))
        repository = True
    except (KeyError, OSError, TypeError, ValueError, subprocess.SubprocessError):
        backup, repository = 0, False
    return dict(version=1,source='crm-demo',at=int(clock()),backup=backup,wal=wal,
                backlog=backlog,free=free,repository=repository)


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
