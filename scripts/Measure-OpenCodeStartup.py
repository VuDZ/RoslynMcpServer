"""Inspect a fresh OpenCode run through a loopback-only synthetic model. Python 3.10+."""
import argparse
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


def measure(args, home):
    result = {"profile": args.profile, "mode": args.mode}

    def mark(name):
        result.setdefault(name, round((time.perf_counter() - start) * 1000, 1))

    class Provider(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_POST(self):
            received = time.perf_counter()
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            tools = {item["function"]["name"] for item in body.get("tools", [])}
            messages = "\n".join(str(m["content"]) for m in body.get("messages", [])
                                 if m.get("role") in ("system", "developer"))
            instructions = all(name in messages for name in ("find_symbol_definition", "find_usages", "search_code", "load_workspace"))
            if "first_ms" not in result:
                result["first_ms"] = round((received - start) * 1000, 1)
                result["first_instructions"] = instructions
                result["first_execute"] = "execute" in tools
                result["first_code_hint"] = 'tools["roslyn"]' in messages or "tools.roslyn" in messages
                result["first_direct"] = "roslyn_find_usages" in tools
            probe = False
            if tools and "request_ms" not in result:
                result["request_ms"] = round((received - start) * 1000, 1)
                result["instructions"] = instructions
                result["direct"] = "roslyn_find_usages" in tools
                result["execute"] = "execute" in tools
                probe = args.mode == "code" and result["execute"]
            elif tools and args.mode == "code":
                reply = json.dumps([m for m in body["messages"] if m.get("role") == "tool"])
                result["discovered"] = "roslyn" in reply.lower() and "find_usages" in reply

            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Connection", "close")
            self.end_headers()

            def send(delta, finish=None):
                data = dict(id="chatcmpl-probe", object="chat.completion.chunk", created=int(time.time()),
                            model="probe", choices=[dict(index=0, delta=delta, finish_reason=finish)])
                self.wfile.write(("data: " + json.dumps(data) + "\n\n").encode())

            if probe:
                function = dict(name="execute", arguments=json.dumps({"code": "return await search('find_usages')"}))
                send(dict(role="assistant", tool_calls=[dict(index=0, id="probe", type="function", function=function)]))
                send({}, "tool_calls")
            else:
                send(dict(role="assistant", content="Done"))
                send({}, "stop")
            self.wfile.write(b"data: [DONE]\n\n")

    work = home / "work"
    work.mkdir()
    env = {k: v for k, v in os.environ.items() if not k.startswith(("OPENCODE_", "ROSLYN_MCP_", "MCP_"))}
    for key in ("DATA", "CONFIG", "STATE", "CACHE"):
        env["XDG_" + key + "_HOME"] = str(home / key)
    env.pop("OPENROUTER_API_KEY", None)
    env.update(OPENCODE_LOG_LEVEL="debug", OPENCODE_DB=str(home / "probe.sqlite"), LOCAL_PROBE_KEY="local-only",
               OPENCODE_DISABLE_AUTOUPDATE="1", OPENCODE_DISABLE_DEFAULT_PLUGINS="1",
               HOME=str(home), USERPROFILE=str(home))
    config = home / "CONFIG/opencode/opencode.json"
    config.parent.mkdir(parents=True)
    command = [str(args.server.resolve())]
    if args.stall:
        command = [sys.executable, "-c", "import time; time.sleep(6)"]
        result["stall"] = True
    elif args.server.suffix.lower() == ".dll":
        command.insert(0, "dotnet")
    mcp = dict(type="local", command=command, environment={
        "ROSLYN_MCP_HOME": str(home / "server"), "ROSLYN_MCP_TOOL_PROFILE": args.profile,
        "ROSLYN_MCP_USAGE": os.environ.get("ROSLYN_MCP_USAGE", "1"),
        "ROSLYN_MCP_STARTUP_PROFILE": "1", "MCP_LOG_INCOMING_RPC": "0"})
    if args.mode == "direct":
        mcp["codemode"] = False

    def observe(stream):
        for line in stream:
            if "spawning process" in line and Path(command[0]).name in line:
                mark("spawn_ms")
            if "mcp server stderr" in line:
                mark("stderr_ms")
            if "mcp connected" in line and "server=roslyn" in line:
                mark("connected_ms")

    with ThreadingHTTPServer(("127.0.0.1", 0), Provider) as endpoint:
        provider = dict(name="Loopback", env=["LOCAL_PROBE_KEY"], package="@opencode/ai/providers/openai-compatible",
                        settings={"baseURL": f"http://127.0.0.1:{endpoint.server_port}/v1"},
                        models={"probe": {"name": "Local probe"}})
        config.write_text(json.dumps({"providers": {"local": provider}, "mcp": {"servers": {"roslyn": mcp}}}))
        threading.Thread(target=endpoint.serve_forever, daemon=True).start()
        cmd = [str(args.cli.resolve()), "run", "--standalone", "--print-logs", "--log-level", "debug",
               "--format", "json", "--title", "Probe", "--model", "local/probe", "--agent", "build",
               "Find references to a C# method."]
        start = time.perf_counter()
        with subprocess.Popen(cmd, start_new_session=os.name != "nt",
                              creationflags=subprocess.CREATE_NEW_PROCESS_GROUP if os.name == "nt" else 0,
                              stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
                              cwd=work, env=env, encoding="utf-8", errors="replace") as process:
            reader = threading.Thread(target=observe, args=(process.stderr,), daemon=True)
            reader.start()
            try:
                result["exit"] = process.wait(timeout=45)
            finally:
                try:
                    if process.poll() is None:
                        # Only terminate this private standalone CLI and its descendants.
                        try:
                            if os.name == "nt":
                                taskkill = Path(os.environ["SystemRoot"]) / "System32/taskkill.exe"
                                subprocess.run([taskkill, "/F", "/T", "/PID", str(process.pid)],
                                               stdout=subprocess.DEVNULL, check=True, timeout=5)
                            else:
                                os.killpg(process.pid, signal.SIGKILL)
                        finally:
                            if process.poll() is None:
                                process.kill()
                            process.wait(timeout=5)
                finally:
                    reader.join(timeout=2)
                    endpoint.shutdown()
    if "spawn_ms" in result and "first_ms" in result:
        result["spawn_to_first_ms"] = round(result["first_ms"] - result["spawn_ms"], 1)
    if "spawn_ms" in result and "connected_ms" in result:
        result["connect_ms"] = round(result["connected_ms"] - result["spawn_ms"], 1)
    if "first_ms" in result and "connected_ms" in result:
        result["margin_ms"] = round(result["first_ms"] - result["connected_ms"], 1)
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cli", type=Path, required=True)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--mode", choices=["code", "direct"], default="code")
    parser.add_argument("--profile", choices=["full", "lite"], default="full")
    parser.add_argument("--stall", action="store_true", help="Negative control: substitute a silent child for MCP.")
    parser.add_argument("--runs", type=int, default=1)
    args = parser.parse_args()
    if args.runs < 1 or not args.cli.is_file() or not args.server.is_file():
        parser.error("Provide executable paths and a positive run count.")
    failed = False
    for _ in range(args.runs):
        with tempfile.TemporaryDirectory(prefix="mcp-opencode-") as temp:
            sample = measure(args, Path(temp))
            print(json.dumps(sample), flush=True)
            failed |= sample["exit"] != 0 or "request_ms" not in sample
    sys.exit(int(failed))
