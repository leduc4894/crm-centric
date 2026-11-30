"""Linux forced-command recipient. Operator pins one directory and binding per generation."""
import hashlib
import hmac
import os
import signal
import stat
import sys
import uuid

DOMAIN = b'crm-demo-delivery-v1\0'
NAME = 'challenge.key'


def receive(directory, binding):
    if len(binding) != 32 or not os.path.isabs(directory):
        raise ValueError()
    prefix = sys.stdin.buffer.read(len(DOMAIN) + 64)
    if len(prefix) != len(DOMAIN) + 64 or not hmac.compare_digest(prefix[:-32], DOMAIN + binding):
        raise ValueError()
    sys.stdout.buffer.write(hashlib.sha256(b'ready\0' + prefix).digest())
    sys.stdout.buffer.flush()
    key = sys.stdin.buffer.read(33)
    if len(key) != 32:
        raise ValueError()
    directory_fd = os.open(directory, os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        info = os.fstat(directory_fd)
        if info.st_uid != os.geteuid() or info.st_mode & 0o077:
            raise PermissionError()
        # Unlinked inode disappears on crash. linkat publishes only complete, synced bytes.
        with os.fdopen(os.open('.', os.O_TMPFILE | os.O_RDWR, 0o600, dir_fd=directory_fd), 'wb') as new:
            new.write(key)
            new.flush()
            os.fsync(new.fileno())
            try:
                os.link(f'/proc/self/fd/{new.fileno()}', NAME, dst_dir_fd=directory_fd,
                        follow_symlinks=True)
            except FileExistsError:
                pass
        with os.fdopen(os.open(NAME, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK,
                               dir_fd=directory_fd), 'rb') as stored:
            info = os.fstat(stored.fileno())
            if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.geteuid()
                    or stat.S_IMODE(info.st_mode) != 0o600 or info.st_nlink != 1):
                raise PermissionError()
            exact = stored.read(33)
            if not hmac.compare_digest(exact, key):
                raise ValueError()
            os.fsync(stored.fileno())
        os.fsync(directory_fd)
        sys.stdout.buffer.write(hmac.digest(exact, prefix, hashlib.sha256))
        sys.stdout.buffer.flush()
    finally:
        os.close(directory_fd)


def timeout(signum, frame):
    raise TimeoutError()


if __name__ == '__main__':
    signal.signal(signal.SIGALRM, timeout)
    signal.alarm(15)
    try:
        receive(sys.argv[1], bytes.fromhex(sys.argv[2]))
    except (ValueError, OSError, IndexError):
        print('INSTALL_DELIVERY_REJECTED', uuid.uuid4(), file=sys.stderr)
        sys.exit(1)
