#!/usr/bin/env python3
"""Linux-side approval authority. One event loop owns every state transition."""
import asyncio
import contextlib
import hashlib
import json
import logging
import os
from pathlib import Path
import pwd
import signal
import socket
import sqlite3
import ssl
import struct
import time
import uuid

from sudomcp import make_request, ClientError

ETC = Path("/etc/sudomcp")
SOCKET = "/run/sudomcp/submit.sock"
DB = "/var/lib/sudomcp/tasks.db"
LIVE = ("needsApproval", "queued", "running")
LIMIT = 512 * 1024
TTL = 900


def encode(data):
    return json.dumps(data, ensure_ascii=False, separators=(",", ":"), sort_keys=True).encode()


def digest(data):
    return hashlib.sha256(encode(data)).hexdigest()


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def trusted(path):
    """Do not run a user-replaceable executable or use a writable root cwd."""
    real = Path(path).resolve(strict=True)
    for part in (real, *real.parents):
        st = part.stat()
        require(st.st_uid == 0 and not st.st_mode & 0o022, "root requires an administrator-controlled path")
    require(str(real) == os.path.normpath(path), "use canonical root paths without symlinks")


def check_policy(uid, request, cfg):
    require(uid in cfg["submitUids"], "submitter not registered")
    root = request["target"] == "root" or uid == 0
    if root:
        require(uid in cfg["rootUids"], "root not allowed for this UID")
        trusted(request["argv"][0])
        trusted(request["cwd"])
    require(1 <= request["timeoutSeconds"] <= 3600, "timeout outside policy")
    require(len(encode(request)) <= 16384 and len(request["taskName"]) <= 160
            and len(request["description"]) <= 1000, "request too long")
    require(all("\x00" not in s for s in [*request["argv"], request["cwd"]]), "invalid argument")
    require(not any(ord(c) < 32 or 0x202a <= ord(c) <= 0x202e or 0x2066 <= ord(c) <= 0x2069
                    for c in request["taskName"] + request["description"] + request["cwd"]),
            "control characters in request metadata")


