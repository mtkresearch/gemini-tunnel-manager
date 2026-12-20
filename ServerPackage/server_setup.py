#!/usr/bin/env python3
"""Install the team Antigravity program into the current user's home."""
import contextlib
import fcntl
import hashlib
import json
import os
import pathlib
import platform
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
CACHE.mkdir(parents=True, exist_ok=True)
def say(message):
    print(message, flush=True)
def run(args, **options):
    return subprocess.run(args, check=True, **options)
def fetch(url, destination):
    if urllib.parse.urlparse(url).scheme != "https":
        raise RuntimeError("Downloads require HTTPS")
    with urllib.request.urlopen(url, timeout=60) as response:
        if urllib.parse.urlparse(response.url).scheme != "https":
            raise RuntimeError("Download redirected away from HTTPS")
        with open(destination, "wb") as output:
            shutil.copyfileobj(response, output, 1024 * 1024)
def read_json(url):
    with urllib.request.urlopen(url, timeout=40) as response:
        return json.load(response)
def digest(path, algorithm):
    result = hashlib.new(algorithm)
    with open(path, "rb") as source:
        for block in iter(lambda: source.read(1024 * 1024), b""):
            result.update(block)
    return result.hexdigest()
def node_path():
    candidates = [shutil.which("node"), str(HOME / ".cchelper/nodejs/bin/node"),
                  str(HOME / ".local/share/gemini-tunnel-manager/node/bin/node")]
    for candidate in candidates:
        if candidate and os.access(candidate, os.X_OK):
            try:
                major = int(subprocess.check_output([candidate, "--version"], timeout=10).decode().strip().lstrip("v").split(".")[0])
                if major >= 22:
                    return candidate
            except (ValueError, OSError, subprocess.SubprocessError):
                pass
    return None
def install_node(staging):
    existing = node_path()
    if existing:
        say("Using Node " + subprocess.check_output([existing, "--version"], timeout=10).decode().strip())
        return existing
    arch = {"x86_64": "x64", "aarch64": "arm64"}.get(platform.machine())
    if not arch:
        raise RuntimeError("Unsupported architecture for automatic Node installation")
    versions = read_json("https://nodejs.org/dist/index.json")
    version = next(item["version"] for item in versions if item["version"].startswith("v22.") and item.get("lts"))
    filename = "node-" + version + "-linux-" + arch + ".tar.xz"
    base = "https://nodejs.org/dist/" + version + "/"
    sums = staging / "SHASUMS256.txt"
    fetch(base + "SHASUMS256.txt", sums)
    expected = next(line.split()[0] for line in sums.read_text().splitlines() if line.split()[-1] == filename)
    archive = staging / filename
    say("Downloading Node " + version + " and verifying SHA256")
    fetch(base + filename, archive)
    if digest(archive, "sha256") != expected:
        raise RuntimeError("Node checksum mismatch")
    prefix = filename.removesuffix(".tar.xz")
    with tarfile.open(archive) as bundle:
        for member in bundle.getmembers():
            path = pathlib.PurePosixPath(member.name)
            if path.is_absolute() or ".." in path.parts or path.parts[0] != prefix:
                raise RuntimeError("Unexpected Node archive path")
        bundle.extractall(staging)
    parent = HOME / ".local/share/gemini-tunnel-manager"
    parent.mkdir(parents=True, exist_ok=True)
    release = parent / prefix
    if release.exists():
        shutil.rmtree(staging / prefix)
    else:
        os.replace(staging / prefix, release)
    link = parent / ("node.tmp." + str(os.getpid()))
    link.symlink_to(release.name, target_is_directory=True)
    os.replace(link, parent / "node")
    return str(parent / "node/bin/node")
def install_cli(staging):
    target = HOME / ".local/bin/agy"
    if target.is_file() and os.access(target, os.X_OK):
        run([str(target), "--version"], timeout=30)
        say("Keeping the existing Antigravity CLI")
        return
    arch = {"x86_64": "amd64", "aarch64": "arm64"}.get(platform.machine())
    if not arch or platform.system() != "Linux":
        raise RuntimeError("Automatic CLI installation supports Linux x86_64 and arm64")
    libc = platform.libc_ver()[0]
    system = "linux_" + arch + ("_musl" if libc == "musl" else "")
    base = "https://antigravity-cli-auto-updater-974169037036.us-central1.run.app"
    manifest = read_json(base + "/manifests/" + system + ".json")
    url, expected = manifest["url"], manifest["sha512"].lower()
    archive = staging / "agy.download"
    say("Downloading Antigravity " + str(manifest.get("version", "")) + " and verifying SHA512")
    fetch(url, archive)
    if digest(archive, "sha512") != expected:
        raise RuntimeError("Antigravity CLI checksum mismatch")
    binary = staging / "agy"
    if tarfile.is_tarfile(archive):
        with tarfile.open(archive) as bundle:
            member = next((m for m in bundle.getmembers() if m.isfile() and m.name.lstrip("./") == "antigravity"), None)
            if member is None:
                raise RuntimeError("Antigravity binary missing from archive")
            with bundle.extractfile(member) as source, open(binary, "wb") as output:
                shutil.copyfileobj(source, output)
    else:
        shutil.copyfile(archive, binary)
    binary.chmod(0o700)
    run([str(binary), "--version"], timeout=30)
    target.parent.mkdir(parents=True, exist_ok=True)
    temporary = target.with_name("agy.tmp." + str(os.getpid()))
    shutil.copyfile(binary, temporary)
    temporary.chmod(0o700)
    os.replace(temporary, target)
