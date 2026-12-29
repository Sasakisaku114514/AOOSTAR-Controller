"""Build standalone AOOSTAR Linux tarballs on a .NET 10 build host."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile

ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "src" / "AOOSTAR.Linux"
RUNTIMES = ("linux-x64", "linux-musl-x64")


def build(rid, dest):
    with tempfile.TemporaryDirectory(prefix="aoostar-build-") as folder:
        stage = Path(folder) / ("aoostar-" + rid)
        subprocess.run([
            "dotnet", "publish", str(PROJECT), "-c", "Release", "-r", rid,
            "--self-contained", "true", "-p:DebugType=None", "-p:DebugSymbols=false",
            "-o", str(stage),
        ], cwd=ROOT, check=True)
        deps = json.loads((stage / "aoostar-linux.deps.json").read_text(encoding="utf-8"))
        libraries = dict(item.split("/", 1) for item in deps["libraries"])
        version = libraries["aoostar-linux"]
        runtime = "Microsoft.NETCore.App.Runtime." + rid
        runtime_version = libraries["runtimepack." + runtime]
        cache = Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget" / "packages"))
        pack = cache / runtime.lower() / runtime_version
        for file in ["LICENSE", "README.md", "README.zh-CN.md"]:
            shutil.copyfile(ROOT / file, stage / file)
        for file in ["LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"]:
            shutil.copyfile(pack / file, stage / ("DOTNET-" + file))

        output = dest / f"aoostar-{version}-{rid}.tar.gz"
        with tarfile.open(output, "w:gz", compresslevel=6) as tar:
            for file in sorted(stage.iterdir()):
                if not file.is_file() or file.is_symlink():
                    raise ValueError(f"Unexpected publish item {file.name}")
                info = tar.gettarinfo(str(file), f"{stage.name}/{file.name}")
                info.mode = 0o755 if file.name in ("aoostar-linux", "createdump") else 0o644
                info.uid = info.gid = info.mtime = 0
                info.uname = info.gname = ""
                with file.open("rb") as stream:
                    tar.addfile(info, stream)
        with tarfile.open(output, "r:gz") as tar:
            app = tar.getmember(stage.name + "/aoostar-linux")
            if app.mode != 0o755 or tar.extractfile(app).read(4) != b"\x7fELF":
                raise ValueError("Expected an executable Linux app host")
        return output


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, default=ROOT / "dist")
    args = parser.parse_args()
    dest = args.out.resolve()
    dest.mkdir(parents=True, exist_ok=True)
    files = [build(rid, dest) for rid in RUNTIMES]
    with (dest / "SHA256SUMS").open("w", encoding="ascii", newline="\n") as sums:
        for package in files:
            digest = hashlib.sha256(package.read_bytes()).hexdigest()
            sums.write(f"{digest}  {package.name}\n")
            print(package)


if __name__ == "__main__":
    main()
