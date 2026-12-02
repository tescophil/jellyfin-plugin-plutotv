#!/usr/bin/env python3
"""Adds (or replaces) a version entry in manifest.json for a built plugin zip.

Usage: update_manifest.py VERSION ZIP "changelog" --repo owner/name [--tag vX.Y.Z] [--abi 12.0.0.0] [--manifest manifest.json]
"""
import argparse
import datetime
import hashlib
import json

p = argparse.ArgumentParser()
p.add_argument("version")
p.add_argument("zip")
p.add_argument("changelog")
p.add_argument("--repo", required=True)
p.add_argument("--tag", default=None)
p.add_argument("--abi", default="12.0.0.0")
p.add_argument("--manifest", default="manifest.json")
a = p.parse_args()

tag = a.tag or "v" + ".".join(a.version.split(".")[:3])
md5 = hashlib.md5(open(a.zip, "rb").read()).hexdigest()
zipname = a.zip.replace("\\", "/").split("/")[-1]

with open(a.manifest) as f:
    manifest = json.load(f)

plugin = manifest[0]
entry = {
    "version": a.version,
    "changelog": a.changelog,
    "targetAbi": a.abi,
    "sourceUrl": f"https://github.com/{a.repo}/releases/download/{tag}/{zipname}",
    "checksum": md5,
    "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
}
plugin["versions"] = [v for v in plugin["versions"] if v["version"] != a.version]
plugin["versions"].insert(0, entry)

with open(a.manifest, "w") as f:
    json.dump(manifest, f, indent=2)
    f.write("\n")
print(f"{a.manifest}: {a.version} md5={md5}")
