"""Bundle the untrimmed Release assemblies and a runnable .NET 10 sample."""
import shutil
from pathlib import Path

root = Path(__file__).resolve().parents[1]
release = root / "src/AOOSTAR.Linux.Core/bin/Release/net10.0"
template = root / "packaging/linux/core"
output = root / "artifacts/linux-core"

for directory, files in (
    (release, ["AOOSTAR.Linux.Core.dll", "AOOSTAR.Linux.Core.deps.json", "AOOSTARController.Domain.dll"]),
    (root, ["LICENSE"]),
    (template, ["README.md", "example/Program.cs", "example/Sample.csproj"]),
):
    for name in files:
        target = output / name
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(directory / name, target)

print(output)
