#!/usr/bin/env bash
set -euo pipefail
source "$(dirname "$0")/packages.sh"
export G_DEBUG=fatal-criticals GSETTINGS_BACKEND=memory NO_AT_BRIDGE=1
scratch=$(mktemp -d)
export XDG_RUNTIME_DIR=$scratch
export XDG_CONFIG_HOME=$scratch/config
trap 'rm -rf -- "$scratch"' EXIT
app="$RUNNER_TEMP/aoostar-linux-x64/aoostar-linux"
mkdir -p previews

trap 'echo "Desktop smoke test failed at line $LINENO" >&2' ERR
# A separate launcher supplies simulated readings for the two public test pictures.
export GDK_BACKEND=x11
openbox >"$scratch/wm.log" 2>&1 &
wm=$!
sleep .5
open_window() {
    echo "Testing $1"
    "$@" >"$scratch/sample.log" &
    client=$!
    win=$(timeout 15 xdotool search --sync --onlyvisible --name '^AOOSTAR Monitor$' | head -n1)
    timeout 5 xdotool windowactivate --sync "$win"
    sleep 1
}
close_window() {
    xdotool key alt+F4
    timeout 5 xdotool search --sync --onlyvisible --name '^Close AOOSTAR Monitor$|^关闭 AOOSTAR Monitor$' >/dev/null
    sleep .2
    xdotool key Escape
    sleep .2
    kill -0 "$client"
    xdotool key alt+F4
    timeout 5 xdotool search --sync --onlyvisible --name '^Close AOOSTAR Monitor$|^关闭 AOOSTAR Monitor$' >/dev/null
    sleep .2
    xdotool key shift+Tab Return
    for i in {1..60}; do kill -0 "$client" 2>/dev/null || break; sleep .1; done
    if kill -0 "$client" 2>/dev/null; then echo 'Window did not close'; exit 1; fi
    wait "$client"
}
open_window "$app" --desktop
close_window
open_window "./dist/$appimage" --appimage-extract-and-run
close_window
open_window dotnet tests/AOOSTAR.Linux.DesktopSmoke/bin/Release/net10.0/AOOSTAR.Linux.DesktopSmoke.dll
grep -q '^Sample ' "$scratch/sample.log"
import -window "$win" previews/desktop-en.png
shortcut() {
    xdotool key --clearmodifiers "ctrl+$1"
    sleep .35
}
for page in {2..8}; do
    shortcut "$page"
    import -window "$win" "previews/page-en-$page.png"
done
shortcut 1
shortcut l
import -window "$win" previews/desktop-zh.png
xdotool mousemove --window "$win" 1110 38 click 1 mousemove 0 0
sleep .4
xclip -selection clipboard -out > "$scratch/report"
grep -q '处理器' "$scratch/report"
grep -q 'GEM12+ Pro' "$scratch/report"
grep -q 'card0-HDMI-A-1' "$scratch/report"
shortcut p
before=$(wc -l <"$scratch/sample.log")
sleep 2.4
test "$before" = "$(wc -l <"$scratch/sample.log")"
shortcut p
sleep .5
test "$(wc -l <"$scratch/sample.log")" -gt "$before"
grep -q 'restart=True' "$scratch/sample.log"
for page in {2..8}; do
    shortcut "$page"
    import -window "$win" "previews/page-$page.png"
done
shortcut 1
shortcut d
import -window "$win" previews/desktop-light.png
xdotool windowsize "$win" 900 610
sleep .5
import -window "$win" previews/desktop-small.png
shortcut l
import -window "$win" previews/desktop-small-en.png
close_window
kill "$wm"
echo "X11 packaged launch, language switch, clipboard, pause, resume, resize and exit passed"
unset GDK_BACKEND
# Exercise the actual published app, including its native libraries, on Wayland.
GDK_BACKEND=x11 weston --backend=x11-backend.so --socket=wayland-ci --idle-time=0 --log="$scratch/weston.log" &
weston_pid=$!
for i in {1..100}; do [[ -S "$scratch/wayland-ci" ]] && break; sleep .1; done
test -S "$scratch/wayland-ci" || { cat "$scratch/weston.log"; exit 1; }
WAYLAND_DISPLAY=wayland-ci GDK_BACKEND=wayland WAYLAND_DEBUG=1 "$app" --desktop --zh 2>"$scratch/wayland.log" &
client=$!
for i in {1..100}; do
    grep -q 'set_title.*AOOSTAR Monitor' "$scratch/wayland.log" && break
    kill -0 "$client" 2>/dev/null || break
    sleep .1
done
sleep 2
if ! kill -0 "$client" 2>/dev/null || ! grep -q 'set_title.*AOOSTAR Monitor' "$scratch/wayland.log"; then
    tail -50 "$scratch/wayland.log"
    tail -20 "$scratch/weston.log"
    exit 1
fi
kill "$client" "$weston_pid"
wait "$client" || true
wait "$weston_pid" || true
echo "Wayland window created"
