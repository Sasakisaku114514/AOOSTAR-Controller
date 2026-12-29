#!/usr/bin/env bash
# Convert the glibc runtime archive into native packages and a type-2 AppImage.
set -euo pipefail
export LC_ALL=C
root=$(cd "$(dirname "$0")/../.." && pwd)
cd "$root"
out=$(realpath "${1:-dist}")
tools=$root/packaging/linux
tmp=$(mktemp -d)
trap 'rm -rf -- "$tmp"' EXIT
version=$(python3 -c 'import xml.etree.ElementTree as x; print(x.parse("src/AOOSTAR.Linux/AOOSTAR.Linux.csproj").findtext(".//Version"))')
[[ "$version" =~ ^([0-9]+\.[0-9]+\.[0-9]+)(-preview\.([0-9]+))?$ ]]
base=${BASH_REMATCH[1]}
preview=${BASH_REMATCH[3]:-}
debver=$base-1
release=1
if [[ -n "$preview" ]]; then
    debver="$base~preview.$preview-1"
    release="0.preview.$preview"
fi

(cd "$out" && sha256sum -c SHA256SUMS)
tar -xzf "$out/aoostar-$version-linux-x64.tar.gz" -C "$tmp"
stage=$tmp/root
install -d "$stage/usr/lib" "$stage/usr/bin" "$stage/usr/share/doc/aoostar-linux"
cp -a "$tmp/aoostar-linux-x64" "$stage/usr/lib/aoostar-linux"
for file in LICENSE README.md README.zh-CN.md DOTNET-LICENSE.TXT DOTNET-THIRD-PARTY-NOTICES.TXT; do
    mv "$stage/usr/lib/aoostar-linux/$file" "$stage/usr/share/doc/aoostar-linux/"
done
ln -s ../lib/aoostar-linux/aoostar-linux "$stage/usr/bin/aoostar-linux"
desktop-file-validate "$tools/aoostar-linux.desktop"
install -Dm644 "$tools/aoostar-linux.desktop" "$stage/usr/share/applications/aoostar-linux.desktop"
for size in 64 256; do
    icon="$stage/usr/share/icons/hicolor/${size}x${size}/apps/aoostar-linux.png"
    install -Dm644 "$tools/icon_$size.png" "$icon"
done

# Both package managers own every installed file. No install scripts, service or sudoers rules.
mkdir -p "$tmp/deb/DEBIAN"
cp -a "$stage/usr" "$tmp/deb/"
cp "$stage/usr/share/doc/aoostar-linux/LICENSE" "$tmp/deb/usr/share/doc/aoostar-linux/copyright"
cat > "$tmp/deb/DEBIAN/control" <<EOF
Package: aoostar-linux
Version: $debver
Architecture: amd64
Section: utils
Priority: optional
Maintainer: AOOSTAR Controller contributors <source-export@localhost.invalid>
Homepage: https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux
Depends: libc6, libgcc-s1, libstdc++6, zlib1g
Recommends: libgtk-3-0t64 | libgtk-3-0
Description: Read-only hardware monitor for AOOSTAR systems
 Provides a GTK 3 desktop window, terminal monitoring, JSON snapshots and local HTML reports.
EOF
dpkg-deb --root-owner-group -Zxz --build "$tmp/deb" "$out/aoostar-linux_${debver}_amd64.deb"

mkdir -p "$tmp/rpm"/{BUILD,BUILDROOT,RPMS,SOURCES,SPECS,SRPMS}
cat > "$tmp/rpm/SPECS/aoostar.spec" <<EOF
Name: aoostar-linux
Version: $base
Release: $release
Summary: Read-only hardware monitor for AOOSTAR systems
License: LicenseRef-MITNC-1.0 AND MIT
URL: https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux
ExclusiveArch: x86_64
AutoReqProv: no
Requires: glibc, libgcc, libstdc++, zlib
Recommends: gtk3
%global debug_package %{nil}
%global __os_install_post %{nil}

%description
Provides a GTK 3 desktop window, terminal monitoring, JSON snapshots and local HTML reports.

%install
mkdir -p "%{buildroot}"
cp -a "$stage/usr" "%{buildroot}/"

%files
/usr/bin/aoostar-linux
/usr/lib/aoostar-linux
/usr/share/applications/aoostar-linux.desktop
/usr/share/icons/hicolor/*/apps/aoostar-linux.png
/usr/share/doc/aoostar-linux
EOF
rpmbuild --define "_topdir $tmp/rpm" -bb "$tmp/rpm/SPECS/aoostar.spec"
cp "$tmp/rpm/RPMS/x86_64/"*.rpm "$out/"

# Pin the type-2 loader and its attribution to one upstream release.
fetch() {
    curl --retry 3 --fail --silent --show-error --location --proto '=https' "$1" -o "$2"
    printf '%s  %s\n' "$3" "$2" | sha256sum -c -
}
fetch https://github.com/AppImage/type2-runtime/releases/download/20251108/runtime-x86_64 \
    "$tmp/runtime" 2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d
fetch https://raw.githubusercontent.com/AppImage/type2-runtime/20251108/LICENSE \
    "$stage/usr/share/doc/aoostar-linux/APPIMAGE-LICENSE" aa154fc9070614bbe7921f89db11efd1dba7a1f3a41685958110e2230f9c0ca1
install -m755 "$tools/AppRun" "$stage/AppRun"
ln -s usr/share/applications/aoostar-linux.desktop "$stage/aoostar-linux.desktop"
ln -s usr/share/icons/hicolor/256x256/apps/aoostar-linux.png "$stage/aoostar-linux.png"
ln -s aoostar-linux.png "$stage/.DirIcon"
mksquashfs "$stage" "$tmp/image" -noappend -all-root -comp gzip -no-progress
image="$out/AOOSTAR-Monitor-$version-x86_64.AppImage"
cat "$tmp/runtime" "$tmp/image" > "$image"
chmod 755 "$image"
(cd "$out" && sha256sum ./*.tar.gz ./*.deb ./*.rpm ./*.AppImage > SHA256SUMS)
