#!/usr/bin/env bash
set -euo pipefail
cd "${1:-dist}"
sha256sum -c SHA256SUMS
docker run --rm --network none -v "$PWD:/packages:ro" debian:bookworm-slim sh -ec '
    dpkg -i /packages/*.deb
    dpkg -V aoostar-linux
    aoostar-linux --json | grep -q "\"hardwareWrites\": false"
    dpkg --purge aoostar-linux
    test ! -L /usr/bin/aoostar-linux
    test ! -e /usr/lib/aoostar-linux
    test ! -e /usr/share/applications/aoostar-linux.desktop
'
docker run --rm --network none -v "$PWD:/packages:ro" quay.io/fedora/fedora:43 sh -ec '
    rpm -i /packages/*.rpm
    rpm -V aoostar-linux
    aoostar-linux --zh --html | grep -q "只读快照"
    rpm -e aoostar-linux
    test ! -L /usr/bin/aoostar-linux
    test ! -e /usr/lib/aoostar-linux
    test ! -e /usr/share/applications/aoostar-linux.desktop
'
image=(./*.AppImage)
test "${#image[@]}" -eq 1
"${image[0]}" --appimage-extract-and-run --json |
    python3 -c 'import json,sys; d=json.load(sys.stdin); assert d["kernel"] and d["hardwareWrites"] is False'
