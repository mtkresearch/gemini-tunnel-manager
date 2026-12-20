#!/usr/bin/env python3
"""Check or replace only the per-user Antigravity CLI. Never touches login state."""
import fcntl
import hashlib
import json
import os
import pathlib
import platform
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.parse
import urllib.request

HOME = pathlib.Path.home()
CACHE = HOME / ".cache/gemini-tunnel-manager"
ORIGIN = "https://antigravity-cli-auto-updater-974169037036.us-central1.run.app"
LIMIT = 512 * 1024 * 1024

def numeric_version(value, exact=False):
    pattern = r"v?(\d+)\.(\d+)\.(\d+)" if exact else r"(?<![\w.])v?(\d+)\.(\d+)\.(\d+)(?![\w.+-])"
    match = re.fullmatch(pattern, value) if exact else re.search(pattern, value[:512])
    if not match:
        raise RuntimeError("Unrecognized stable CLI version")
    return tuple(int(part) for part in match.groups())

def trusted_url(url):
    parsed = urllib.parse.urlparse(url)
    if parsed.scheme != "https" or parsed.username or parsed.password or parsed.port not in (None, 443):
        raise RuntimeError("CLI downloads require a trusted HTTPS URL")
    manifest = parsed.hostname == urllib.parse.urlparse(ORIGIN).hostname and parsed.path.startswith("/manifests/")
    binary = parsed.hostname == "storage.googleapis.com" and parsed.path.startswith("/antigravity-public/antigravity-cli/")
    if not (manifest or binary):
        raise RuntimeError("Unexpected Antigravity download source")
    return url

class HttpsRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, request, fp, code, message, headers, url):
        trusted_url(url)
        return super().redirect_request(request, fp, code, message, headers, url)

def open_url(url):
    trusted_url(url)
    opener = urllib.request.build_opener(HttpsRedirect())
    return opener.open(urllib.request.Request(url, headers={"User-Agent": "GeminiTunnelManager"}), timeout=60)

def manifest():
    arch = {"x86_64": "amd64", "aarch64": "arm64"}.get(platform.machine())
    if not arch or platform.system() != "Linux":
        raise RuntimeError("CLI updates support Linux x86_64 and arm64")
    system = "linux_" + arch + ("_musl" if platform.libc_ver()[0] == "musl" else "")
    with open_url(ORIGIN + "/manifests/" + system + ".json") as response:
        raw = response.read(131073)
    if len(raw) > 131072:
        raise RuntimeError("CLI manifest is too large")
    data = json.loads(raw)
    numeric_version(str(data["version"]), exact=True)
    trusted_url(data["url"])
    if not re.fullmatch(r"[0-9a-fA-F]{128}", data["sha512"]):
        raise RuntimeError("Invalid CLI SHA512 checksum")
    return data

def version(path):
    environment = dict(os.environ, AGY_CLI_DISABLE_AUTO_UPDATE="1")
    text = subprocess.check_output([str(path), "--version"], stderr=subprocess.DEVNULL, timeout=30, env=environment).decode().strip()
    return ".".join(str(part) for part in numeric_version(text))

def installed_version():
    target = HOME / ".local/bin/agy"
    if not target.exists():
        return ""
    if target.is_symlink() or not target.is_file() or not os.access(target, os.X_OK):
        raise RuntimeError("The per-user agy must be a regular executable")
    return version(target)

def check():
    latest = manifest()
    installed = installed_version()
    available = bool(installed and numeric_version(latest["version"], True) > numeric_version(installed, True))
    return {"installed": installed, "latest": latest["version"], "available": available,
            "state": "Not installed" if not installed else "Update available" if available else "Up to date"}

def prepare_binary(staging, release):
    archive = staging / "agy.download"
    digest = hashlib.sha512()
    total = 0
    with open_url(release["url"]) as response, open(archive, "wb") as output:
        for block in iter(lambda: response.read(1024 * 1024), b""):
            total += len(block)
            if total > LIMIT:
                raise RuntimeError("CLI download is too large")
            digest.update(block)
            output.write(block)
    if digest.hexdigest().lower() != release["sha512"].lower():
        raise RuntimeError("Antigravity CLI checksum mismatch")
    binary = staging / "agy"
    if tarfile.is_tarfile(archive):
        with tarfile.open(archive) as bundle:
            members = [item for item in bundle.getmembers() if item.isfile() and item.name in ("antigravity", "./antigravity")]
            if len(members) != 1 or members[0].size > LIMIT:
                raise RuntimeError("Unexpected Antigravity archive")
            with bundle.extractfile(members[0]) as source, open(binary, "wb") as output:
                shutil.copyfileobj(source, output)
    else:
        shutil.copyfile(archive, binary)
    binary.chmod(0o700)
    if numeric_version(version(binary), True) != numeric_version(release["version"], True):
        raise RuntimeError("Downloaded CLI version does not match the manifest")
    return binary

def replace_binary(staging, release):
    target = HOME / ".local/bin/agy"
    previous = installed_version()
    binary = prepare_binary(staging, release)
    target.parent.mkdir(parents=True, exist_ok=True)
    backup = None
    if previous:
        backups = CACHE / "cli-backups"
        backups.mkdir(parents=True, exist_ok=True, mode=0o700)
        backup = backups / ("agy-" + previous + "-" + str(time.time_ns()))
        shutil.copy2(target, backup)
    temporary = target.with_name("agy.tmp." + str(os.getpid()))
    replaced = False
    try:
        shutil.copyfile(binary, temporary)
        temporary.chmod(0o700)
        os.replace(temporary, target)
        replaced = True
        if version(target) != ".".join(map(str, numeric_version(release["version"], True))):
            raise RuntimeError("Installed CLI verification failed")
    except BaseException:
        if replaced:
            if backup:
                shutil.copy2(backup, temporary)
                os.replace(temporary, target)
            else:
                target.unlink()
        raise
    finally:
        if temporary.exists():
            temporary.unlink()

def ensure_cli(staging):
    """Server setup retains an already usable CLI; explicit Update handles upgrades."""
    if installed_version():
        print("Keeping the existing Antigravity CLI", flush=True)
        return
    replace_binary(staging, manifest())

def update(expected):
    numeric_version(expected, exact=True)
    CACHE.mkdir(parents=True, exist_ok=True, mode=0o700)
    with open(CACHE / "install.lock", "a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        release = manifest()
        if release["version"] != expected:
            raise RuntimeError("The upstream version changed. Check for updates again.")
        current = installed_version()
        if not current:
            raise RuntimeError("Use Setup server before updating the CLI")
        if numeric_version(current, True) >= numeric_version(expected, True):
            return {"installed": current, "latest": expected, "available": False, "state": "Up to date"}
        with tempfile.TemporaryDirectory(prefix="cli-update-", dir=CACHE) as temporary:
            replace_binary(pathlib.Path(temporary), release)
        return {"installed": expected, "latest": expected, "available": False, "state": "Up to date"}

if __name__ == "__main__":
    try:
        if len(sys.argv) == 2 and sys.argv[1] == "--check":
            result = check()
        elif len(sys.argv) == 3 and sys.argv[1] == "--update":
            result = update(sys.argv[2])
        else:
            raise RuntimeError("Expected --check or --update VERSION")
        print("GEMINI_CLI_UPDATE=" + json.dumps(result), flush=True)
    except Exception as error:
        print("GEMINI_CLI_UPDATE=" + json.dumps({"state": "Check failed", "error": str(error)}), flush=True)
        sys.exit(1)
