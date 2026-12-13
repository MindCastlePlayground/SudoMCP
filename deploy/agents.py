"""Migrate existing MCP entries without rewriting unrelated configuration."""
import datetime
import json
import os
from pathlib import Path
import re
import sqlite3
import subprocess
import sys
import tomllib
import json5

STAMP = datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
BIN = r"C:\Program Files\SudoMCP\SudoMcp.Agent.exe"
OLD_BINS = ("PwshMcp.Agent.exe", "PwshMcp.Host.exe")
OLD_KEY = "pwsh"
NEW_KEY = "sudomcp"
NEW_NAME = "SudoMCP"
SUDO = "/usr/local/bin/sudomcp"
WINDOWS = {
    ".codex/config.toml": ("codex", "Codex"),
    ".claude.json": ("claude", "Claude Code"),
    ".gemini/settings.json": ("gemini", "Gemini CLI"),
    ".config/opencode/opencode.jsonc": ("opencode", "OpenCode"),
    ".grok/config.toml": ("grok", "Grok"),
}


def parse(path, raw):
    text = raw.decode("utf-8-sig")
    if path.endswith(".toml"):
        return tomllib.loads(text)["mcp_servers"]
    if path.endswith(".jsonc"):
        return json5.loads(text)["mcp"]
    return json.loads(text)["mcpServers"]


def command(config):
    cmd = config["command"]
    return cmd if isinstance(cmd, list) else [cmd, *config.get("args", [])]


def _quoted_token(text, start):
    """Return the end offset of a JSON/TOML quoted string, honoring escapes."""
    quote = text[start]
    escaped = False
    for i in range(start + 1, len(text)):
        ch = text[i]
        if escaped:
            escaped = False
        elif ch == "\\":
            escaped = True
        elif ch == quote:
            return i + 1
    raise ValueError("Unterminated config string")


def _object_end(text, start):
    depth = 0
    quote = None
    escaped = False
    line_comment = False
    block_comment = False
    for i in range(start, len(text)):
        ch = text[i]
        nxt = text[i + 1] if i + 1 < len(text) else ""
        if line_comment:
            if ch == "\n": line_comment = False
            continue
        if block_comment:
            if ch == "*" and nxt == "/": block_comment = False
            continue
        if quote:
            if escaped: escaped = False
            elif ch == "\\": escaped = True
            elif ch == quote: quote = None
            continue
        if ch in "'\"": quote = ch
        elif ch == "/" and nxt == "/": line_comment = True
        elif ch == "/" and nxt == "*": block_comment = True
        elif ch == "{": depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0: return i + 1
    raise ValueError("Unterminated config object")


def _replace_json_entry(path, text, root_key, parsed):
    if NEW_KEY in parsed:
        raise ValueError("Both old and new entry names exist in " + path)
    if OLD_KEY not in parsed:
        raise ValueError("Missing old entry in " + path)
    # Claude also stores project-level mcpServers objects before its global settings.
    candidates = []
    cfg = parsed[OLD_KEY]
    for match in re.finditer(r'"' + re.escape(root_key) + r'"\s*:\s*\{', text):
        start = match.end() - 1
        end = _object_end(text, start)
        for key in re.finditer(r'"' + OLD_KEY + r'"\s*:\s*\{', text[start:end]):
            a = start + key.end() - 1
            b = _object_end(text, a)
            decode = json5.loads if path.endswith(".jsonc") else json.loads
            if decode(text[a:b]) == cfg:
                candidates.append((start + key.start(), a, b))
    if len(candidates) != 1:
        raise ValueError("Expected one matching server definition in " + path)
    key_start, entry_start, entry_end = candidates[0]
    fragment = text[entry_start:entry_end]
    launcher = command(cfg)[0]
    command_prop = re.search(r'"command"\s*:\s*(\[\s*)?', fragment)
    if not command_prop: raise ValueError("Missing command field in " + path)
    value_start = command_prop.end()
    token_start = value_start
    while token_start < len(fragment) and fragment[token_start].isspace(): token_start += 1
    if fragment[token_start] == "[":
        token_start += 1
        while fragment[token_start].isspace(): token_start += 1
    token_end = _quoted_token(fragment, token_start)
    literal = fragment[token_start:token_end]
    decoded = json.loads(literal)
    if decoded != launcher: raise ValueError("Unexpected launcher text in " + path)
    if Path(decoded).name.lower() not in tuple(x.lower() for x in OLD_BINS):
        raise ValueError("Unexpected launcher in " + path)
    fragment = fragment[:token_start] + json.dumps(BIN) + fragment[token_end:]
    new_key = '"' + NEW_KEY + '"'
    key_token_end = key_start + len('"' + OLD_KEY + '"')
    return text[:key_start] + new_key + text[key_token_end:entry_start] + fragment + text[entry_end:]


