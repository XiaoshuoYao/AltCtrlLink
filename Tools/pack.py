#!/usr/bin/env python3
"""Build the two redistributable packages into dist/.

    python Tools/pack.py                 both
    python Tools/pack.py --unity         only the UPM tarball
    python Tools/pack.py --arduino       only the Arduino ZIP

Outputs:

    dist/com.altctrl.link-<version>.tgz  Unity: Package Manager -> + -> Install package from tarball
    dist/AltCtrlLink-<version>.zip       Arduino IDE: Sketch -> Include Library -> Add .ZIP Library

Standard library only, Python 3.8+.

WiFi credentials must never ship. Secret-looking files (`secrets.h` and its variants) and build or
release artefacts are excluded by the walk. Both archives are then re-opened and re-checked: file
names again, and also WiFi credentials typed straight into a sketch or into secrets.h.example. An
archive that fails is deleted. The content check knows the patterns the examples use; it is a
safety net, not a general secret scanner.
"""

import argparse
import io
import json
import os
import re
import sys
import tarfile
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DIST = os.path.join(ROOT, "dist")

UNITY_PKG = os.path.join(ROOT, "Packages", "com.altctrl.link")
ARDUINO_LIB = os.path.join(ROOT, "Firmware", "AltCtrlLink")

# Never packaged, wherever they appear.
EXCLUDED_NAMES = {".ds_store", "thumbs.db", "desktop.ini"}
EXCLUDED_DIRS = {"obj", "bin", "build", "dist", ".git", "__pycache__", ".vs", ".vscode", ".idea",
                 ".pio"}
EXCLUDED_SUFFIXES = (".tgz", ".zip", ".unitypackage", ".elf", ".bin", ".log", ".pyc", ".bak",
                     ".tmp", ".pem", ".key")
SECRETS_TEMPLATE = "secrets.h.example"      # the one secret-looking name that does ship

# WIFI_SSID = "...", #define WIFI_PASS "...", and device.begin("...", "...").
CREDENTIAL = re.compile(rb'\bWIFI_(?:SSID|PASS)\b(?:\s*\[\s*\])?\s*=?\s*"([^"\r\n]*)"'
                        rb'|\.begin\(\s*"([^"\r\n]*)"')
PLACEHOLDERS = {b"", b"YOUR_SSID", b"YOUR_PASSWORD"}
BEGIN_PASSWORD = re.compile(rb'\.begin\(\s*"[^"\r\n]*"\s*,\s*"([^"\r\n]*)"')


def out(text):
    sys.stdout.write(text + "\n")
    sys.stdout.flush()


def is_excluded(name):
    """True for a file name that must never be packaged."""
    lower = name.lower()
    if lower == SECRETS_TEMPLATE:
        return False
    return (lower in EXCLUDED_NAMES or "secrets" in lower or lower.startswith(".env")
            or lower.endswith(EXCLUDED_SUFFIXES))


def collect(base):
    """Every packageable file under `base`, as (absolute path, path relative to base).

    Relative paths use forward slashes, which is what both archive formats want.
    """
    found = []
    for dirpath, dirnames, filenames in os.walk(base):
        dirnames[:] = sorted(d for d in dirnames if d.lower() not in EXCLUDED_DIRS)
        for name in sorted(filenames):
            if is_excluded(name):
                continue
            absolute = os.path.join(dirpath, name)
            relative = os.path.relpath(absolute, base).replace(os.sep, "/")
            found.append((absolute, relative))
    return found


def verify(target, contents, required):
    """Check what was actually written. `contents` maps archive path -> bytes.

    A failing archive is deleted, so it cannot be uploaded by accident. Only file names are
    printed, never the value that matched.
    """
    problems = ["excluded file: " + n for n in contents if is_excluded(os.path.basename(n))]
    problems += ["missing file: " + n for n in required if n not in contents]
    for name, data in contents.items():
        for match in list(CREDENTIAL.finditer(data)) + list(BEGIN_PASSWORD.finditer(data)):
            value = next((g for g in match.groups() if g is not None), b"")
            if value not in PLACEHOLDERS:
                problems.append("possible WiFi credentials in: " + name)
                break
    if problems:
        os.remove(target)
        raise SystemExit("REFUSING to ship %s (deleted):\n  %s"
                         % (os.path.basename(target), "\n  ".join(problems)))


