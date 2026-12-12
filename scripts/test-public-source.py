#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
import runpy
import unittest
from pathlib import Path

checker = runpy.run_path(str(Path(__file__).with_name("check-public-source.py")))
inspect = checker["inspect"]
private = checker["PRIVATE_FILE"]


class PublicSourceTests(unittest.TestCase):
    def test_private_files(self):
        for path in (b".env", b"dir/.env.local", b"x/rdpsync_ssh_profiles.json",
                     b"folder/store.JKS", b"tmp/example.rdp", b"conf/id_ed25519"):
            self.assertRegex(path, private)
        for path in (b".env.example", b"assets/third_party/LICENSE.txt", b"data.json.example"):
            self.assertNotRegex(path, private)

    def test_redacted_signals(self):
        self.assertEqual(inspect(b"ghp_" + b"a" * 36), {"token"})
        self.assertEqual(inspect(b"-----BEGIN PRIVATE KEY-----\n" + b"A" * 64), {"private-key"})
        self.assertEqual(inspect(b"root@" + b"vps-12345.invalid"), {"machine-identity"})
        self.assertEqual(inspect(b"C:\\Users\\" + b"sample\\file"), {"home-directory"})

    def test_public_build_inputs(self):
        self.assertFalse(inspect(b"-----BEGIN OPENSSH PRIVATE KEY-----"))
        self.assertFalse(inspect(b"123+dev@users.noreply.github.com /Users/runner/project"))
        self.assertFalse(inspect(b"Example <author@example.org>"))


if __name__ == "__main__":
    unittest.main()
