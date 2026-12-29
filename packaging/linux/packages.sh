#!/usr/bin/env bash
# Shared by packaging and smoke tests so older files in dist/ cannot select the build.
project_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")/../../src" && pwd)
version=$(python3 -c 'import sys, xml.etree.ElementTree as x
versions = {x.parse(path).findtext(".//Version") for path in sys.argv[1:]}
if len(versions) != 1:
    sys.exit("The desktop and core must use the same version")
print(versions.pop())' "$project_dir/AOOSTAR.Linux/AOOSTAR.Linux.csproj" "$project_dir/AOOSTAR.Linux.Core/AOOSTAR.Linux.Core.csproj")
[[ "$version" =~ ^([0-9]+\.[0-9]+\.[0-9]+)(-preview\.([0-9]+))?$ ]]
base=${BASH_REMATCH[1]}
preview=${BASH_REMATCH[3]:-}
debver=$base-1
release=1
if [[ -n "$preview" ]]; then
    debver="$base~preview.$preview-1"
    release="0.preview.$preview"
fi

deb="aoostar-linux_${debver}_amd64.deb"
rpm="aoostar-linux-$base-$release.x86_64.rpm"
appimage="AOOSTAR-Monitor-$version-x86_64.AppImage"
packages=("aoostar-$version-linux-x64.tar.gz" "aoostar-$version-linux-musl-x64.tar.gz" "$deb" "$rpm" "$appimage")
