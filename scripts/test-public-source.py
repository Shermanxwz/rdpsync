#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
import os
import re
import runpy
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

checker = runpy.run_path(str(Path(__file__).with_name("check-public-source.py")))
inspect = checker["inspect"]
private = checker["PRIVATE_FILE"]


class PublicSourceTests(unittest.TestCase):
    def test_private_files(self):
        for path in (b".env", b"dir/.env.local", b"x/rdpsync_ssh_profiles.json", b"x/rdpsync_ssh_devices.json", b"x/rdpsync_scrcpy_profiles.json", b"x/rdpsync_scrcpy_devices.json",
                     b"x/rdpsync_vnc_profiles.json", b"x/rdpsync_vnc_devices.json",
                     b"local/vnc-catalog.bin", b"vnc-catalog.bin.new", b"vnc-certificates.xml",
                     b"x/vnc-pins/record.sha256", b"RDPSYNC_VNC_DEVICES.JSON",
                     b"folder/store.JKS", b"tmp/example.rdp", b"conf/id_ed25519",
                     b"profiles.db-wal", b"server.sqlite-shm", b"hosts.rdg",
                     b"servers.sqlite3-journal", b"main.db-journal"):
            self.assertRegex(path, private)
        for path in (b".env.example", b"assets/third_party/LICENSE.txt", b"data.json.example"):
            self.assertNotRegex(path, private)

    def test_redacted_signals(self):
        self.assertEqual(inspect(b"ghp_" + b"a" * 36), {"token"})
        self.assertEqual(inspect(b"-----BEGIN PRIVATE KEY-----\n" + b"A" * 64), {"private-key"})
        self.assertEqual(inspect(b"root@" + b"vps-12345.invalid"), {"machine-identity"})
        self.assertEqual(inspect(b"C:\\Users\\" + b"sample\\file"), {"home-directory"})

    def test_home_paths(self):
        for parent in (b"/home/", b"/Users/", b"C:\\Users\\"):
            for local in (b"sample", "测试".encode()):
                self.assertEqual(inspect(parent + local + parent[-1:] + b"file"), {"home-directory"})
        self.assertFalse(inspect(b"/home/runner/cache /home/rdpfixture/.xorg /home/.local/share"))

    def test_temporary_sensitive_name_with_existing_contents(self):
        script = Path(__file__).resolve().with_name("check-public-source.py")
        with tempfile.TemporaryDirectory() as folder:
            work = Path(folder)
            env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
            env.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull)

            def git(*args):
                return subprocess.check_output(
                    ["git", "-c", "user.name=Test", "-c", "user.email=test@example.invalid", *args],
                    cwd=work, env=env, stderr=subprocess.DEVNULL,
                ).strip()

            git("init", "-q")
            (work / "example").write_text("placeholder")
            git("add", "example")
            git("commit", "-qm", "base")
            base = git("rev-parse", "HEAD").decode()
            separator = " " if os.name == "nt" else "\n"
            trouble = work / ("do-not-print-this" + separator + "name.rdp")
            trouble.write_bytes((work / "example").read_bytes())
            git("add", "-f", "--", trouble.name)
            git("commit", "-qm", "temporary copy")
            trouble.unlink()
            git("commit", "-qam", "remove temporary copy")
            result = subprocess.run(
                [sys.executable, str(script)], env={**env, "PRIVACY_BASE": base}, cwd=work,
                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, check=False,
            )
            self.assertEqual(result.returncode, 1)
            self.assertIn(b"sensitive-history-path", result.stdout)
            self.assertNotIn(b"do-not-print-this", result.stdout)

    def test_remote_actions_are_pinned(self):
        workflows = Path(__file__).resolve().parents[1] / ".github" / "workflows"
        checked = 0
        for workflow in workflows.iterdir():
            if workflow.suffix not in {".yml", ".yaml"}:
                continue
            for action in re.findall(r"(?m)^\s*(?:- *)?uses:\s*([^\s#]+)", workflow.read_text()):
                if action.startswith("./"):
                    continue
                self.assertRegex(action, r"^[a-zA-Z0-9_.\-/]+@[a-f0-9]{40}$")
                checked += 1
        self.assertGreater(checked, 0)

    def test_android_tests_run_before_release_secrets(self):
        workflow = (Path(__file__).resolve().parents[1] / ".github/workflows/android.yml").read_text()
        sections = workflow.split("      - name: ")
        tests, = [step for step in sections if ":app:testDebugUnitTest" in step]
        self.assertIn(":app:lintDebug", tests)
        self.assertIn(":app:assembleDebug", tests)
        self.assertNotIn(":app:assembleRelease", tests)
        self.assertLess(workflow.index(":app:testDebugUnitTest"), workflow.index("secrets.RDPSYNC_RELEASE_"))
        signing = [step for step in sections if "secrets.RDPSYNC_RELEASE_" in step]
        self.assertEqual(len(signing), 2)
        for step in signing:
            self.assertIn("if: github.ref == 'refs/heads/main'", step)
            self.assertNotIn("--stacktrace", step)
        development, = [step for step in sections if ":app:assembleRelease" in step and step not in signing]
        self.assertIn("if: github.ref != 'refs/heads/main'", development)
        self.assertNotIn("secrets.", development)

    def test_android_reports_exclude_native_programs_and_gradle_state(self):
        workflow = Path(__file__).resolve().parents[1] / ".github" / "workflows" / "android.yml"
        step = workflow.read_text().split("name: rdpsync-reports-", 1)[1]
        paths = re.search(r"(?m)^ +path: \|\n((?: {12}[^\n]+\n?)+)", step)
        self.assertIsNotNone(paths)
        includes = [line.strip() for line in paths[1].splitlines()]
        self.assertIn("app/build/test-results/testDebugUnitTest/TEST-*.xml", includes)
        self.assertIn("build/native-checks.txt", includes)
        for path in includes:
            self.assertRegex(path, r"^(?:app/build/(?:reports|test-results)/|build/).+\.(?:html|txt|xml|css|js)$")
            self.assertNotIn("native-tests/", path)

    def test_public_build_inputs(self):
        self.assertFalse(inspect(b"-----BEGIN OPENSSH PRIVATE KEY-----"))
        self.assertFalse(inspect(b"123+dev@users.noreply.github.com /Users/runner/project"))
        self.assertFalse(inspect(b"Example <author@example.org>"))


if __name__ == "__main__":
    unittest.main()
