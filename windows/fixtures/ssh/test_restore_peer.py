#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-only
import hashlib
import io
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from urllib.error import HTTPError

import restore_peer as peer


class RestorePeerTests(unittest.TestCase):
    def test_rate_limit_uses_checked_mirror(self):
        limited = HTTPError("test", 429, "Rate limit", {}, None)
        with patch.object(peer, "urlopen", side_effect=[limited, io.BytesIO(b"jar")]) as request:
            self.assertEqual(peer.load_jar("sample.jar", hashlib.sha256(b"jar").hexdigest()), b"jar")
            self.assertEqual([call.args[0] for call in request.call_args_list],
                             [url + "sample.jar" for url in peer.MIRRORS])

    def test_wrong_digest_does_not_fall_back_or_publish(self):
        with TemporaryDirectory() as root, patch.object(peer, "urlopen", return_value=io.BytesIO(b"corrupt")) as request:
            output = Path(root) / "jars"
            with self.assertRaises(ValueError):
                peer.install(output)
            request.assert_called_once()
            self.assertFalse(output.exists())

    def test_unavailable_mirrors_fail_the_step(self):
        with patch.object(peer, "urlopen", side_effect=TimeoutError()):
            with self.assertRaises(RuntimeError):
                peer.load_jar("sample.jar", "0" * 64)

    def test_refuse_an_existing_classpath(self):
        with TemporaryDirectory() as root, patch.object(peer, "load_jar", return_value=b"jar"):
            with self.assertRaises(FileExistsError):
                peer.install(Path(root))

    def test_android_and_desktop_use_the_same_ssh_library(self):
        root = Path(__file__).resolve().parents[3]
        app = (root / "app" / "build.gradle.kts").read_text(encoding="utf-8")
        fixture = (root / "vnc-loopback" / "build.gradle.kts").read_text(encoding="utf-8")
        versions = {path.split("/")[-2] for path in peer.ARTIFACTS if path.startswith("org/apache/sshd/")}
        self.assertEqual(len(versions), 1)
        self.assertIn('testImplementation(project(":vnc-loopback"))', app)
        self.assertNotIn('org.apache.sshd:', app)
        self.assertIn(f'api("org.apache.sshd:sshd-sftp:{versions.pop()}")', fixture)


if __name__ == "__main__":
    unittest.main()
