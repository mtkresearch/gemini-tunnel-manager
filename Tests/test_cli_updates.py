import hashlib
import importlib.util
import io
import json
import pathlib
import sys
import tempfile
import types
import subprocess
import time
import unittest
from unittest import mock

if sys.platform == "win32":
    sys.modules["fcntl"] = types.SimpleNamespace(flock=lambda *args: None, LOCK_EX=1, LOCK_NB=4)

ROOT = pathlib.Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("cli_updates", ROOT / "ServerPackage/cli_updates.py")
cli = importlib.util.module_from_spec(spec)
spec.loader.exec_module(cli)

class CliUpdates(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.home = pathlib.Path(self.temporary.name)
        self.home_patch = mock.patch.object(cli, "HOME", self.home)
        self.cache_patch = mock.patch.object(cli, "CACHE", self.home / ".cache/gemini-tunnel-manager")
        self.home_patch.start(); self.cache_patch.start()
        self.access_patch = mock.patch.object(cli.os, "access", return_value=True) if sys.platform == "win32" else None
        if self.access_patch: self.access_patch.start()
        self.target = self.home / ".local/bin/agy"
        self.target.parent.mkdir(parents=True)
        self.target.write_bytes(b"old cli")
        self.target.chmod(0o700)
        self.auth = self.home / ".config/antigravity/auth.json"
        self.auth.parent.mkdir(parents=True)
        self.auth.write_bytes(b"login must remain unchanged")
        self.payload = b"verified new cli"
        self.release = {"version": "1.7.0", "url": "https://storage.googleapis.com/antigravity-public/antigravity-cli/test/binary", "sha512": hashlib.sha512(self.payload).hexdigest()}
        self.stage = self.home / "stage"
        self.stage.mkdir()

    def tearDown(self):
        if self.access_patch: self.access_patch.stop()
        self.home_patch.stop(); self.cache_patch.stop(); self.temporary.cleanup()

    def fake_version(self, path):
        data = pathlib.Path(path).read_bytes()
        return "1.6.1" if data == b"old cli" else "1.7.0"

    def assert_preserved(self):
        self.assertEqual(self.target.read_bytes(), b"old cli")
        self.assertEqual(self.auth.read_bytes(), b"login must remain unchanged")

    def test_stable_version_comparison(self):
        self.assertGreater(cli.numeric_version("1.10.0", True), cli.numeric_version("1.9.9", True))
        self.assertEqual(cli.numeric_version("Antigravity CLI v1.6.1"), (1, 6, 1))
        for invalid in ("1.7.0-rc.1", "1.7", "https://example.com/1.7.0"):
            with self.assertRaises(RuntimeError): cli.numeric_version(invalid, True)

    def test_download_source_allowlist(self):
        for invalid in ("http://storage.googleapis.com/antigravity-public/antigravity-cli/x", "https://evil.example/x", "https://storage.googleapis.com/another-bucket/x", "https://user@storage.googleapis.com/antigravity-public/antigravity-cli/x"):
            with self.assertRaises(RuntimeError): cli.trusted_url(invalid)
        self.assertEqual(cli.trusted_url(self.release["url"]), self.release["url"])

    def test_checksum_failure_preserves_binary_and_login(self):
        release = dict(self.release, sha512="0" * 128)
        with mock.patch.object(cli, "open_url", return_value=io.BytesIO(self.payload)), mock.patch.object(cli, "version", side_effect=self.fake_version):
            with self.assertRaisesRegex(RuntimeError, "checksum"): cli.replace_binary(self.stage, release)
        self.assert_preserved()

    def test_version_failure_preserves_binary_and_login(self):
        with mock.patch.object(cli, "open_url", return_value=io.BytesIO(self.payload)), mock.patch.object(cli, "version", return_value="1.8.0"):
            with self.assertRaisesRegex(RuntimeError, "version"): cli.replace_binary(self.stage, self.release)
        self.assert_preserved()

    def test_verified_replacement_preserves_login_and_backup(self):
        with mock.patch.object(cli, "open_url", return_value=io.BytesIO(self.payload)), mock.patch.object(cli, "version", side_effect=self.fake_version):
            cli.replace_binary(self.stage, self.release)
        self.assertEqual(self.target.read_bytes(), self.payload)
        self.assertEqual(self.auth.read_bytes(), b"login must remain unchanged")
        self.assertEqual(next((cli.CACHE / "cli-backups").iterdir()).read_bytes(), b"old cli")

    def test_failed_post_install_check_rolls_back(self):
        def fail_after_replace(path):
            if pathlib.Path(path) == self.target and self.target.read_bytes() == self.payload:
                raise RuntimeError("post-install verification failed")
            return self.fake_version(path)
        with mock.patch.object(cli, "open_url", return_value=io.BytesIO(self.payload)), mock.patch.object(cli, "version", side_effect=fail_after_replace):
            with self.assertRaises(RuntimeError): cli.replace_binary(self.stage, self.release)
        self.assert_preserved()

    def test_manifest_change_requires_recheck(self):
        with mock.patch.object(cli, "manifest", return_value=self.release):
            with self.assertRaisesRegex(RuntimeError, "changed"): cli.update("1.6.9")
        self.assert_preserved()

    def test_no_downgrade(self):
        with mock.patch.object(cli, "manifest", return_value=self.release), mock.patch.object(cli, "installed_version", return_value="1.8.0"), mock.patch.object(cli, "replace_binary") as replace:
            result = cli.update("1.7.0")
            replace.assert_not_called(); self.assertFalse(result["available"])

    def test_server_setup_keeps_current_cli(self):
        with mock.patch.object(cli, "installed_version", return_value="1.6.1"), mock.patch.object(cli, "manifest") as manifest:
            cli.ensure_cli(self.stage)
            manifest.assert_not_called()

    def test_manifest_rejects_bad_checksum(self):
        data = json.dumps(dict(self.release, sha512="bad")).encode()
        with mock.patch.object(cli.platform, "system", return_value="Linux"), mock.patch.object(cli.platform, "machine", return_value="x86_64"), mock.patch.object(cli, "open_url", return_value=io.BytesIO(data)):
            with self.assertRaisesRegex(RuntimeError, "checksum"): cli.manifest()

    @unittest.skipIf(sys.platform == "win32", "Requires POSIX executable replacement")
    def test_active_process_keeps_old_binary(self):
        self.target.write_bytes(b'#!/bin/sh\nif [ "$1" = "--version" ]; then echo 1.6.1; else sleep 1; echo old-session-finished; fi\n')
        self.target.chmod(0o700)
        payload = b'#!/bin/sh\necho 1.7.0\n'
        release = dict(self.release, sha512=hashlib.sha512(payload).hexdigest())
        process = subprocess.Popen([str(self.target)], stdout=subprocess.PIPE)
        try:
            time.sleep(0.1)
            with mock.patch.object(cli, "open_url", return_value=io.BytesIO(payload)):
                cli.replace_binary(self.stage, release)
            self.assertIsNone(process.poll())
            self.assertEqual(process.communicate(timeout=5)[0].strip(), b"old-session-finished")
            self.assertEqual(cli.version(self.target), "1.7.0")
            self.assertEqual(self.auth.read_bytes(), b"login must remain unchanged")
        finally:
            if process.poll() is None:
                process.kill(); process.wait()

if __name__ == "__main__":
    unittest.main()
