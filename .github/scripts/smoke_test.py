"""CI 與 Release 共用的執行檔煙霧測試：驗證 detect 退出碼與 stdio rimworld_status（含原生 SQLite 載入）。"""
import json
import subprocess
import sys
import threading


def main() -> None:
    if len(sys.argv) != 2:
        sys.exit("Usage: smoke_test.py <executable>")

    executable = sys.argv[1]

    detect = subprocess.run([executable, "detect"], capture_output=True, text=True)
    if detect.returncode not in (0, 1):
        sys.exit(f"Unexpected detect exit code {detect.returncode}: {detect.stderr}")

    proc = subprocess.Popen(
        [executable, "stdio"],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    try:
        requests = [
            {
                "jsonrpc": "2.0",
                "id": 1,
                "method": "initialize",
                "params": {
                    "protocolVersion": "2024-11-05",
                    "capabilities": {},
                    "clientInfo": {"name": "ci-smoke", "version": "1.0"},
                },
            },
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            {
                "jsonrpc": "2.0",
                "id": 2,
                "method": "tools/call",
                "params": {"name": "rimworld_status", "arguments": {}},
            },
        ]
        assert proc.stdin is not None
        assert proc.stdout is not None
        assert proc.stderr is not None
        for req in requests:
            proc.stdin.write(json.dumps(req) + "\n")
        proc.stdin.flush()

        # 先等 id=2 回應再關閉 stdin，避免 StdioServerTransport 看到 EOF 提前關閉而來不及寫出回應。
        timer = threading.Timer(30, proc.kill)
        timer.start()
        responses: dict[int, dict[str, object]] = {}
        try:
            while 2 not in responses:
                line = proc.stdout.readline()
                if not line:
                    break
                stripped = line.strip()
                if not stripped:
                    continue
                msg = json.loads(stripped)
                if isinstance(msg, dict) and isinstance(msg.get("id"), int):
                    responses[msg["id"]] = msg
        finally:
            timer.cancel()

        proc.stdin.close()
        proc.wait(timeout=10)
    finally:
        if proc.poll() is None:
            proc.kill()

    if 2 not in responses or "error" in responses[2]:
        sys.exit(f"rimworld_status failed: {responses.get(2)} stderr={proc.stderr.read()}")


if __name__ == "__main__":
    main()
