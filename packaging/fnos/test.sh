#!/usr/bin/env bash
set -euo pipefail
cd "$1"
export TRIM_APPDEST="$PWD/app" TRIM_PKGVAR="$PWD/var" TRIM_TEMP_LOGFILE="$PWD/user-error"
mkdir -p "$TRIM_PKGVAR"
trap 'cmd/main stop' EXIT
socket="$TRIM_APPDEST/app.sock"
route=http://localhost/app/aoostarmonitor
admin=(-H 'X-Trim-Userid: 1000' -H 'X-Trim-Isadmin: true')
request() {
    curl --max-time 8 --unix-socket "$socket" -sS "$@"
}
expect() {
    local result
    result=$(request -o /dev/null -w '%{http_code}' "${@:2}")
    if [[ "$result" != "$1" ]]; then echo "Expected $1, got $result"; return 1; fi
}
stopped() {
    local result=0
    cmd/main status || result=$?
    [[ $result == 3 && ! -e "$socket" && ! -e "$TRIM_PKGVAR/monitor.pid" ]]
}
stopped
cmd/main start
cmd/main status
pid=$(cat "$TRIM_PKGVAR/monitor.pid")
cmd/main start
[[ "$(cat "$TRIM_PKGVAR/monitor.pid")" == "$pid" ]]
expect 403 "$route"
expect 403 "$route/snapshot.json" -H 'X-Trim-Userid: 1001' -H 'X-Trim-Isadmin: false'
expect 403 "$route/report.html" -H 'X-Trim-Isadmin: true'
expect 403 "$route" "${admin[@]}" -H 'X-Trim-Isadmin: false'
expect 404 http://localhost/ "${admin[@]}"
expect 405 "$route" "${admin[@]}" -X POST
request -f "$route" "${admin[@]}" > page
grep -q '导出报告' page
request -f "$route/report.html?lang=en" "${admin[@]}" > report
grep -q 'Device details' report
if grep -q '/app/aoostarmonitor' report; then exit 1; fi
request -f "$route/snapshot.json" "${admin[@]}" |
    python3 -c 'import json,sys; s=json.load(sys.stdin); assert s["hardwareWrites"] is False and s["kernel"]'
cmd/main stop
cmd/main stop
stopped
cmd/main start
cmd/upgrade_init
stopped
cmd/main start
cmd/uninstall_init
stopped
echo "Gateway and lifecycle checks passed"
