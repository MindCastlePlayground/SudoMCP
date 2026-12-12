#!/usr/bin/env python3
"""Small standard-library client for the SudoMCP Linux Broker."""
from __future__ import annotations

import argparse
import json
import os
import socket
import sys
from typing import Any, Callable

SOCKET_PATH = "/run/sudomcp/submit.sock"
PROTOCOL_VERSION = "2024-11-05"
AGENT_HINT = (
    "Submit privileged work through SudoMCP and wait for human approval. "
    "Pass an executable and argv separately; never put secrets in command arguments. "
    "Poll status/output by the returned task id, and explain why elevated access is needed."
)
MAX_MESSAGE = 4 * 1024 * 1024


class ClientError(Exception):
    pass


def broker_request(request: dict[str, Any], *, path: str = SOCKET_PATH,
                   socket_factory: Callable[..., Any] = socket.socket) -> dict[str, Any]:
    """Send one newline-delimited request and parse one response."""
    payload = json.dumps(request, ensure_ascii=False, separators=(",", ":")).encode("utf-8") + b"\n"
    conn = None
    try:
        # The fallback constant also lets injected test connections run on Windows.
        family = getattr(socket, "AF_UNIX", 1)
        conn = socket_factory(family, socket.SOCK_STREAM)
        conn.settimeout(30)
        conn.connect(path)
        conn.sendall(payload)
        chunks = bytearray()
        while len(chunks) <= MAX_MESSAGE:
            part = conn.recv(min(65536, MAX_MESSAGE + 1 - len(chunks)))
            if not part:
                break
            chunks.extend(part)
            if b"\n" in part:
                break
        if len(chunks) > MAX_MESSAGE:
            raise ClientError("Broker response exceeds the size limit")
        line = bytes(chunks).split(b"\n", 1)[0]
        if not line:
            raise ClientError("Broker closed the connection without a response")
        try:
            response = json.loads(line.decode("utf-8"))
        except (UnicodeDecodeError, json.JSONDecodeError):
            raise ClientError("Broker returned an invalid JSON response") from None
        if not isinstance(response, dict) or not isinstance(response.get("ok"), bool):
            raise ClientError("Broker returned an invalid response envelope")
        if response["ok"] is False:
            message = response.get("error")
            raise ClientError(message if isinstance(message, str) and message else "Broker request failed")
        result = response.get("result")
        if not isinstance(result, dict):
            raise ClientError("Broker response is missing a result object")
        return result
    except ClientError:
        raise
    except (OSError, TimeoutError) as exc:
        # Exception text may contain local details; expose only a concise class-based error.
        raise ClientError(f"Cannot communicate with the SudoMCP Broker ({type(exc).__name__})") from None
    finally:
        if conn is not None:
            try:
                conn.close()
            except OSError:
                pass


def make_request(op: str, **params: Any) -> dict[str, Any]:
    if op == "submit":
        argv = params.get("argv")
        if not isinstance(argv, list) or not argv or not all(isinstance(x, str) for x in argv):
            raise ClientError("submit requires a non-empty argv array of strings")
        if not argv[0].startswith("/"):
            raise ClientError("the executable path must be absolute")
        target = params.get("target", "root")
        if target not in ("root", "self"):
            raise ClientError("target must be root or self")
        cwd = params.get("cwd", "/")
        if not isinstance(cwd, str) or not cwd.startswith("/"):
            raise ClientError("cwd must be an absolute path")
        timeout = params.get("timeoutSeconds", 60)
        if isinstance(timeout, bool) or not isinstance(timeout, int) or timeout < 1:
            raise ClientError("timeoutSeconds must be a positive integer")
        name, desc = params.get("taskName"), params.get("description")
        if not isinstance(name, str) or not name.strip() or not isinstance(desc, str) or not desc.strip():
            raise ClientError("taskName and description are required")
        return {"op": op, "argv": argv, "target": target, "cwd": cwd,
                "timeoutSeconds": timeout, "taskName": name, "description": desc}
    if op in ("status", "output", "cancel"):
        task_id = params.get("id")
        if not isinstance(task_id, str) or not task_id:
            raise ClientError(f"{op} requires an id")
        request = {"op": op, "id": task_id}
        if op == "output":
            cursor = params.get("cursor", 0)
            if isinstance(cursor, bool) or not isinstance(cursor, int) or cursor < 0:
                raise ClientError("cursor must be a non-negative integer")
            request["cursor"] = cursor
        return request
    if op == "list":
        return {"op": op}
    raise ClientError(f"unknown operation: {op}")


