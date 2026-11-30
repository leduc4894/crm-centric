"""Prepare a private pgBackRest configuration from separately retained secrets."""
import argparse
import os
from pathlib import Path
import re
import stat
import sys
import tempfile
from urllib.parse import urlsplit
from uuid import uuid4


def private_read(path):
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    with os.fdopen(fd) as stream:
        info = os.fstat(fd)
        if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.geteuid()
                or info.st_mode & 0o077 or info.st_size > 16384):
            raise ValueError
        return stream.read()


def render(env, key, prefix):
    bucket = env['R2_BUCKET']
    uri = urlsplit(env['R2_ENDPOINT'])
    if (uri.scheme != 'https' or not re.fullmatch(
            r'[0-9a-f]{32}(?:\.(?:eu|fedramp))?\.r2\.cloudflarestorage\.com', uri.netloc)
            or uri.path not in ('', '/', '/' + bucket, '/' + bucket + '/')
            or uri.query or uri.fragment or not re.fullmatch(r'[a-z0-9][a-z0-9-]{1,61}[a-z0-9]', bucket)
            or not re.fullmatch(r'/[a-z0-9][a-z0-9-]{1,62}', prefix)
            or not re.fullmatch(r'[0-9a-f]{64}', key)):
        raise ValueError
    access, secret = env['R2_ACCESS_KEY_ID'], env['R2_SECRET_ACCESS_KEY']
    if not all(re.fullmatch(r'[A-Za-z0-9+/=_-]+', item) for item in (access, secret)):
        raise ValueError
    return f"""[global]
repo1-type=s3
repo1-s3-endpoint={uri.netloc}
repo1-s3-bucket={bucket}
repo1-s3-key={access}
repo1-s3-key-secret={secret}
repo1-s3-region=auto
repo1-s3-uri-style=path
repo1-storage-verify-tls=y
repo1-path={prefix}
repo1-cipher-type=aes-256-cbc
repo1-cipher-pass={key}
repo1-retention-full=3
log-level-console=off
log-level-file=off
archive-timeout=90
io-timeout=30
process-max=1

[crm]
pg1-path=/var/lib/postgresql/18/docker
"""


def publish(path, content):
    with tempfile.NamedTemporaryFile(mode='w', dir=path.parent, delete=False) as stream:
        temporary = stream.name
        try:
            stream.write(content)
            stream.flush()
            os.fsync(stream.fileno())
            os.link(temporary, path)
        finally:
            os.unlink(temporary)


class PrivateArgumentParser(argparse.ArgumentParser):
    def error(self, message):
        raise ValueError


def main():
    parser = PrivateArgumentParser(description=__doc__)
    for name in ('env', 'key', 'output'):
        parser.add_argument('--' + name, required=True, type=Path)
    parser.add_argument('--prefix', required=True)
    args = parser.parse_args()
    env = {}
    for line in private_read(args.env).splitlines():
        line = line.strip()
        if not line or line.startswith('#'):
            continue
        name, value = line.split('=', 1)
        if name in env:
            raise ValueError
        if len(value) >= 2 and value[0] == value[-1] and value[0] in ("'", '"'):
            value = value[1:-1]
        env[name] = value
    publish(args.output, render(env, private_read(args.key).strip(), args.prefix))


if __name__ == '__main__':
    try:
        main()
    except (KeyError, OSError, ValueError):
        sys.exit(f'WAL_CONFIG_REJECTED correlation={uuid4()}')
