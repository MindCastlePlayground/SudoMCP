import os
import tempfile
import time
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch
import uuid

import sys
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'linux'))
import broker


class BrokerTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.db = str(Path(self.tmp.name) / "tasks.db")
        self.uid = os.getuid() or 1000
        self.other_uid = self.uid + 1000
        self.device = "paired-device"
        self.cfg = {"instance": "test-instance", "device": self.device,
                    "submitUids": [self.uid], "rootUids": [self.uid]}
        self.b = broker.Broker(self.cfg, self.db)
        self.pwd_patch = patch.object(broker.pwd, "getpwuid", side_effect=self.account)
        self.pwd_patch.start()
        self.trusted_patch = patch.object(broker, "trusted")
        self.trusted_patch.start()

    def tearDown(self):
        self.pwd_patch.stop()
        self.trusted_patch.stop()
        self.b.db.close()
        self.tmp.cleanup()

    def account(self, uid):
        return SimpleNamespace(pw_name="testuser" if uid == self.uid else "other",
                               pw_uid=uid, pw_gid=uid, pw_dir=self.tmp.name)

    def submit(self, target="root", argv=None):
        return self.b.dispatch({"op": "submit", "argv": argv or ["/usr/bin/id", "-u"],
                                "target": target, "cwd": "/", "timeoutSeconds": 30,
                                "taskName": "test task", "description": "test request"}, uid=self.uid)

    def paired(self, op, job, **extra):
        return self.b.dispatch({"op": op, "instance": self.cfg["instance"],
                                "id": job["id"], **extra}, device=self.device)

    def test_submit_requires_registered_uid_and_owner_can_read_status(self):
        job = self.submit("self")
        self.assertEqual(job["status"], "queued")
        self.assertEqual(self.b.dispatch({"op": "status", "id": job["id"]}, uid=self.uid)["id"], job["id"])
        with self.assertRaisesRegex(ValueError, "UID not registered"):
            self.b.dispatch({"op": "status", "id": job["id"]}, uid=self.other_uid)
        with self.assertRaisesRegex(ValueError, "task unavailable"):
            self.b.get(job["id"], self.other_uid)

    def test_self_request_and_root_request_take_expected_approval_states(self):
        self.assertEqual(self.submit("self")["status"], "queued")
        self.assertEqual(self.submit("root")["status"], "needsApproval")

    def test_forged_approval_and_digest_tampering_are_rejected(self):
        job = self.submit()
        forged = {"op": "approve", "instance": self.cfg["instance"], "id": job["id"],
                  "digest": job["digest"], "decisionId": str(uuid.uuid4()), "seconds": 0}
        with self.assertRaisesRegex(ValueError, "unpaired instance"):
            self.b.dispatch(forged, device=None)
        forged["digest"] = "0" * 64
        with self.assertRaisesRegex(ValueError, "stale or changed request"):
            self.b.dispatch(forged, device=self.device)
        self.assertEqual(self.b.get(job["id"])["status"], "needsApproval")

    def test_approval_is_idempotent_but_decision_id_cannot_be_reused(self):
        job = self.submit()
        q = {"op": "approve", "instance": self.cfg["instance"], "id": job["id"],
             "digest": job["digest"], "decisionId": str(uuid.uuid4()), "seconds": 0}
        first = self.b.dispatch(q, device=self.device)
        second = self.b.dispatch(q, device=self.device)
        self.assertEqual(first["status"], "queued")
        self.assertEqual(second["id"], first["id"])
        changed = dict(q, seconds=20)
        with self.assertRaisesRegex(ValueError, "decision already used"):
            self.b.dispatch(changed, device=self.device)

    def test_deny_and_expired_requests(self):
        job = self.submit()
        denied = self.paired("deny", job, digest=job["digest"], decisionId=str(uuid.uuid4()), seconds=0)
        self.assertEqual(denied["status"], "rejected")
        stale = self.submit()
        stale["deadline"] = time.time() - 1
        self.b.save(stale, "needsApproval")
        q = {"op": "approve", "instance": self.cfg["instance"], "id": stale["id"],
             "digest": stale["digest"], "decisionId": str(uuid.uuid4()), "seconds": 0}
        with self.assertRaisesRegex(ValueError, "request expired"):
            self.b.dispatch(q, device=self.device)

    def test_grant_is_scoped_and_expires(self):
        job = self.submit()
        approved = self.paired("approve", job, digest=job["digest"],
                               decisionId=str(uuid.uuid4()), seconds=60)
        self.assertEqual(approved["status"], "queued")
        matching = self.submit()
        self.assertEqual(matching["status"], "queued")
        self.assertEqual(matching["grantId"], job["id"])
        other = self.submit(argv=["/usr/bin/id", "-g"])
        self.assertEqual(other["status"], "needsApproval")
        self.b.db.execute("UPDATE grants SET until=? WHERE id=?", (time.time() - 1, job["id"]))
        self.b.db.commit()
        expired = self.submit()
        self.assertEqual(expired["status"], "needsApproval")

    def test_revoke_and_restart_mark_running_jobs_unknown(self):
        job = self.submit()
        approved = self.paired("approve", job, digest=job["digest"],
                               decisionId=str(uuid.uuid4()), seconds=60)
        self.paired("revoke", approved)
        self.assertEqual(self.b.get(approved["id"])["status"], "expired")
        self.assertFalse(self.b.grant(job["id"]))
        running = self.submit("self")
        self.b.save(running, "running")
        self.b.db.commit()
        self.b.db.close()
        self.b = broker.Broker(self.cfg, self.db)
        self.assertEqual(self.b.get(running["id"])["status"], "outcomeUnknown")


if __name__ == "__main__":
    unittest.main()
