#!/bin/sh
# Build a private staging tree for a reviewed daemon and native library.
set -eu
if [ "$#" -ne 3 ] || [ "$(id -u)" -eq 0 ]; then
    echo "Usage (as desktop user): sh stage.sh NEW_DIR AOOSTAR_CONTROL LIBRYZENADJ_SO" >&2
    exit 2
fi
test "$(id -g)" -ne 0
test -x "$2"
test -s "$3"
base=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
umask 077
mkdir -m 0700 -- "$1"
dest=$(CDPATH='' cd -- "$1" && pwd)
lib="$dest/usr/local/libexec/aoostar-control"
etc="$dest/etc/aoostar-control"
install -d -m 0755 "$dest/etc/systemd/system" "$dest/usr/local/libexec"
install -d -m 0700 "$etc" "$lib"
install -m 0700 -- "$2" "$lib/aoostar-control"
install -m 0600 -- "$3" "$lib/libryzenadj.so"
install -m 0700 -- "$base/preflight.py" "$lib/preflight.py"
install -m 0644 -- "$base/aoostar-control.service" "$dest/etc/systemd/system/"
printf 'DESKTOP_UID=%s\nDESKTOP_GID=%s\n' "$(id -u)" "$(id -g)" >"$etc/desktop"
cd "$dest"
sha256sum etc/aoostar-control/desktop etc/systemd/system/aoostar-control.service \
    usr/local/libexec/aoostar-control/* >SHA256SUMS
echo "Staged for review in $dest. No service or kernel module was installed."
