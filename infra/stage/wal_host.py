#!/usr/bin/python3
"""Run a scheduled WAL operation against the verified CRM stage database."""
import json
import re
import subprocess
import sys
from uuid import uuid4


CONTAINER = 'crm-demo-crm-db-1'
DOCKER = '/usr/bin/docker'
# Select only the process state and Compose identity. Never request Config.Env.
IDENTITY = ('[{{json .Id}},{{json .Name}},{{json .State.Running}},'
            '{{json (index .Config.Labels "com.docker.compose.project")}},'
            '{{json (index .Config.Labels "com.docker.compose.service")}}]')


def execute(arguments):
    def fail(reason):
        print(f'{reason} correlation={uuid4()}', file=sys.stderr)
        return 1

    if len(arguments) != 1 or arguments[0] not in ('backup', 'check'):
        return fail('WAL_HOST_ARGUMENT_INVALID')
    try:
        result = subprocess.run([DOCKER, 'container', 'inspect', '--format', IDENTITY, CONTAINER],
                                check=True, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=15)
        container_id, name, running, project, service = json.loads(result.stdout)
        if (not isinstance(container_id, str) or not re.fullmatch('[0-9a-f]{64}', container_id)
                or (name, project, service) != ('/' + CONTAINER, 'crm-demo', 'crm-db')):
            return fail('WAL_CONTAINER_IDENTITY_INVALID')
        if running is not True:
            return fail('WAL_CONTAINER_STOPPED')
    except (ValueError, TypeError, OSError, subprocess.SubprocessError):
        return fail('WAL_DOCKER_INSPECT_FAILED')
    try:
        subprocess.run([DOCKER, 'exec', '-u', 'postgres', container_id,
                        '/usr/local/bin/pgbackrest-wal-operation', arguments[0]],
                       check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                       timeout=3630 if arguments[0] == 'backup' else 210)
    except (OSError, subprocess.SubprocessError):
        return fail('WAL_DOCKER_EXEC_FAILED')
    return 0


if __name__ == '__main__':
    sys.exit(execute(sys.argv[1:]))
