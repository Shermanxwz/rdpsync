#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Offline checks for accidental publishing. No network, checkout filters or secret verification."""
import collections
import os
import re
import subprocess
import sys

PRIVATE_FILE = re.compile(
    rb"(?i)(?:^|/)(?:\.env(?:\.(?!example$|sample$|template$)[^/]*)?|"
    rb"(?:id_(?:rsa|dsa|ecdsa|ed25519)|known_hosts|authorized_keys|local\.properties)|"
    rb"rdpsync_(?:profiles|devices|ssh_profiles|ssh_devices|scrcpy_profiles|scrcpy_devices|vnc_profiles|vnc_devices)\.json|"
    rb"vnc-catalog\.bin[^/]*|vnc-certificates\.xml[^/]*|vnc-pins/.+|"
    rb"[^/]+\.(?:ppk|p12|pfx|key|keystore|jks|kdbx|rdp|rdg|ovpn|(?:sqlite3?|db)(?:-(?:wal|shm|journal))?))$"
)
RULES = {
    "private-key": re.compile(rb"-----BEGIN (?:[A-Z0-9 ]{2,24} )?PRIVATE KEY-----\s+[A-Za-z0-9+/]{30}"),
    "token": re.compile(rb"(?:gh[pousr]_[\w]{34,}|github_pat_[\w]{65,}|AKIA[A-Z0-9]{16}|"
                        rb"AIza[\w-]{35}|sk-(?:proj-)?[\w-]{32,}|xox[bp]-[\w-]{22,})"),
    "machine-identity": re.compile(rb"(?i)\b(?:root|administrator|runner)@(?:vps-|desktop-|laptop-|ip-)[a-z0-9-]{4,}"),
    "home-directory": re.compile(rb"(?i)(?:\b[a-z]:\\+Users\\+|/Users/|/home/)"
                                 rb"(?!(?:public|desktop|default|runneradmin|runner|user|example|fixture|rdpfixture)(?:[/\\]|$))"
                                 rb"[a-z0-9_\x80-\xff][a-z0-9_.\x80-\xff-]{0,127}[/\\]"),
}


def git(*args):
    return subprocess.check_output(["git", *args], stderr=subprocess.DEVNULL)


def inspect(data):
    return {name for name, rule in RULES.items() if rule.search(data)}


def check(base):
    if base and not re.fullmatch("[0-9a-f]{40}", base):
        raise ValueError("Expected a full base commit ID")
    current = git("ls-tree", "-r", "-z", "HEAD").split(b"\0")
    failures = collections.Counter()
    objects = set()
    for entry in filter(None, current):
        meta, path = entry.split(b"\t", 1)
        if PRIVATE_FILE.search(path):
            failures["sensitive-filename"] += 1
        if meta.split()[1] == b"blob":
            objects.add(meta.split()[2])
    # Git may list an object only once even when several names refer to it.
    # Read path changes separately, including a temporary copy of a public blob
    # that is deleted before review. NUL delimiters also preserve quoted names.
    revision = base + "..HEAD" if base and base != "0" * 40 else "HEAD"
    paths = git("log", "--format=", "--name-only", "-m", "--root", "-z",
                "--no-renames", "--diff-filter=ACMT", revision)
    for path in set(paths.split(b"\0")):
        if path and PRIVATE_FILE.search(path):
            failures["sensitive-history-path"] += 1
    objects.update(git("rev-list", "--objects", "--no-object-names", revision).splitlines())
    scanned = collections.Counter()
    with subprocess.Popen(["git", "cat-file", "--batch"], stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE) as process:
        for obj in sorted(objects):
            process.stdin.write(obj + b"\n")
            process.stdin.flush()
            _, kind, size = process.stdout.readline().split()
            if int(size) > 32 * 1024 * 1024:
                process.kill()
                raise ValueError("Large object requires separate review")
            data = process.stdout.read(int(size))
            if len(data) != int(size) or process.stdout.read(1) != b"\n":
                raise ValueError("Incomplete Git object")
            if kind in (b"blob", b"commit", b"tag"):
                scanned[kind] += 1
                failures.update(inspect(data))
        process.stdin.close()
        if process.wait() != 0:
            raise ValueError("Could not read objects")
    print(f"Checked {scanned[b'blob']} file versions and {scanned[b'commit']} commits.")
    # Never echo historical file names, author addresses, tokens or commit text in a public job.
    for category, count in sorted(failures.items()):
        print(f"Review required for {category} ({count})")
    return 1 if failures else 0


if __name__ == "__main__":
    try:
        sys.exit(check(os.environ.get("PRIVACY_BASE", "")))
    except (ValueError, subprocess.CalledProcessError):
        sys.exit("Public source audit incomplete. Check the base and fetch full history.")
