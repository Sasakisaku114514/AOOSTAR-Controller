#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."
root=$PWD
tmp=$(mktemp -d)
trap 'rm -rf -- "$tmp"' EXIT
work=$tmp/aoostarmonitor
mkdir -p "$work" "$root/dist"
cp -a packaging/fnos/{app,cmd,config,manifest} "$work/"
mkdir -p "$work/app/ui/images" "$work/wizard"
install -m644 packaging/linux/icon_64.png "$work/ICON.PNG"
install -m644 packaging/linux/icon_256.png "$work/ICON_256.PNG"
install -m644 packaging/linux/icon_*.png "$work/app/ui/images/"
install -m644 LICENSE "$work/app/LICENSE"
for hook in upgrade_init uninstall_init; do
    printf '%s\n' '#!/bin/bash' 'exec "$(dirname "$0")/main" stop' > "$work/cmd/$hook"
done
for hook in install_init install_callback upgrade_callback uninstall_callback config_init config_callback; do
    printf '%s\n' '#!/bin/bash' 'exit 0' > "$work/cmd/$hook"
done
chmod 755 "$work/cmd/"*
dotnet publish src/AOOSTAR.FnOS -c Release -r linux-x64 --self-contained true \
    -p:DebugType=None -p:DebugSymbols=false -o "$work/app/bin"
python3 - "$work" <<'PY'
import json, os, sys
from pathlib import Path
from shutil import copyfile
target = Path(sys.argv[1]) / 'app'
deps = json.loads((target/'bin/aoostar-fnos.deps.json').read_text())['libraries']
packages = Path(os.environ.get('NUGET_PACKAGES', Path.home()/'.nuget/packages'))
for key in deps:
    if not key.startswith('runtimepack.'):
        continue
    package, version = key[12:].lower().split('/')
    for f in ['LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT']:
        folder = packages/package/version
        src = next(p for p in folder.iterdir() if p.name.upper() == f)
        copyfile(src, target/(package+'-'+f))
PY

curl --fail --silent --show-error --location --proto '=https' --retry 3 \
    https://static2.fnnas.com/fnpack/fnpack-1.3.4-linux-amd64 -o "$tmp/fnpack"
printf '%s  %s\n' f1c8579c161b4dea79cbe193343a32a52b238a77312c73ade7672880408a0269 "$tmp/fnpack" | sha256sum -c -
chmod 755 "$tmp/fnpack"
(cd "$work" && "$tmp/fnpack" build --nosign)
package=("$work"/*.fpk)
test "${#package[@]}" -eq 1
test -s "${package[0]}"
mkdir -p "$tmp/verify/app"
tar -xf "${package[0]}" -C "$tmp/verify"
tar -xzf "$tmp/verify/app.tgz" -C "$tmp/verify/app"
test -x "$tmp/verify/app/bin/aoostar-fnos"
bash packaging/fnos/test.sh "$tmp/verify"
cp "${package[0]}" "$root/dist/aoostarmonitor-x86-debug.fpk"
(cd "$root/dist" && sha256sum aoostarmonitor-x86-debug.fpk > SHA256SUMS)
