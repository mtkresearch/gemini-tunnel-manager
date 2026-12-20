#!/usr/bin/env python3
"""Release this SSH session's listener if its laptop CDP endpoint stays dead."""
import json
import os
import pathlib
import signal
import sys
import time
import urllib.request

def close_own_ssh_session():
    parent = os.getppid()
    if parent <= 1:
        return
    try:
        process = pathlib.Path("/proc") / str(parent)
        command = (process / "cmdline").read_bytes().split(b"\0", 1)[0]
        if process.stat().st_uid == os.getuid() and command.startswith((b"sshd: ", b"sshd-session: ")):
            os.kill(parent, signal.SIGTERM)
    except (OSError, PermissionError):
        pass

def main():
    port = int(sys.argv[1])
    if not 1 <= port <= 65535:
        raise ValueError("Invalid listener port")
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    failures = 0
    while True:
        try:
            with opener.open("http://127.0.0.1:" + str(port) + "/json/version", timeout=6) as response:
                document = json.load(response)
                if response.status != 200 or "Browser" not in document:
                    raise RuntimeError("CDP endpoint is unavailable")
            failures = 0
        except Exception:
            failures += 1
            if failures >= 3:
                print("Laptop endpoint stayed unavailable; releasing this SSH session.", file=sys.stderr, flush=True)
                close_own_ssh_session()
                return 1
        time.sleep(5)

if __name__ == "__main__":
    sys.exit(main())