def main():
    source = pathlib.Path(__file__).resolve().parent
    port = int(sys.argv[1])
    config_id = sys.argv[2] if len(sys.argv) > 2 else ""
    if not 1 <= port <= 65535 or any(c not in "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_" for c in config_id):
        raise RuntimeError("Invalid connection settings")
    lock = open(CACHE / "install.lock", "w")
    fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    with tempfile.TemporaryDirectory(prefix="setup-", dir=CACHE) as tmp:
        staging = pathlib.Path(tmp)
        node = install_node(staging)
        install_cli(staging)
        destination = HOME / "antigravity"
        release = staging / "release"
        if destination.is_symlink():
            raise RuntimeError("The existing antigravity directory is a symlink; choose a regular per-user directory")
        if destination.exists():
            shutil.copytree(destination, release)
        else:
            release.mkdir()
        shutil.copytree(source / "antigravity", release, dirs_exist_ok=True)
        shutil.copyfile(source / "server_status.py", release / "server_status.py")
        shutil.copyfile(release / "ports.py-reference", release / "ports.py")
        for name in ("run_agy.sh", "server_status.py", "ports.py", "tunnel-health.py"):
            (release / name).chmod(0o700)
        run(["bash", "-n", str(release / "run_agy.sh")])
        run([node, "--check", str(release / "relay/agy-relay.mjs")])
        run([node, "--check", str(release / "relay/index.js")])
        shared_registry = pathlib.Path("/proj/MR_dataset/opencode-mtk/ports.py")
        registry = shared_registry if shared_registry.is_file() else release / "ports.py"
        allocations = subprocess.check_output([sys.executable, str(registry)], timeout=40).decode()
        port = int(next(line.split("=", 1)[1] for line in allocations.splitlines() if line.startswith("CDP=")))
        if not 1 <= port <= 65535:
            raise RuntimeError("Port registry returned an invalid port")
        backup = CACHE / ("antigravity.previous." + str(time.time_ns()))
        if destination.exists():
            os.replace(destination, backup)
        try:
            os.replace(release, destination)
        except BaseException:
            if backup.exists() and not destination.exists():
                os.replace(backup, destination)
            raise
        host = platform.node().split(".")[0]
        settings = HOME / ".config/gemini-tunnel-manager"
        settings.mkdir(parents=True, exist_ok=True)
        (settings / (host + ".port")).write_text(str(port) + "\n")
        (settings / (host + ".config-id")).write_text(config_id + "\n")
        wrapper = """#!/bin/bash
# Gemini Tunnel Manager Antigravity launcher
set -euo pipefail
host="$(hostname -s)"
settings="$HOME/.config/gemini-tunnel-manager"
if [ -r "$settings/$host.port" ]; then
  port="$(cat "$settings/$host.port")"
  case "$port" in ''|*[!0-9]*) echo "Invalid Gemini tunnel port" >&2; exit 1;; esac
  export MTK_SEAT_CDP_PORT="$port"
fi
if [ -r "$settings/$host.config-id" ]; then
  export MTK_GEMINI_CONFIG_ID="$(cat "$settings/$host.config-id")"
fi
export PATH="$HOME/.local/bin:$HOME/.local/share/gemini-tunnel-manager/node/bin:$PATH"
exec "$HOME/antigravity/run_agy.sh" "$@"
"""
        target = HOME / ".local/bin/agi"
        if target.exists() and "Gemini Tunnel Manager" not in target.read_text(errors="replace"):
            shutil.copy2(target, CACHE / ("agi.previous." + str(time.time_ns())))
        temporary = target.with_name("agi.tmp." + str(os.getpid()))
        temporary.write_text(wrapper)
        temporary.chmod(0o700)
        os.replace(temporary, target)
        marker = "# Gemini Tunnel Manager PATH"
        for name in (".bashrc", ".profile"):
            path = HOME / name
            previous = path.read_text() if path.exists() else ""
            if marker not in previous:
                with open(path, "a") as output:
                    output.write('\n' + marker + '\nexport PATH="$HOME/.local/bin:$PATH"\n')
        say("SERVER_CDP_PORT=" + str(port))
        say("SERVER_INSTALL_OK")
        say("Launch sessions yourself with: ~/.local/bin/agi")
if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        print("SERVER_INSTALL_FAILED: " + str(error), file=sys.stderr)
        sys.exit(1)
