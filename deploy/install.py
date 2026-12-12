"""Pair over a verified SSH connection. Only the public client certificate leaves Windows."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shlex
import ssl
import uuid
import paramiko

ROOT = Path(__file__).resolve().parents[1]


def connect(prefix="MESSENGER_SERVER"):
    def value(suffix):
        key = prefix + "_" + suffix
        if key in os.environ:
            return os.environ[key]
        import winreg
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, "Environment") as env:
            return winreg.QueryValueEx(env, key)[0]
    client = paramiko.SSHClient()
    client.load_host_keys(os.path.expanduser("~/.ssh/known_hosts"))
    client.connect(value("HOST"), int(value("PORT")), value("USER"), value("PASSWORD"),
                   timeout=10, allow_agent=False, look_for_keys=False)
    return client


def run(client, command):
    _, stdout, stderr = client.exec_command(command, timeout=45)
    content = stdout.read().decode()
    if stdout.channel.recv_exit_status():
        raise RuntimeError(stderr.read().decode()[:400] or "remote command failed")
    return content.strip()


def put(sftp, path, data, mode):
    new = path+".new"
    with sftp.file(new, "wb") as f:
        f.write(data)
    sftp.chmod(new, mode)
    sftp.posix_rename(new, path)


def install(args):
    pub = args.public.read_bytes()
    if not 1 <= args.port <= 65535 or not re.fullmatch(r"[\w .-]{1,40}", args.name):
        raise ValueError("invalid port or name")
    with connect(args.prefix) as client, client.open_sftp() as sftp:
        host = client.get_transport().sock.getpeername()[0]
        users = [int(run(client, "id -u -- "+shlex.quote(name))) for name in args.users.split(",")]
        print("Verified SSH host and submitter accounts", flush=True)
        run(client, """set -eu
test "$(id -u)" = 0
test -x /usr/bin/sudo
install -d -m 700 /etc/sudomcp
install -d -m 755 /opt/sudomcp
cd /etc/sudomcp
if ! test -e broker.key; then
    umask 077
    openssl req -x509 -newkey rsa:3072 -nodes -days 730 -sha256 -subj /CN=SudoMCP \
        -keyout broker.key -out broker.pem -addext extendedKeyUsage=serverAuth
fi
test -s broker.pem
if test -e /usr/local/bin/sudomcp; then test "$(readlink /usr/local/bin/sudomcp)" = /opt/sudomcp/sudomcp.py; fi""")
        instance = run(client, """if test -f /etc/sudomcp/config.json; then
/usr/bin/python3 -c 'import json;print(json.load(open("/etc/sudomcp/config.json"))["instance"])'
fi""") or uuid.uuid4().hex
        if uuid.UUID(instance).hex != instance:
            raise ValueError("invalid broker id")
        with sftp.file("/etc/sudomcp/broker.pem") as f:
            der = ssl.PEM_cert_to_DER_cert(f.read().decode())
        pin = hashlib.sha256(der).hexdigest()
        path = args.public.parent/(instance+".json")
        if path.exists() and json.loads(path.read_text())["pin"] != pin:
            raise RuntimeError("Server certificate changed. Verify and remove the old pairing before re-pairing.")
        config = dict(instance=instance, bind=host, port=args.port, submitUids=users,
                      rootUids=users, device=hashlib.sha256(pub).hexdigest())
        for file in ("sudomcp.py", "broker.py"):
            put(sftp, "/opt/sudomcp/"+file, (ROOT/"linux"/file).read_bytes(), 0o755)
        put(sftp, "/etc/sudomcp/device.pem", ssl.DER_cert_to_PEM_cert(pub).encode(), 0o600)
        put(sftp, "/etc/sudomcp/config.json", json.dumps(config).encode(), 0o600)
        put(sftp, "/etc/systemd/system/sudomcp.service", (ROOT/"deploy/sudomcp.service").read_bytes(), 0o644)
        print("Starting SudoMCP service", flush=True)
        print(run(client, """set -eu
ln -sfn /opt/sudomcp/sudomcp.py /usr/local/bin/sudomcp
systemctl daemon-reload
systemctl enable sudomcp
systemctl restart sudomcp
for i in $(seq 1 25); do if test -S /run/sudomcp/submit.sock; then break; fi; sleep .2; done
test -S /run/sudomcp/submit.sock
systemctl is-active sudomcp
/usr/local/bin/sudomcp list >/dev/null"""))
        record = dict(instance=instance, name=args.name, host=host, port=args.port, pin=pin,
                      thumbprint=hashlib.sha1(pub).hexdigest().upper())
        temp = path.with_suffix(".tmp")
        temp.write_text(json.dumps(record, ensure_ascii=False, indent=2), encoding="utf8")
        temp.replace(path)
        print("Paired", args.name, "at", path)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    for option in ("prefix", "name", "users"):
        parser.add_argument("--"+option, required=True)
    parser.add_argument("--port", type=int, required=True)
    parser.add_argument("--public", type=Path, required=True)
    install(parser.parse_args())
