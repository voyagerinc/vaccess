import hmac
import json
import os
import subprocess
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

REPO_DIR = os.environ.get("VOYAGER_REPO_DIR", "/repo")
COMPOSE_FILE = os.path.join(REPO_DIR, "deploy", "docker-compose.yml")
UPDATER_SECRET = os.environ.get("UPDATER_SECRET", "")
SERVICES = ["control-api", "portal", "relay"]

_lock = threading.Lock()
_state = {
    "available": True,
    "status": "Idle",
    "lastAction": None,
    "startedAt": None,
    "finishedAt": None,
    "currentCommit": "",
    "exitCode": None,
    "logs": [],
}


def _append_log(line: str):
    _state["logs"].append(f"[{time.strftime('%H:%M:%S')}] {line}")
    if len(_state["logs"]) > 200:
        _state["logs"] = _state["logs"][-200:]


def _read_commit() -> str:
    try:
        subprocess.run(
            ["git", "config", "--global", "--add", "safe.directory", REPO_DIR],
            check=False,
            capture_output=True,
        )
        res = subprocess.run(
            ["git", "-C", REPO_DIR, "log", "-1", "--oneline"],
            capture_output=True,
            text=True,
            timeout=10,
        )
        if res.returncode == 0:
            return res.stdout.strip()
    except Exception:
        pass
    return "unknown"


def _run_job(action: str):
    try:
        _append_log(f"Starting action: {action}")
        subprocess.run(
            ["git", "config", "--global", "--add", "safe.directory", REPO_DIR],
            check=False,
            capture_output=True,
        )

        if action == "pull-and-restart":
            _append_log("Running: git pull origin main")
            pull = subprocess.run(
                ["git", "-C", REPO_DIR, "pull", "origin", "main"],
                capture_output=True,
                text=True,
                timeout=120,
            )
            for ln in (pull.stdout + "\n" + pull.stderr).splitlines():
                if ln.strip():
                    _append_log(ln.strip())
            if pull.returncode != 0:
                with _lock:
                    _state["status"] = "Failed"
                    _state["exitCode"] = pull.returncode
                    _state["finishedAt"] = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
                return

            cmd = ["docker", "compose", "-f", COMPOSE_FILE, "up", "-d", "--build"] + SERVICES
            _append_log("Running: " + " ".join(cmd))
        else:
            cmd = ["docker", "compose", "-f", COMPOSE_FILE, "restart"] + SERVICES
            _append_log("Running: " + " ".join(cmd))

        proc = subprocess.Popen(
            cmd,
            cwd=os.path.join(REPO_DIR, "deploy"),
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
        )
        assert proc.stdout is not None
        for line in proc.stdout:
            clean = line.rstrip()
            if clean:
                _append_log(clean)
        rc = proc.wait()

        with _lock:
            _state["currentCommit"] = _read_commit()
            _state["exitCode"] = rc
            _state["status"] = "Completed" if rc == 0 else "Failed"
            _state["finishedAt"] = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
            _append_log(f"Finished with exit code {rc}.")
    except Exception as ex:
        with _lock:
            _state["status"] = "Failed"
            _state["exitCode"] = -1
            _state["finishedAt"] = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
            _append_log(f"Error: {ex}")


class UpdaterHandler(BaseHTTPRequestHandler):
    def _authorized(self) -> bool:
        if not UPDATER_SECRET:
            return False
        provided = self.headers.get("X-Updater-Secret", "")
        return hmac.compare_digest(provided.encode("utf-8"), UPDATER_SECRET.encode("utf-8"))

    def _send_json(self, code: int, payload: dict):
        body = json.dumps(payload).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        if self.path == "/health":
            self._send_json(200, {"status": "Healthy"})
            return

        if self.path == "/status":
            if not self._authorized():
                self._send_json(401, {"error": "Unauthorized"})
                return
            with _lock:
                _state["currentCommit"] = _read_commit()
                self._send_json(200, dict(_state))
            return

        self._send_json(404, {"error": "Not found"})

    def do_POST(self):
        if not self._authorized():
            self._send_json(401, {"error": "Unauthorized"})
            return

        if self.path in ("/pull-and-restart", "/restart"):
            action = "pull-and-restart" if self.path == "/pull-and-restart" else "restart"
            with _lock:
                if _state["status"] == "Running":
                    self._send_json(409, {"error": "An update or restart job is already running."})
                    return
                _state["status"] = "Running"
                _state["lastAction"] = action
                _state["startedAt"] = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
                _state["finishedAt"] = None
                _state["exitCode"] = None
                _state["logs"] = []

            t = threading.Thread(target=_run_job, args=(action,), daemon=True)
            t.start()
            self._send_json(202, {"accepted": True, "action": action})
            return

        self._send_json(404, {"error": "Not found"})

    def log_message(self, format, *args):
        pass


if __name__ == "__main__":
    _state["currentCommit"] = _read_commit()
    server = ThreadingHTTPServer(("0.0.0.0", 5190), UpdaterHandler)
    print("Voyager Updater Sidecar listening on 0.0.0.0:5190", flush=True)
    server.serve_forever()
