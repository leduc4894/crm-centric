"""Private-interface sshd for the integration fixture, with ephemeral keys and one forced command."""
import os
import getpass
from pathlib import Path
import shlex
import socket
import subprocess
import sys
import time

directory = Path(sys.argv[1])
binding = sys.argv[2]
receiver = Path(__file__).resolve().parents[2] / 'examples/demo-module/receive-credential.py'
if len(sys.argv) == 3:
    # Forward the real receiver's ready frame, then inject a lost acknowledgment
    # only after the child has durably published the credential.
    child = subprocess.Popen(['/usr/bin/python3', '-I', str(receiver), str(directory), binding],
                             stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    prefix = sys.stdin.buffer.read(len(b'crm-demo-delivery-v1\0') + 64)
    child.stdin.write(prefix)
    child.stdin.flush()
    sys.stdout.buffer.write(child.stdout.read(32))
    sys.stdout.buffer.flush()
    receipt, _ = child.communicate(sys.stdin.buffer.read(33))
    if child.returncode:
        sys.exit(1)
    if (directory / 'stderr-flood').exists():
        sys.stderr.buffer.write(bytes(512 * 1024))
        sys.stderr.buffer.flush()
    if (directory / 'replay').exists():
        sys.stdout.buffer.write((directory / 'previous-receipt').read_bytes())
        sys.exit(0)
    (directory / 'previous-receipt').write_bytes(receipt)
    if (directory / 'timeout').exists():
        time.sleep(18)
    if (directory / 'forge').exists():
        sys.stdout.buffer.write(bytes(32))
        sys.exit(0)
    if (directory / 'drop').exists():
        sys.exit(1)
    if (directory / 'hold').exists():
        (directory / 'pending').touch()
        for attempt in range(200):
            if not (directory / 'hold').exists():
                break
            time.sleep(.05)
    sys.stdout.buffer.write(receipt)
    sys.exit(0)
for name in ('host', 'client'):
    subprocess.run(['ssh-keygen', '-q', '-t', 'ed25519', '-N', '', '-f', str(directory / name)], check=True)
command = shlex.join(['/usr/bin/python3', '-I', __file__, str(directory), binding])
(directory / 'authorized_keys').write_text('restrict,command="' + command + '" ' + (directory / 'client.pub').read_text())
public = (directory / 'host.pub').read_text().split()
known = directory / 'known'
known.write_text(' '.join(['crm-' + binding, *public[:2]]) + '\n')
known.chmod(0o600)
address = sys.argv[3]
with socket.socket() as listener:
    listener.bind((address, 0))
    port = listener.getsockname()[1]
config = directory / 'sshd_config'
config.write_text(f'''ListenAddress {address}
Port {port}
HostKey {directory}/host
AuthorizedKeysFile {directory}/authorized_keys
PidFile {directory}/pid
AllowUsers {getpass.getuser()}
AuthenticationMethods publickey
UsePAM no
PasswordAuthentication no
StrictModes no
DisableForwarding yes
PermitTTY no
''')
print(port, flush=True)
os.execv('/usr/sbin/sshd', ['/usr/sbin/sshd', '-D', '-e', '-f', str(config)])
