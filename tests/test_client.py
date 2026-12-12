import io
import json
import unittest
import subprocess
import sys

from linux import sudomcp


class EntryTests(unittest.TestCase):
    def test_empty_argv_starts_mcp(self):
        reply = subprocess.run([sys.executable, sudomcp.__file__],
                               input='{"jsonrpc":"2.0","id":1,"method":"initialize"}\n',
                               capture_output=True, text=True, check=True, timeout=5)
        self.assertEqual(json.loads(reply.stdout)["result"]["serverInfo"]["name"], "SudoMCP")


class FakeSocket:
    def __init__(self, response):
        self.response = response
        self.sent = b""
        self.connected = None

    def settimeout(self, value):
        self.timeout = value

    def connect(self, path):
        self.connected = path

    def sendall(self, data):
        self.sent += data

    def recv(self, size):
        data, self.response = self.response[:size], self.response[size:]
        return data

    def close(self):
        pass


class ClientTests(unittest.TestCase):
    def test_broker_request_sends_one_json_line_and_reads_result(self):
        fake = FakeSocket(b'{"ok":true,"result":{"id":"t1","status":"NeedsApproval"}}\n')
        result = sudomcp.broker_request({"op": "list"}, socket_factory=lambda *_: fake)
        self.assertEqual(result["id"], "t1")
        self.assertEqual(fake.connected, sudomcp.SOCKET_PATH)
        self.assertEqual(json.loads(fake.sent), {"op": "list"})
        self.assertTrue(fake.sent.endswith(b"\n"))

    def test_broker_error_is_returned_as_client_error(self):
        fake = FakeSocket(b'{"ok":false,"error":"not authorized"}\n')
        with self.assertRaisesRegex(sudomcp.ClientError, "not authorized"):
            sudomcp.broker_request({"op": "list"}, socket_factory=lambda *_: fake)

    def test_submit_validation_and_flat_protocol_shape(self):
        req = sudomcp.make_request("submit", argv=["/usr/bin/id", "-u"], taskName="whoami",
                                   description="check identity")
        self.assertEqual(req, {"op": "submit", "argv": ["/usr/bin/id", "-u"], "target": "root",
                               "cwd": "/", "timeoutSeconds": 60, "taskName": "whoami",
                               "description": "check identity"})
        with self.assertRaises(sudomcp.ClientError):
            sudomcp.make_request("submit", argv=["id"], taskName="x", description="y")

    def test_mcp_initialize_and_tool_call(self):
        requests = [
            {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}},
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            {"jsonrpc": "2.0", "id": 2, "method": "tools/call", "params": {
                "name": "status", "arguments": {"id": "abc"}}},
        ]
        seen = []
        def fake_broker(req):
            seen.append(req)
            return {"id": "abc", "status": "Running"}
        out = io.StringIO()
        sudomcp.serve_stdio(io.StringIO("\n".join(json.dumps(x) for x in requests) + "\n"), out, fake_broker)
        messages = [json.loads(line) for line in out.getvalue().splitlines()]
        self.assertEqual(len(messages), 2)
        self.assertIn("instructions", messages[0]["result"])
        self.assertEqual(messages[1]["result"]["structuredContent"]["status"], "Running")
        self.assertEqual(seen, [{"op": "status", "id": "abc"}])

    def test_tool_validation_is_reported_as_tool_error(self):
        msg = {"jsonrpc": "2.0", "id": 8, "method": "tools/call", "params": {
            "name": "output", "arguments": {"id": "x", "cursor": -1}}}
        out = io.StringIO()
        sudomcp.serve_stdio(io.StringIO(json.dumps(msg) + "\n"), out, lambda _: self.fail("broker called"))
        result = json.loads(out.getvalue())["result"]
        self.assertTrue(result["isError"])


if __name__ == "__main__":
    unittest.main()
