# SPDX-License-Identifier: MIT
"""Follow compiled launcher references, including AAPT2's shortened release paths."""

import re
import subprocess


def _resources(dump):
    ids, files = {}, {}
    current = None
    for line in dump.splitlines():
        line = line.strip()
        entry = re.match(r"resource (0x[0-9a-fA-F]{8})\s+(?:com\.rdp\.sync:)?(\S+)", line)
        if entry:
            current = entry[2]
            ids[entry[1].lower()] = current
            files[current] = []
        elif current:
            entry = re.match(r"\(([^)]*)\)\s+(?:\(file\)\s+)?(res/\S+\.xml)(?:\s|$)", line)
            if entry:
                files[current].append((entry[1], entry[2]))
    return ids, files


def _elements(dump):
    elements = []
    attributes = {}
    for line in dump.splitlines():
        line = line.strip()
        element = re.match(r"E: (\S+)", line)
        if element:
            attributes = {}
            elements.append((element[1], attributes))
            continue
        attr = re.match(r"A: (?:http://schemas\.android\.com/apk/res/android|android):"
                        r"(\w+)(?:\(0x[0-9a-fA-F]+\))?=@(\S+)", line)
        if attr:
            attributes[attr[1]] = attr[2]
    return elements


def verify_icons(resource_dump, xml_tree, entries):
    ids, files = _resources(resource_dump)

    def linked(attrs, attr, expected):
        value = attrs.get(attr, "")
        if ids.get(value.lower(), value.removeprefix("com.rdp.sync:")) != expected:
            raise ValueError(f"Unexpected or missing {attr} reference for {expected}")
        candidates = [path for config, path in files.get(expected, [])
                      if config in ("anydpi", "anydpi-v26") or expected.startswith("drawable/")]
        if not candidates or any(path not in entries for path in candidates):
            raise ValueError(f"Missing packaged XML for {expected}")
        return candidates

    application, = [attrs for tag, attrs in _elements(xml_tree("AndroidManifest.xml")) if tag == "application"]
    paths = []
    for attr, icon in (("icon", "mipmap/ic_launcher"), ("roundIcon", "mipmap/ic_launcher_round")):
        for path in linked(application, attr, icon):
            elements = _elements(xml_tree(path))
            if not elements or elements[0][0] != "adaptive-icon":
                raise ValueError(f"Expected adaptive icon for {icon}")
            for layer in ("background", "foreground", "monochrome"):
                attrs, = [values for tag, values in elements if tag == layer]
                for asset in linked(attrs, "drawable", "drawable/ic_launcher_" + layer):
                    vector = _elements(xml_tree(asset))
                    if not vector or vector[0][0] != "vector" or not any(t == "path" for t, _ in vector):
                        raise ValueError(f"Missing vector path for {layer}")
            paths.append(path)
    return paths


def verify_apk_icons(apk, build_tools, entries):
    def dump(command, *options):
        return subprocess.check_output([str(build_tools / "aapt2"), "dump", command, *options, str(apk)],
                                       encoding="utf-8")

    resources = dump("resources")
    trees = {}

    def tree(path):
        if path not in trees:
            trees[path] = dump("xmltree", "--file", path)
        return trees[path]

    icons = verify_icons(resources, tree, entries)
    print("Verified compiled launcher resources and vector layers:", ", ".join(icons))
