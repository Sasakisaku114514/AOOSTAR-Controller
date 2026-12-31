# Optional CPU package power on Ubuntu

The monitor reads Linux powercap directly when the account can already read it. This optional integration is for a single `package-0` at `/sys/class/powercap/intel-rapl:0` with a restricted energy counter. Tested on Ubuntu 26.04 with systemd 259 and Python 3. It requires [systemd OpenFile](https://man7.org/linux/man-pages/man5/systemd.service.5.html) (253 or later) and the [powercap energy and range files](https://docs.kernel.org/power/powercap/powercap.html). Other platforms can run the desktop independently.

The system service manager opens only the package counter for reading. A sandboxed dynamic user converts energy deltas to one-second averages using elapsed boot time. The sampler exits after eight seconds without requests. The socket stays available for the next request. Its owner is the selected desktop user. The sampler checks the peer UID and sends one line such as `v1 package-0 13425` for 13.425 W, then closes the connection. It accepts no commands, paths or settings. No counter permissions change.

The app prefers a directly readable package counter and otherwise checks the local socket. A cold start requires a sample interval. A missing socket, an invalid response or a timeout leaves other sensors available. The dashboard labels AMD PPT separately and never adds it to package power.

## Install for the current desktop user

Run these commands from this directory as the intended desktop user. Check for an existing installation first. The socket alone is enabled at boot.

```sh
set -eu
test "$(id -u)" -ne 0
test "$(cat /sys/class/powercap/intel-rapl:0/name)" = package-0
test -x /usr/bin/python3
for f in /usr/local/libexec/aoostar-rapl.py /etc/systemd/system/aoostar-rapl.service /etc/systemd/system/aoostar-rapl.socket /run/aoostar-rapl.sock; do
    test ! -e "$f" && test ! -L "$f" || exit 1
done
unit=$(mktemp)
trap 'rm -f -- "$unit"' EXIT
sed "s/@USER@/$(id -un)/g" aoostar-rapl.socket.in > "$unit"
sudo install -D -o root -g root -m 0644 aoostar-rapl.py /usr/local/libexec/aoostar-rapl.py
sudo install -o root -g root -m 0644 aoostar-rapl.service /etc/systemd/system/aoostar-rapl.service
sudo install -o root -g root -m 0644 "$unit" /etc/systemd/system/aoostar-rapl.socket
sudo systemd-analyze verify /etc/systemd/system/aoostar-rapl.socket /etc/systemd/system/aoostar-rapl.service
sudo systemctl daemon-reload
sudo systemctl enable --now aoostar-rapl.socket
```

Run `aoostar-linux --json` as the desktop user. A reading with domain `CpuPackage` and channel `aoostar-rapl/package-0/average_mw` confirms that the helper supplied the measurement. JSON values use watts.

## Verify as the desktop user

Run `python3 test_rapl.py` to check the conversion, counter wrap and invalid samples locally. These tests do not need access to a running service or the hardware.

Run `python3 verify.py /path/to/aoostar-linux` as the account you selected. Use the launcher path if you run a local development build. The check triggers one ordinary monitoring request. It checks socket ownership, boot enablement, the restricted counter and the application’s actual data source without restarting the service.

For a boot test, save the output and repeat after a normal reboot, before manually starting any units. Check that `boot_unix` changed and that `socket_started_s_after_boot` agrees with the socket's startup in `journalctl -b -u aoostar-rapl.socket`. A successful check during the same boot only confirms current availability.

## Remove this integration

```sh
sudo systemctl disable --now aoostar-rapl.socket
sudo systemctl stop aoostar-rapl.service
sudo rm -f /etc/systemd/system/aoostar-rapl.socket /etc/systemd/system/aoostar-rapl.service /usr/local/libexec/aoostar-rapl.py
sudo systemctl daemon-reload
```
