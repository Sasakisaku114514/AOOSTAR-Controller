#!/usr/bin/env bash
set -euo pipefail
source "$(dirname "$0")/packages.sh"
cd "${1:-dist}"
sha256sum "${packages[@]}" | cmp - SHA256SUMS
docker run --rm --network none -e "package=$deb" -v "$PWD:/packages:ro" debian:bookworm-slim sh -ec '
    dpkg -i "/packages/$package"
    dpkg -V aoostar-linux
    aoostar-linux --json | grep -q "\"hardwareWrites\": false"
    dpkg --purge aoostar-linux
    test ! -L /usr/bin/aoostar-linux
    test ! -e /usr/lib/aoostar-linux
    test ! -e /usr/share/applications/aoostar-linux.desktop
'
docker run --rm --network none -e "package=$rpm" -v "$PWD:/packages:ro" quay.io/fedora/fedora:43 sh -ec '
    rpm -i "/packages/$package"
    rpm -V aoostar-linux
    aoostar-linux --zh --html | grep -q "只读快照"
    rpm -e aoostar-linux
    test ! -L /usr/bin/aoostar-linux
    test ! -e /usr/lib/aoostar-linux
    test ! -e /usr/share/applications/aoostar-linux.desktop
'
"./$appimage" --appimage-extract-and-run --json |
    python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["kernel"] and d["hardwareWrites"] is False'
