#!/usr/bin/env python3
"""Report program, tunnel and Gemini sign-in status without starting a session."""
import json
import os
import pathlib
import shutil
import subprocess
import sys
import urllib.request
HOME = pathlib.Path.home()
ROOT = HOME / "antigravity"
def version(path):
    try:
        return subprocess.check_output([str(path), "--version"], stderr=subprocess.DEVNULL, timeout=12).decode().strip().splitlines()[0]
    except (OSError, subprocess.SubprocessError, IndexError):
        return ""
def main():
    port = int(sys.argv[1])
    result = {"installed": False, "node": "", "cli": "", "tunnel": False, "seat": "none", "login": False, "command": "~/.local/bin/agi"}
    result["installed"] = all((ROOT / p).is_file() for p in ("run_agy.sh", "relay/index.js", "relay/agy-relay.mjs", "bin-linux/seat-state.mjs", "tunnel-health.py")) and os.access(HOME / ".local/bin/agi", os.X_OK)
    candidates = [shutil.which("node"), HOME / ".cchelper/nodejs/bin/node", HOME / ".local/share/gemini-tunnel-manager/node/bin/node"]
    node = ""
    for candidate in candidates:
        if not candidate or not os.access(candidate, os.X_OK):
            continue
        candidate_version = version(candidate)
        try:
            if int(candidate_version.lstrip("v").split(".")[0]) >= 22:
                node = str(candidate)
                break
        except ValueError:
            pass
    result["node"] = version(node) if node else ""
    result["cli"] = version(HOME / ".local/bin/agy")
    try:
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        with opener.open("http://127.0.0.1:" + str(port) + "/json/version", timeout=6) as response:
            result["tunnel"] = response.status == 200
    except Exception:
        pass
    if result["installed"] and node and result["tunnel"]:
        environment = dict(os.environ, MTK_SEAT_CDP_PORT=str(port))
        try:
            state = subprocess.check_output([node, str(ROOT / "bin-linux/seat-state.mjs")], env=environment, stderr=subprocess.DEVNULL, timeout=16).decode().strip()
            result["seat"] = state
        except (OSError, subprocess.SubprocessError):
            result["seat"] = "check-failed"
        if result["seat"] == "signed-in" and "--verify-login" in sys.argv:
            try:
                subprocess.run([str(HOME / ".local/bin/agi"), "--login"], env=environment, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=25, check=True)
                result["login"] = True
            except (OSError, subprocess.SubprocessError):
                pass
    print("GEMINI_SERVER_STATUS=" + json.dumps(result))
if __name__ == "__main__":
    main()