def migrate_windows_text(path, raw, client, display):
    text = raw.decode("utf-8-sig")
    before = parse(path, raw)
    if path.endswith(".toml"):
        if NEW_KEY in before: raise ValueError("Both old and new entry names exist in " + path)
        if OLD_KEY not in before: raise ValueError("Missing old entry in " + path)
        section = re.search(r"(?m)^\[mcp_servers\." + OLD_KEY + r"\]\s*$", text)
        if not section: raise ValueError("Missing old entry text in " + path)
        next_section = re.search(r"(?m)^\[", text[section.end():])
        stop = section.end() + next_section.start() if next_section else len(text)
        part = text[section.start():stop]
        cfg = before[OLD_KEY]
        if Path(command(cfg)[0]).name.lower() not in tuple(x.lower() for x in OLD_BINS):
            raise ValueError("Unexpected launcher in " + path)
        part = part.replace("[mcp_servers."+OLD_KEY+"]", "[mcp_servers."+NEW_KEY+"]", 1)
        part, count = re.subn(r"""(?m)^(\s*command\s*=\s*)(?:"(?:\\.|[^"\\])*"|'[^']*')""",
                              lambda m: m.group(1) + json.dumps(BIN), part, count=1)
        if count != 1: raise ValueError("Unexpected command field in " + path)
        changed_text = text[:section.start()] + part + text[stop:]
    else:
        changed_text = _replace_json_entry(path, text, "mcp" if path.endswith(".jsonc") else "mcpServers", before)
    changed = changed_text.encode("utf-8-sig" if raw.startswith(b"\xef\xbb\xbf") else "utf-8")
    after = parse(path, changed)
    if NEW_KEY not in after or OLD_KEY in after or {k:v for k,v in before.items() if k != OLD_KEY} != {k:v for k,v in after.items() if k != NEW_KEY}:
        raise ValueError("Unexpected config diff in " + path)
    args = command(after[NEW_KEY])
    if args[0] != BIN or args[1:] != command(before[OLD_KEY])[1:]:
        raise ValueError("Unexpected migrated command in " + path)
    # Keep the existing client identity arguments while checking they still match the client contract.
    if args[1:] != ["mcp", "--client", client, "--display-name", display]:
        raise ValueError("Unexpected arguments in " + path)
    return changed, after[NEW_KEY]