def anonymous(info):
    """Keep the builder's account name and ids out of the tarball."""
    info.uid = info.gid = 0
    info.uname = info.gname = ""
    return info


# ---------------------------------------------------------------- versions


def unity_version():
    with io.open(os.path.join(UNITY_PKG, "package.json"), encoding="utf-8") as handle:
        return json.load(handle)["version"]


def arduino_version():
    path = os.path.join(ARDUINO_LIB, "library.properties")
    with io.open(path, encoding="utf-8") as handle:
        match = re.search(r"^version=(.+)$", handle.read(), re.M)
    if not match:
        raise SystemExit("no version= line in library.properties")
    return match.group(1).strip()


def platformio_version():
    with io.open(os.path.join(ARDUINO_LIB, "library.json"), encoding="utf-8") as handle:
        return json.load(handle)["version"]


# ---------------------------------------------------------------- builders


def build_unity(version):
    """An npm-layout tarball: every path prefixed `package/`, which is what UPM expects."""
    target = os.path.join(DIST, "com.altctrl.link-%s.tgz" % version)
    files = collect(UNITY_PKG)

    # .meta files matter here: Samples~ ships its own so that the sample scene's script
    # reference survives import. Losing them turns the component into "Missing (Mono Script)".
    with tarfile.open(target, "w:gz") as tar:
        for absolute, relative in files:
            tar.add(absolute, arcname="package/" + relative, filter=anonymous)

    with tarfile.open(target, "r:gz") as tar:
        contents = {m.name: tar.extractfile(m).read() for m in tar.getmembers() if m.isfile()}
    names = list(contents)
    verify(target, contents, ["package/package.json", "package/LICENSE.md", "package/README.md"])

    out("  %-38s %4d files, %s" % (os.path.basename(target), len(files), human(target)))
    return target, names


def build_arduino(version):
    """A ZIP with a single `AltCtrlLink/` root folder, which is what Add .ZIP Library expects."""
    target = os.path.join(DIST, "AltCtrlLink-%s.zip" % version)
    files = collect(ARDUINO_LIB)

    with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as zf:
        for absolute, relative in files:
            zf.write(absolute, arcname="AltCtrlLink/" + relative)

    with zipfile.ZipFile(target) as zf:
        names = zf.namelist()
        broken = zf.testzip()
        if broken is not None:
            raise SystemExit("corrupt entry in %s: %s" % (target, broken))
        contents = {n: zf.read(n) for n in names}
    # Without library.properties the Arduino IDE rejects the ZIP.
    verify(target, contents, ["AltCtrlLink/library.properties", "AltCtrlLink/LICENSE",
                              "AltCtrlLink/README.md"])

    out("  %-38s %4d files, %s" % (os.path.basename(target), len(files), human(target)))
    return target, names


def human(path):
    size = os.path.getsize(path)
    return "%.1f KB" % (size / 1024.0) if size < 1024 * 1024 else "%.1f MB" % (size / 1048576.0)


# ---------------------------------------------------------------- main


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--unity", action="store_true", help="build only the UPM tarball")
    parser.add_argument("--arduino", action="store_true", help="build only the Arduino ZIP")
    parser.add_argument("--list", action="store_true", help="also print every packaged path")
    args = parser.parse_args(argv)

    both = not (args.unity or args.arduino)
    uv, av, pv = unity_version(), arduino_version(), platformio_version()

    if not (uv == av == pv):
        out("WARNING: version skew — package.json %s, library.properties %s, library.json %s."
            % (uv, av, pv))
        out("         They are released together; align them before publishing.")
        out("")

    if not os.path.isdir(DIST):
        os.makedirs(DIST)

    out("building into %s" % os.path.relpath(DIST, ROOT))
    listings = []
    if both or args.unity:
        listings.append(build_unity(uv))
    if both or args.arduino:
        listings.append(build_arduino(av))

    if args.list:
        for target, names in listings:
            out("")
            out("%s:" % os.path.basename(target))
            for name in names:
                out("    " + name)

    out("")
    out("Checked after writing: no secrets files, no filled-in WiFi credentials, license present.")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
