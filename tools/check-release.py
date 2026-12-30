"""Check a public Windows release offline. Never execute the downloaded file."""
import argparse
import hashlib
import json
import re
from pathlib import Path

TAG = re.compile(r"v(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){3}(?:-(?:alpha|beta|rc)(?:\.(?:0|[1-9][0-9]*))?)?")


def check(folder: Path, tag: str):
    if not TAG.fullmatch(tag):
        raise ValueError("Expected a four-part Windows tag")
    metadata = json.loads((folder / "release.json").read_bytes())
    if metadata["tag_name"] != tag or metadata["draft"]:
        raise ValueError("Expected a published release with the requested tag")
    exe = "AOOSTAR-Controller-Setup-" + tag[1:] + "-x64.exe"
    sums = "SHA256SUMS.txt"
    executables = [a["name"] for a in metadata["assets"] if a["name"].lower().endswith(".exe")]
    if executables != [exe]:
        raise ValueError("Release must contain exactly one installer matching the tag")
    digests = {}
    for name in (exe, sums):
        asset, = [a for a in metadata["assets"] if a["name"] == name]
        file = folder / name
        if asset["state"] != "uploaded" or file.stat().st_size != asset["size"]:
            raise ValueError(f"Missing or partial asset {name}")
        with file.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        if asset.get("digest") != "sha256:" + digest:
            raise ValueError(f"GitHub digest mismatch for {name}")
        digests[name] = digest

    lines = (folder / sums).read_text(encoding="ascii").splitlines()
    if len(lines) != 1 or lines[0][64:] != "  " + exe or lines[0][:64].lower() != digests[exe]:
        raise ValueError("SHA256SUMS.txt does not match the installer name or contents")
    print(f"{tag} verified against GitHub and SHA256SUMS.txt")
    print(f"`{digests[exe]}  {exe}`")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("tag")
    parser.add_argument("folder", type=Path)
    args = parser.parse_args()
    check(args.folder, args.tag)