def windows(verify=False):
    backup = Path(os.environ["LOCALAPPDATA"])/NEW_NAME/"backups"/STAMP
    planned = []
    for name, (client, display) in WINDOWS.items():
        file = (Path.home()/name).resolve()
        raw = file.read_bytes()
        entries = parse(name, raw)
        if verify:
            if OLD_KEY in entries or NEW_KEY not in entries:
                raise ValueError("Expected renamed entry in " + name)
            config = entries[NEW_KEY]
        else:
            changed, config = migrate_windows_text(name, raw, client, display)
            if raw != changed: planned.append((name, file, raw, changed))
        cmd = command(config)
        if cmd != [BIN, "mcp", "--client", client, "--display-name", display]:
            raise ValueError("Missing entry or incorrect identity for " + name)
        if not verify and not Path(cmd[0]).is_file():
            raise ValueError("Missing new launcher for " + name)
        if verify: probe(cmd, client)

    db = Path.home()/".cc-switch"/"cc-switch.db"
    with sqlite3.connect(db.as_uri()+"?mode=rw", uri=True, timeout=10) as conn:
        row = conn.execute("SELECT name,server_config FROM mcp_servers WHERE id=?",
                           (NEW_KEY if verify else OLD_KEY,)).fetchone()
        if row is None: raise ValueError("CC Switch entry is missing")
        if not verify and conn.execute("SELECT 1 FROM mcp_servers WHERE id=?", (NEW_KEY,)).fetchone():
            raise ValueError("CC Switch already has a SudoMCP entry")
        row_name, old = row
        entry = json.loads(old)
        if verify:
            if row_name != NEW_NAME or entry.get("command") != BIN or entry.get("args") != ["mcp", "--client", "isolated"]:
                raise ValueError("CC Switch entry does not match SudoMCP")
            print("CC Switch shared entry: SudoMCP, isolated")
            return
        if row_name != OLD_KEY or Path(entry["command"]).name.lower() not in tuple(x.lower() for x in OLD_BINS):
            raise ValueError("Unknown CC Switch entry")
        entry["command"] = BIN
        entry["args"] = ["mcp", "--client", "isolated"]
        backup.mkdir(parents=True)
        (backup/"cc-switch-pwsh.json").write_text(
            json.dumps({"id": OLD_KEY, "name": row_name, "server_config": old}, ensure_ascii=False), encoding="utf8")
        changed_files = []
        try:
            for name, file, raw, changed in planned:
                dest = backup/name
                dest.parent.mkdir(parents=True, exist_ok=True)
                dest.write_bytes(raw)
                if file.read_bytes() != raw:
                    raise RuntimeError("Configuration changed concurrently: " + name)
                tmp = file.with_name(file.name + ".sudomcp-" + STAMP)
                tmp.write_bytes(changed)
                tmp.replace(file)
                changed_files.append((file, raw))
                print("Updated", name)
            if conn.execute("UPDATE mcp_servers SET id=?,name=?,server_config=? WHERE id=? AND name=? AND server_config=?",
                            (NEW_KEY, NEW_NAME, json.dumps(entry, ensure_ascii=False), OLD_KEY, row_name, old)).rowcount != 1:
                raise RuntimeError("CC Switch entry changed concurrently")
        except Exception:
            for file, raw in reversed(changed_files):
                file.write_bytes(raw)
            raise
    print("Windows backup", backup)


def probe(cmd, name):
    messages = [{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18",
                  "capabilities":{},"clientInfo":{"name":name,"version":"1"}}},
                {"jsonrpc":"2.0","method":"notifications/initialized"},
                {"jsonrpc":"2.0","id":2,"method":"tools/list"},
                {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"env_info","arguments":{}}}]
    data = "".join(json.dumps(m)+"\n" for m in messages)
    r = subprocess.run(cmd,input=data,capture_output=True,encoding="utf8",timeout=20)
    replies = [json.loads(line)["result"] for line in r.stdout.splitlines()]
    if (r.returncode or len(replies)!=3 or replies[-1].get("isError") or
            replies[0]["serverInfo"]["name"] != NEW_NAME or
            not {"run", "status", "output", "cancel", "grants", "request_access", "session_reset",
                 "session_close", "context_set", "context_clear", "env_info", "admin_diagnose"}
            .issubset(tool["name"] for tool in replies[1]["tools"])):
        raise RuntimeError("MCP verification failed for "+name)
    print(name, replies[0]["serverInfo"]["version"], len(replies[1]["tools"]), "tools, env_info OK")


