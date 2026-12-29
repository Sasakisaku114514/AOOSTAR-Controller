# AOOSTAR Controller · fnOS

**English** · [简体中文](README.zh-CN.md) · [Windows branch](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/Windows) · [Linux](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux) · [Security policy](SECURITY.md)

[Native fnOS package and test plan](docs/fnOS.md#english) · [Build checks](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/fnos.yml?query=branch%3AfnOS)

Unsigned x86-64 debug package using a dedicated app account and the fnOS unified gateway. Physical NAS verification and store review are pending.

## Shared Linux monitor

[![Linux preview](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml/badge.svg?branch=linux)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml?query=branch%3Alinux) [![ClamAV](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml/badge.svg?branch=linux)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml?query=branch%3Alinux)

**0.1.0-preview.1 · x86-64 · read-only**  
Check what your NAS, mini PC or virtualization host exposes before setting up monitoring. Run once over SSH, monitor continuously in a terminal, or save a standalone HTML report. No desktop, administrator privileges or preinstalled .NET runtime required. No daemon, network listener, kernel module or hardware control is installed.

## Try a build

Download `aoostar-linux-preview` from a successful [Linux preview run](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml?query=branch%3Alinux) while signed in to GitHub, then unpack the ZIP. Artifacts expire after 14 days. You can also build from source below. From the folder with the packages, check the architecture and C library.

```sh
uname -m
ldd --version 2>&1 | head -n 2
sha256sum -c SHA256SUMS
```

| Target | Archive | Validation focus |
| --- | --- | --- |
| Ubuntu, Debian on x86-64 | `linux-x64` for glibc | CLI and report generation. Physical sensor coverage varies by board and driver. |
| Proxmox VE | `linux-x64` on the host | Records the actual kernel and flags the `-pve` suffix separately. Host validation pending. |
| fnOS, geakOS, custom NAS images | Match the installed libc on x86-64 | Check OS and kernel separately, permissions, sensor visibility and USB IDs on real devices. Pending. |
| Alpine and other musl environments | `linux-musl-x64` | Separate runtime. Minimal images may lack required native libraries. |

## Choose a distribution format

**1. System package** — install one package on a supported x86-64 host. Run the monitor as an ordinary user. No service starts on install.

| System | Install | Remove |
| --- | --- | --- |
| Debian / Ubuntu | `sudo apt install ./aoostar-linux_*_amd64.deb` | `sudo apt remove aoostar-linux` |
| Fedora | `sudo dnf install ./aoostar-linux-*.x86_64.rpm` | `sudo dnf remove aoostar-linux` |

```sh
aoostar-linux --watch
```

**2. Portable AppImage** — use the glibc x86-64 build from a terminal. The last command is an alternative for hosts without FUSE. It needs an executable temporary directory. Delete the AppImage to remove it.

```sh
chmod +x AOOSTAR-Monitor-*-x86_64.AppImage
./AOOSTAR-Monitor-*-x86_64.AppImage --watch
./AOOSTAR-Monitor-*-x86_64.AppImage --appimage-extract-and-run --json
```

**Archive fallback** — use a tarball on musl or a restricted NAS host. For glibc use the commands below. For musl replace `linux-x64` with `linux-musl-x64` in both paths. Keep the entire directory together and run it as a regular user from a location that allows execution.

```sh
tar -xzf aoostar-0.1.0-preview.1-linux-x64.tar.gz
cd aoostar-linux-x64
./aoostar-linux
./aoostar-linux --json > snapshot.json
./aoostar-linux --html > report.html
./aoostar-linux --watch
```

Use Ctrl+C to stop the two-second monitor. Add `--zh` for Chinese terminal or HTML labels. The report is a snapshot you can open offline. To remove the preview, delete its extracted directory and any reports you saved.

## What the readings mean

- The first CPU sample uses a short interval. CPU topology and memory come from procfs. Containers may expose host totals. The environment check is best effort. A lack of virtualization markers does not prove the host is physical.
- Model names use the shared AOOSTAR catalog as display hints. VMs and containers detected by the probe omit machine and BIOS date. Test on the host to assess actual board support.
- The [hwmon interface](https://docs.kernel.org/hwmon/sysfs-interface.html) provides labeled temperatures, fan RPM and power where available. The report keeps the original driver and channel names. A fan reading of zero is valid. Missing values appear as a dash or JSON `null`. The probe skips the `drivetemp` driver.
- Graphics devices show PCI IDs and driver-provided usage and VRAM counters. Matching USB IDs (`0416:90a1`) are only panel candidates. The application never opens a serial port.
- No fan, SMU, power limit, display or BIOS writes are implemented. Linux support is independent of the Windows model control matrix. This preview covers monitoring only.

Before reporting a problem, review the snapshot locally. Include OS, kernel, board, expected and observed values, plus the relevant driver and channel. The probe does not request serial numbers, machine IDs or hostnames. Review any vendor-provided labels before sharing. The output stays local unless you share it.

## Build and test

Use the .NET 10 SDK and Python 3.9+ on a build machine. The Linux project references [the shared domain library](src/AOOSTAR.Domain) directly. The Windows solution and installer are independent.

```sh
git clone --branch linux --single-branch https://github.com/Sasakisaku114514/AOOSTAR-Controller.git
cd AOOSTAR-Controller
dotnet test tests/AOOSTAR.Domain.Tests -c Release
dotnet test tests/AOOSTAR.Linux.Tests -c Release
python3 tools/package-linux.py
```

The Python command creates two tarballs and `SHA256SUMS` in `dist/`. For all three distribution files, on Ubuntu x86-64 install `rpm squashfs-tools desktop-file-utils curl` and run `bash packaging/linux/build.sh`. The script verifies the pinned AppImage loader and license before use. CI exercises Linux monitoring on Ubuntu and runs the packaged binaries in unprivileged Debian and Alpine containers. Debian and Fedora tests install and remove the packages. The AppImage runs in extraction mode. Only packages and checksums are uploaded as build artifacts. No runner reports are included.

Next steps are to validate real NAS and PVE hosts, map sensors to specific boards and test the GEM12 / WTR Max USB panel separately. Hardware controls need per-model testing before they can be offered on Linux.

[License](LICENSE) · [Linux code](src/AOOSTAR.Linux) · [Tests](tests/AOOSTAR.Linux.Tests)