class Broker:
    def __init__(self, cfg, db=DB):
        self.cfg = cfg
        self.db = sqlite3.connect(db)
        self.db.executescript("""
        PRAGMA journal_mode=WAL;
        CREATE TABLE IF NOT EXISTS tasks(
            id TEXT PRIMARY KEY, uid INT, created REAL, state TEXT, data TEXT,
            stdout TEXT DEFAULT '', stderr TEXT DEFAULT '');
        CREATE TABLE IF NOT EXISTS grants(id TEXT PRIMARY KEY, scope TEXT, until REAL, device TEXT);
        CREATE TABLE IF NOT EXISTS decisions(id TEXT PRIMARY KEY, fingerprint TEXT, created REAL);
        """)
        self.processes = {}
        self.workers = set()
        self.slots = asyncio.Semaphore(4)
        self.revision = uuid.uuid4().hex
        with self.db:
            self.db.execute("DELETE FROM grants WHERE device<>?", (cfg["device"],))
            for (raw,) in self.db.execute("SELECT data FROM tasks WHERE state='running'").fetchall():
                self.save(json.loads(raw), "outcomeUnknown")
            self.expire()

    def save(self, job, state):
        job.update(status=state, updated=time.time())
        self.db.execute("""INSERT INTO tasks(id,uid,created,state,data) VALUES(?,?,?,?,?)
            ON CONFLICT(id) DO UPDATE SET state=excluded.state,data=excluded.data""",
                        (job["id"], job["uid"], job["created"], state, encode(job).decode()))
        self.revision = uuid.uuid4().hex
        return job

    def get(self, key, uid=None):
        row = self.db.execute("SELECT data FROM tasks WHERE id=?", (key,)).fetchone()
        require(row, "task unavailable")
        job = json.loads(row[0])
        require(uid is None or uid == job["uid"], "task unavailable")
        return job

    def expire(self):
        now = time.time()
        for (raw,) in self.db.execute("SELECT data FROM tasks WHERE state IN ('needsApproval','queued')").fetchall():
            j = json.loads(raw)
            if j["deadline"] <= now or (j.get("grantId") and not self.grant(j["grantId"])):
                self.save(j, "expired")
        if self.db.execute("DELETE FROM grants WHERE until<=?", (now,)).rowcount:
            self.revision = uuid.uuid4().hex

    def grant(self, key):
        return self.db.execute("SELECT 1 FROM grants WHERE id=? AND until>?", (key, time.time())).fetchone()

    def history(self, uid=None):
        rows = self.db.execute("""SELECT data FROM tasks WHERE (? IS NULL OR uid=?)
            ORDER BY state IN ('needsApproval','queued','running') DESC,created DESC LIMIT 128""", (uid, uid))
        return [json.loads(raw) for (raw,) in rows]

    def submit(self, uid, data):
        request = make_request(**data)
        if request["target"] == "root" or uid == 0:
            require(uid in self.cfg["rootUids"], "root not allowed for this UID")
            # Pin the canonical paths before hashing and displaying the request.
            request["argv"][0] = str(Path(request["argv"][0]).resolve(strict=True))
            request["cwd"] = str(Path(request["cwd"]).resolve(strict=True))
        check_policy(uid, request, self.cfg)
        count, = self.db.execute("SELECT count(*) FROM tasks WHERE state IN ('needsApproval','queued','running')").fetchone()
        require(count < 64, "queue full")
        now = time.time()
        j = dict(request, id=uuid.uuid4().hex, uid=uid, user=pwd.getpwuid(uid).pw_name,
                 created=now, deadline=now+TTL, instance=self.cfg["instance"])
        j["digest"] = digest(j)
        j["scope"] = digest([uid, j["target"], j["argv"], j["cwd"], j["timeoutSeconds"]])
        active = self.db.execute("SELECT id,device FROM grants WHERE scope=? AND until>? ORDER BY until DESC LIMIT 1",
                                 (j["scope"], now)).fetchone()
        if active:
            j.update(grantId=active[0], device=active[1], approved=now)
        return self.save(j, "queued" if active or (j["target"] == "self" and uid != 0) else "needsApproval")

    def decide(self, j, q, device):
        key = str(uuid.UUID(q["decisionId"]))
        fingerprint = digest([device, q])
        old = self.db.execute("SELECT fingerprint FROM decisions WHERE id=?", (key,)).fetchone()
        if old:
            require(old[0] == fingerprint, "decision already used")
            return j
        require(j["deadline"] > time.time(), "request expired")
        require(j["status"] == "needsApproval" and j["digest"] == q["digest"], "stale or changed request")
        seconds = q.get("seconds", 0)
        require(type(seconds) is int and 0 <= seconds <= 86400, "invalid grant duration")
        j.update(device=device, decisionId=key, decided=time.time())
        self.db.execute("INSERT INTO decisions VALUES(?,?,?)", (key, fingerprint, time.time()))
        if q["op"] == "deny":
            return self.save(j, "rejected")
        check_policy(j["uid"], make_request(**j), self.cfg)
        if seconds:
            j.update(grantId=j["id"], until=time.time()+seconds)
            self.db.execute("INSERT INTO grants VALUES(?,?,?,?)", (j["id"], j["scope"], j["until"], device))
        j.update(approved=time.time(), automatic=q.get("automatic") is True)
        return self.save(j, "queued")

    def dispatch(self, q, uid=None, device=None):
        require(isinstance(q, dict), "invalid request")
        op = q["op"]
        if uid is not None:
            require(uid in self.cfg["submitUids"], "UID not registered")
            require(op in ("submit", "list", "status", "output", "cancel"), "operation not permitted")
        else:
            require(device == self.cfg["device"] and q["instance"] == self.cfg["instance"], "unpaired instance")
            require(op in ("snapshot", "approve", "deny", "cancel", "output", "revoke", "status"), "operation not permitted")
        with self.db:
            self.expire()
        with self.db:
            if op == "submit":
                return self.submit(uid, q)
            if op == "list":
                return {"jobs": self.history(uid)}
            if op == "snapshot":
                result = {"instance": self.cfg["instance"], "revision": self.revision}
                if q.get("revision") != self.revision:
                    result["jobs"] = self.history()
                    result["grants"] = [self.get(k) for k, in self.db.execute("SELECT id FROM grants")]
                return result
            j = self.get(q["id"], uid)
            if op in ("approve", "deny"):
                return self.decide(j, q, device)
            if op == "revoke":
                require(self.db.execute("DELETE FROM grants WHERE id=?", (j["id"],)).rowcount, "grant inactive")
                self.revision = uuid.uuid4().hex
                self.expire()
            if op == "cancel" and j["status"] in LIVE:
                if j["status"] == "running":
                    self.processes[j["id"]].set()
                    return dict(j, cancelling=True)
                return self.save(j, "cancelled")
            if op == "output":
                pos = q.get("cursor", 0)
                require(type(pos) is int and pos >= 0, "invalid cursor")
                out, err = self.db.execute("SELECT stdout,stderr FROM tasks WHERE id=?", (j["id"],)).fetchone()
                chunk = out[pos:pos+65536]
                return dict(id=j["id"], status=j["status"], output=chunk, cursor=pos+len(chunk),
                            error=err if pos == 0 else "", truncated=j.get("truncated", False), exitCode=j.get("exitCode"))
            return j

    async def execute(self, key):
        async with self.slots:
            with self.db:
                self.expire()
                j = self.get(key)
                if j["status"] != "queued":
                    return
                try:
                    check_policy(j["uid"], make_request(**j), self.cfg)
                    if "device" in j:
                        require(j["device"] == self.cfg["device"], "approver revoked")
                    account = pwd.getpwuid(0 if j["target"] == "root" else j["uid"])
                    require(j["user"] == pwd.getpwuid(j["uid"]).pw_name, "UID reassigned")
                except (ValueError, OSError, KeyError, ClientError):
                    self.save(j, "expired")
                    return
                cancel = self.processes[key] = asyncio.Event()
                j["started"] = time.time()
                self.save(j, "running")
            proc = None
            data = [bytearray(), bytearray()]
            async def capture(pipe, i):
                while buf := await pipe.read(16384):
                    n = max(0, LIMIT-len(data[i]))
                    data[i].extend(buf[:n])
                    if len(buf) > n:
                        j["truncated"] = True
            try:
                env = dict(HOME=account.pw_dir, USER=account.pw_name, LOGNAME=account.pw_name,
                           PATH="/usr/sbin:/usr/bin:/sbin:/bin", LANG="C.UTF-8")
                argv = j["argv"]
                if account.pw_uid == 0:
                    argv = ["/usr/bin/sudo", "-n", "-u", "root", "--", *argv]
                proc = await asyncio.create_subprocess_exec(*argv, cwd=j["cwd"], env=env,
                    stdin=asyncio.subprocess.DEVNULL, stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.PIPE,
                    user=account.pw_uid, group=account.pw_gid, extra_groups=os.getgrouplist(account.pw_name, account.pw_gid),
                    start_new_session=True, umask=0o077)
                finished = asyncio.gather(proc.wait(), capture(proc.stdout, 0), capture(proc.stderr, 1))
                stop = asyncio.create_task(cancel.wait())
                await asyncio.wait([finished, stop], timeout=j["timeoutSeconds"], return_when=asyncio.FIRST_COMPLETED)
                if not finished.done():
                    j["timedOut"] = not cancel.is_set()
                    with contextlib.suppress(ProcessLookupError):
                        os.killpg(proc.pid, signal.SIGTERM)
                    await asyncio.wait([finished], timeout=1)
                    if not finished.done():
                        with contextlib.suppress(ProcessLookupError):
                            os.killpg(proc.pid, signal.SIGKILL)
                stop.cancel()
                await asyncio.wait_for(finished, 5)
                j["exitCode"] = proc.returncode
                state = ("failed" if j.get("timedOut") else "cancelled" if cancel.is_set()
                         else "succeeded" if proc.returncode == 0 else "failed")
            except Exception as exc:
                state = "outcomeUnknown" if proc else "failed"
                data[1].extend(type(exc).__name__.encode())
            finally:
                self.processes.pop(key, None)
            with self.db:
                self.db.execute("UPDATE tasks SET stdout=?,stderr=? WHERE id=?",
                                (*[b.decode("utf-8", "replace") for b in data], key))
                self.save(j, state)

    async def schedule(self):
        last = 0
        while True:
            with self.db:
                self.expire()
                if time.time()-last > 300:
                    last = time.time()
                    self.db.execute("""DELETE FROM tasks WHERE state NOT IN ('needsApproval','running','queued')
                        AND id NOT IN (SELECT id FROM grants) AND (created<? OR id NOT IN
                        (SELECT id FROM tasks ORDER BY created DESC LIMIT 1024))""", (last-30*86400,))
                    self.db.execute("DELETE FROM decisions WHERE created<?", (last-30*86400,))
            running = {task.get_name() for task in self.workers}
            for key, in self.db.execute("SELECT id FROM tasks WHERE state='queued'"):
                if key not in running:
                    task = asyncio.create_task(self.execute(key), name=key)
                    self.workers.add(task)
                    task.add_done_callback(self.workers.discard)
            await asyncio.sleep(.2)

    async def handle(self, reader, writer):
        try:
            tls = writer.get_extra_info("ssl_object")
            if tls:
                device = hashlib.sha256(tls.getpeercert(binary_form=True)).hexdigest()
                require(device == self.cfg["device"], "device not paired")
                uid = None
            else:
                peer = writer.get_extra_info("socket").getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12)
                _, uid, _ = struct.unpack("iII", peer)
                device = None
            line = await asyncio.wait_for(reader.readline(), 5)
            result = self.dispatch(json.loads(line), uid, device)
            reply = dict(ok=True, result=result)
        except (ValueError, ClientError) as exc:
            reply = dict(ok=False, error=str(exc)[:180])
        except (TimeoutError, KeyError, TypeError, OSError, RecursionError):
            reply = dict(ok=False, error="invalid request or inaccessible path")
        except Exception as exc:
            logging.error("Request failed: %s", type(exc).__name__)
            reply = dict(ok=False, error="broker failure")
        try:
            writer.write(encode(reply)+b"\n")
            await asyncio.wait_for(writer.drain(), 5)
        finally:
            writer.close()


async def main():
    os.umask(0o077)
    cfg = json.loads((ETC/"config.json").read_text())
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.minimum_version = ssl.TLSVersion.TLSv1_2
    ctx.load_cert_chain(ETC/"broker.pem", ETC/"broker.key")
    ctx.load_verify_locations(cafile=str(ETC/"device.pem"))
    ctx.verify_mode = ssl.CERT_REQUIRED
    broker = Broker(cfg)
    Path(SOCKET).unlink(missing_ok=True)
    local = await asyncio.start_unix_server(broker.handle, SOCKET)
    os.chmod(SOCKET, 0o666)  # SO_PEERCRED and the administrator's UID lists authorize each operation.
    remote = await asyncio.start_server(broker.handle, cfg["bind"], cfg["port"], ssl=ctx, ssl_handshake_timeout=5)
    async with local, remote:
        await broker.schedule()


if __name__ == "__main__":
    asyncio.run(main())