def _tool_schema(op: str) -> dict[str, Any]:
    string = {"type": "string"}
    schemas: dict[str, dict[str, Any]] = {
        "submit": {"type": "object", "properties": {
            "argv": {"type": "array", "items": string, "minItems": 1},
            "target": {"type": "string", "enum": ["root", "self"], "default": "root"},
            "cwd": {"type": "string", "default": "/"},
            "timeoutSeconds": {"type": "integer", "minimum": 1, "default": 60},
            "taskName": string, "description": string},
            "required": ["argv", "taskName", "description"], "additionalProperties": False},
        "status": {"type": "object", "properties": {"id": string}, "required": ["id"], "additionalProperties": False},
        "output": {"type": "object", "properties": {"id": string, "cursor": {"type": "integer", "minimum": 0}}, "required": ["id"], "additionalProperties": False},
        "cancel": {"type": "object", "properties": {"id": string}, "required": ["id"], "additionalProperties": False},
        "list": {"type": "object", "properties": {}, "additionalProperties": False},
    }
    return schemas[op]


TOOLS = [{"name": op, "description": f"SudoMCP {op} operation.", "inputSchema": _tool_schema(op)}
         for op in ("submit", "status", "output", "cancel", "list")]


def serve_stdio(inp: Any = sys.stdin, out: Any = sys.stdout,
                broker: Callable[[dict[str, Any]], dict[str, Any]] = broker_request) -> None:
    """Serve newline-delimited JSON-RPC MCP messages on stdio."""
    for raw in inp:
        if len(raw.encode("utf-8")) > MAX_MESSAGE:
            continue
        try:
            message = json.loads(raw)
            if not isinstance(message, dict):
                continue
            method, mid = message.get("method"), message.get("id")
            if not isinstance(method, str):
                continue
            params = message.get("params") or {}
            if not isinstance(params, dict):
                params = {}
            result: Any = None
            error: dict[str, Any] | None = None
            if method == "initialize":
                version = params.get("protocolVersion")
                result = {"protocolVersion": version if version in ("2025-03-26", "2025-06-18", "2025-11-25") else PROTOCOL_VERSION, "capabilities": {"tools": {"listChanged": False}},
                          "serverInfo": {"name": "SudoMCP", "version": "1.0.0"}, "instructions": AGENT_HINT}
            elif method == "notifications/initialized" or method == "notifications/cancelled":
                continue
            elif method == "ping":
                result = {}
            elif method == "tools/list":
                result = {"tools": TOOLS}
            elif method == "tools/call":
                name = params.get("name")
                args = params.get("arguments") or {}
                try:
                    if not isinstance(name, str) or not isinstance(args, dict):
                        raise ClientError("tools/call requires a tool name and object arguments")
                    request = make_request(name, **args)
                    value = broker(request)
                    result = {"content": [{"type": "text", "text": json.dumps(value, ensure_ascii=False)}], "structuredContent": value}
                except (ClientError, TypeError) as exc:
                    result = {"content": [{"type": "text", "text": str(exc)}], "isError": True}
            else:
                error = {"code": -32601, "message": "Method not found"}
            if "id" not in message:
                continue
            response = {"jsonrpc": "2.0", "id": mid}
            if error is not None:
                response["error"] = error
            else:
                response["result"] = result
            out.write(json.dumps(response, ensure_ascii=False, separators=(",", ":")) + "\n")
            out.flush()
        except (json.JSONDecodeError, UnicodeError):
            continue


def _cli_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(prog="sudomcp", description="Submit and inspect tasks through the SudoMCP Linux Broker")
    sub = parser.add_subparsers(dest="command", required=True)
    submit = sub.add_parser("submit", help="request approval and submit an executable")
    submit.add_argument("--task-name", required=True)
    submit.add_argument("--description", required=True)
    submit.add_argument("--target", choices=("root", "self"), default="root")
    submit.add_argument("--cwd", default="/")
    submit.add_argument("--timeout", type=int, default=60)
    submit.add_argument("argv", nargs=argparse.REMAINDER, help="-- /absolute/executable [args...]")
    for op in ("status", "output", "cancel"):
        command = sub.add_parser(op)
        command.add_argument("id")
        if op == "output":
            command.add_argument("--cursor", type=int, default=0)
    sub.add_parser("list")
    return parser


def main(argv: list[str] | None = None) -> int:
    if not (sys.argv[1:] if argv is None else argv):
        serve_stdio()
        return 0
    parser = _cli_parser()
    args = parser.parse_args(argv)
    try:
        if args.command == "submit":
            command_argv = args.argv[1:] if args.argv and args.argv[0] == "--" else args.argv
            if not command_argv:
                raise ClientError("submit requires -- /absolute/executable [args...]")
            request = make_request("submit", argv=command_argv, target=args.target, cwd=args.cwd,
                                   timeoutSeconds=args.timeout, taskName=args.task_name, description=args.description)
        elif args.command == "output":
            request = make_request("output", id=args.id, cursor=args.cursor)
        elif args.command in ("status", "cancel"):
            request = make_request(args.command, id=args.id)
        else:
            request = make_request("list")
        result = broker_request(request)
        print(json.dumps(result, ensure_ascii=False, indent=2))
        return 0
    except ClientError as exc:
        print(f"sudomcp: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
