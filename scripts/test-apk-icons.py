#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Regression coverage for both packaged filenames and the compiled references."""
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import textwrap
import unittest

from apk_icons import verify_icons


class LauncherTests(unittest.TestCase):
    def setUp(self):
        self.resources = """
        resource 0x7f100001 mipmap/ic_launcher
          (hdpi-v4) (file) res/icon.png type=PNG
          (anydpi-v26) (file) res/0K.xml type=XML
        resource 0x7f100002 mipmap/ic_launcher_round
          (anydpi-v26) (file) res/BW.xml type=XML
        resource 0x7f080001 drawable/ic_launcher_background
          () (file) res/bg.xml type=XML
        resource 0x7f080002 drawable/ic_launcher_foreground
          () (file) res/fg.xml type=XML
        resource 0x7f080003 drawable/ic_launcher_monochrome
          () (file) res/mono.xml type=XML
        """
        self.manifest = """E: manifest (line=2)
          E: application (line=12)
            A: http://schemas.android.com/apk/res/android:icon(0x01010002)=@0x7f100001
            A: http://schemas.android.com/apk/res/android:roundIcon(0x0101052c)=@0x7f100002
          E: activity (line=18)
            A: android:icon(0x01010002)=@0x7f100002"""
        icon = """E: adaptive-icon (line=2)
          E: background (line=3)
            A: android:drawable(0x01010199)=@0x7f080001
          E: foreground (line=4)
            A: android:drawable(0x01010199)=@0x7f080002
          E: monochrome (line=5)
            A: android:drawable(0x01010199)=@0x7f080003"""
        vector = "E: vector (line=2)\n  E: path (line=6)"
        self.trees = {"AndroidManifest.xml": self.manifest, "res/0K.xml": icon, "res/BW.xml": icon,
                      "res/bg.xml": vector, "res/fg.xml": vector, "res/mono.xml": vector}

    def verify(self):
        return verify_icons(self.resources, self.trees.__getitem__, set(self.trees))

    def test_shortened_and_source_like_paths(self):
        self.assertEqual(self.verify(), ["res/0K.xml", "res/BW.xml"])
        for source, name in [("0K", "ic_launcher"), ("BW", "ic_launcher_round")]:
            old = f"res/{source}.xml"
            new = f"res/mipmap-anydpi-v26/{name}.xml"
            self.resources = self.resources.replace(old, new)
            self.trees[new] = self.trees.pop(old)
        self.assertEqual(len(self.verify()), 2)

    def test_missing_compiled_resource(self):
        del self.trees["res/BW.xml"]
        with self.assertRaises(ValueError):
            self.verify()

    def test_manifest_must_reference_both_icons(self):
        self.trees["AndroidManifest.xml"] = self.manifest.replace("@0x7f100001", "@0x7f100002")
        with self.assertRaises(ValueError):
            self.verify()

    def test_future_platform_only_is_insufficient(self):
        self.resources = self.resources.replace("anydpi-v26", "anydpi-v33")
        with self.assertRaises(ValueError):
            self.verify()

    def test_layers_must_point_at_their_vectors(self):
        self.trees["res/0K.xml"] = self.trees["res/0K.xml"].replace("@0x7f080003", "@0x7f080002")
        with self.assertRaises(ValueError):
            self.verify()

    def test_empty_vector(self):
        self.trees["res/mono.xml"] = "E: vector (line=2)"
        with self.assertRaises(ValueError):
            self.verify()

    def test_failed_release_verifier_cannot_pass_the_workflow(self):
        # Run the actual shell fragment with a failing verifier, a plausible package
        # and even a premature success message. No Android SDK or APK is needed.
        workflow = Path(__file__).resolve().parents[1] / ".github/workflows/android.yml"
        step = workflow.read_text().split("- name: Verify both APKs,", 1)[1].split("\n      - name:", 1)[0]
        body = textwrap.dedent(step.split("run: |\n", 1)[1])
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "scripts").mkdir()
            (root / "build").mkdir()
            (root / "scripts/verify-apk.py").write_text(
                "import sys\nprint(\"package: versionCode='23' versionName='1.5.0'\")\n"
                "print('APK verification passed')\nsys.exit(19 if 'release' in sys.argv[1] else 0)\n")
            result = subprocess.run(["bash", "-e", "-c", body], cwd=root, capture_output=True)
            self.assertEqual(result.returncode, 19, result.stderr)


if __name__ == "__main__":
    unittest.main()
