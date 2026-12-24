#!/usr/bin/env python3
"""Packages a built plugin and adds the version to the plugin repository manifest.

package.py zip <build dir> <output dir>    writes the zip, its manifest entry and the release notes
package.py manifest <output dir>           adds that entry to manifest.json
package.py version                         prints the version from the project file
"""

import datetime
import hashlib
import json
import pathlib
import re
import sys
import zipfile

ROOT = pathlib.Path(__file__).resolve().parent.parent
NAME = "Jellyfin.Plugin.JellyBitrateGuard"
REPO = "https://github.com/TIGamingTV/JellyBitrateGuard"
PLUGIN = {
    "guid": "5d0c1f0b-8a3e-4c57-9b0e-6f2f8a7c41de",
    "name": "JellyBitrateGuard",
    "overview": "Limits active streams by their total bitrate",
    "description": "One shared bitrate budget for the whole server, first come, first served. "
    "A new stream starts only if its full bitrate fits in what is left. Running streams are never cut off.",
    "owner": "TIGamingTV",
    "category": "General",
    # Jellyfin downloads this once per file name, so a changed image needs a new name.
    "imageUrl": "https://raw.githubusercontent.com/TIGamingTV/JellyBitrateGuard/main/images/cover.png",
}


def project_value(tag):
    text = (ROOT / NAME / f"{NAME}.csproj").read_text()
    return re.search(rf"<{tag}\b[^>]*>([^<]+)</{tag}>", text).group(1)


def changelog(version):
    short = version.removesuffix(".0")
    text = (ROOT / "CHANGELOG.md").read_text()
    match = re.search(rf"^## {re.escape(short)}\n(.*?)(?=^## |\Z)", text, re.M | re.S)
    if not match or not match.group(1).strip():
        sys.exit(f"CHANGELOG.md has no entry for {short}")
    return match.group(1).strip()


def make_zip(build, output):
    version = project_value("Version")
    abi = project_value("JellyfinVersion") + ".0"
    notes = changelog(version)
    timestamp = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    output.mkdir(parents=True, exist_ok=True)

    dll = f"{NAME}.dll"
    meta = {**PLUGIN, "version": version, "targetAbi": abi, "timestamp": timestamp, "changelog": notes, "assemblies": [dll]}
    archive = output / f"jellybitrateguard_{version}.zip"
    with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as z:
        z.write(build / dll, dll)
        z.writestr("meta.json", json.dumps(meta, indent=2))

    entry = {
        "version": version,
        "changelog": notes,
        "targetAbi": abi,
        "sourceUrl": f"{REPO}/releases/download/v{version.removesuffix('.0')}/{archive.name}",
        # Jellyfin only supports MD5 here.
        "checksum": hashlib.md5(archive.read_bytes()).hexdigest(),
        "timestamp": timestamp,
    }
    (output / "entry.json").write_text(json.dumps(entry, indent=2))
    (output / "notes.md").write_text(notes + "\n")
    print(archive)


def update_manifest(output):
    entry = json.loads((output / "entry.json").read_text())
    path = ROOT / "manifest.json"
    old = json.loads(path.read_text())[0]["versions"] if path.exists() else []
    versions = [entry] + [v for v in old if v["version"] != entry["version"]]
    versions.sort(key=lambda v: [int(n) for n in v["version"].split(".")], reverse=True)
    path.write_text(json.dumps([{**PLUGIN, "versions": versions}], indent=2) + "\n")


if __name__ == "__main__":
    match sys.argv[1:]:
        case ["zip", build, output]:
            make_zip(pathlib.Path(build), pathlib.Path(output))
        case ["manifest", output]:
            update_manifest(pathlib.Path(output))
        case ["version"]:
            print(project_value("Version"))
        case _:
            sys.exit(__doc__)