def dsh(verify=False):
    import yaml
    name = ".dsh/cordis.patch.yml"
    path = (Path.home()/name).resolve()
    raw = path.read_bytes()
    document = yaml.safe_load(raw)
    old = "mcp-" + OLD_KEY
    new = "mcp-" + NEW_KEY
    nodes = [item for patch in document for item in patch.get("insert", [])
             if item.get("id") in (old, new)]
    if len(nodes) != 1 or nodes[0]["name"] != "@deepseek-ai/dsh-mcp-client":
        raise ValueError("Unexpected DSH client definition")
    node = nodes[0]
    cfg = node["config"]
    expected = ["mcp", "--client", "dsh", "--display-name", "DeepSeek Harness"]
    if cfg["transport"] != "stdio" or cfg["args"] != expected:
        raise ValueError("Unexpected DSH transport or identity")
    if verify:
        if node["id"] != new or cfg["serverName"] != NEW_KEY or Path(cfg["command"]) != Path(BIN):
            raise ValueError("DSH migration incomplete")
        probe(command(cfg), "dsh")
        return
    if node["id"] != old or cfg["serverName"] != OLD_KEY or Path(cfg["command"]).name not in OLD_BINS:
        raise ValueError("Unexpected DSH launcher")
    changed = raw
    for a, b in (("id: " + old, "id: " + new), ("serverName: " + OLD_KEY, "serverName: " + NEW_KEY),
                 (cfg["command"], Path(BIN).as_posix())):
        if changed.count(a.encode()) != 1:
            raise ValueError("Ambiguous DSH entry")
        changed = changed.replace(a.encode(), b.encode(), 1)
    node["id"] = new
    cfg.update(serverName=NEW_KEY, command=Path(BIN).as_posix())
    if yaml.safe_load(changed) != document:
        raise ValueError("Unexpected changes to DSH settings")
    probe(command(cfg), "dsh")
    backup = Path(os.environ["LOCALAPPDATA"])/NEW_NAME/"backups"/STAMP/name
    backup.parent.mkdir(parents=True, exist_ok=True)
    backup.write_bytes(raw)
    if path.read_bytes() != raw:
        raise RuntimeError("DSH configuration changed concurrently")
    tmp = path.with_name(path.name + ".sudomcp-" + STAMP)
    tmp.write_bytes(changed)
    tmp.replace(path)
    if path.read_bytes() != changed:
        raise RuntimeError("DSH entry changed after migration")
    print("Updated", name, "backup", backup)


def linux():
    from install import connect, put, run
    import shlex
    with connect() as c, c.open_sftp() as s:
        backup = "/root/.sudomcp-backups/"+STAMP
        run(c, "install -d -m 700 "+backup)
        for name in (".codex/config.toml", ".grok/config.toml", ".config/opencode/opencode.jsonc"):
            path = "/root/"+name
            with s.file(path, "rb") as file:
                raw = file.read()
            env = parse(name,raw)
            if "sudomcp" not in env:
                if name.endswith(".toml"):
                    new = raw + b'\n[mcp_servers.sudomcp]\ncommand = "/usr/local/bin/sudomcp"\nargs = []\n'
                else:
                    new = re.sub(rb'("mcp"\s*:\s*\{)',rb'\1\n    "sudomcp": {"type":"local","command":["/usr/local/bin/sudomcp"],"enabled":true},',raw,count=1)
                after = parse(name,new)
                assert command(after.pop("sudomcp")) == [SUDO] and after == env
                put(s,backup+"/"+name.split("/")[0]+"-"+Path(name).name,raw,0o600)
                put(s,path,new,s.stat(path).st_mode & 0o777)
            with s.file(path, "rb") as file:
                assert command(parse(name,file.read())["sudomcp"]) == [SUDO]
            print("Configured", name)
        messages = [{"jsonrpc":"2.0","id":1,"method":"initialize"},
                    {"jsonrpc":"2.0","id":2,"method":"tools/list"},
                    {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"list","arguments":{}}}]
        data = "".join(json.dumps(m)+"\n" for m in messages)
        result = run(c,"printf '%s' "+shlex.quote(data)+" | "+SUDO)
        replies = [json.loads(line)["result"] for line in result.splitlines()]
        assert len(replies[1]["tools"]) == 5 and "jobs" in replies[2]["structuredContent"]
        print("Linux MCP OK, 5 tools, list OK. Backup",backup)


if __name__ == "__main__":
    try:
        if sys.argv[1:] == ["linux"]:
            linux()
        elif sys.argv[1:] == ["dsh"]:
            dsh()
        elif sys.argv[1:] == ["windows"]:
            windows()
            windows(True)
        elif sys.argv[1:] == ["verify"]:
            windows(True)
            if (Path.home()/".dsh/cordis.patch.yml").exists():
                dsh(True)
        else:
            raise SystemExit("agents.py linux|windows|dsh|verify")
    except Exception as e:
        # Config parse errors may include lines containing credentials.
        print("Migration failed:", type(e).__name__, "at line", e.__traceback__.tb_next.tb_lineno)
        sys.exit(1)
