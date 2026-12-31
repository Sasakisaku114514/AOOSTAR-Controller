# AOOSTAR Controller for Linux

> [!IMPORTANT]
> **In development.** The standard packages provide monitoring and desktop features. Fan and power control have been tested on one Ubuntu NEX 395 with a separately installed [control service](packaging/linux/control/README.md). The fnOS and GEAK OS ports are on hold.

**English** · [简体中文](README.zh-CN.md) · [Windows branch](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/Windows) · [fnOS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/fnOS) · [geakOS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/geakOS) · [Security policy](SECURITY.md)

[![Linux preview](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml/badge.svg?branch=linux)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml?query=branch%3Alinux) [![ClamAV](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml/badge.svg?branch=linux)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml?query=branch%3Alinux)

**0.1.0-preview.4 · Linux x86-64 · Development branch**

**AOOSTAR Monitor** shows CPU load, memory, graphics, storage and the sensors your kernel exposes. Use Settings to choose a language, theme and sampling interval. The desktop runs as your regular account. Standard packages install no hardware service or kernel driver.

![AOOSTAR Monitor in English](docs/screenshots/linux/desktop-en.png)

*GTK 3 desktop on X11 with [sample data](tests/AOOSTAR.Linux.DesktopSmoke/Program.cs). Your board and drivers determine which readings appear.*

## Power and cooling on the NEX 395

![Power profiles in English on Ubuntu](docs/screenshots/linux/power-en.png)

Open **Power** with `Ctrl+5`. Quiet, Balanced and Performance apply immediately and select a matching fan curve. Custom opens a draft. Adjust the wattage and choose **Apply** to change both limits and cooling, or **Cancel** to keep the current mode. The header shows measured power and temperature. Open **Power details** for the graph and individual sensors.

**Restore power at startup** controls the next boot. Change fan startup behavior separately in Settings (`Ctrl+8`). Choosing a fan curve with `Ctrl+4` leaves power unchanged. [Desktop features and tested limits](docs/LINUX-PARITY.md)

## Using the desktop

The sidebar and overview follow the Windows layout. Your Linux desktop environment manages the window frame, resizing and maximization.

| Pages | What you can do |
| --- | --- |
| Overview and Performance | Check CPU and memory, the last 60 CPU samples, GPU PCI IDs and available VRAM counters. |
| Storage | Compare total, used and available space. Inspect disks, partitions and cached SMART data where available. |
| Fan control and Power | Read temperatures, RPM and power. Without the control service, the desktop shows monitoring and any power profiles exposed by Linux. |
| Displays | See outputs reported as connected by the kernel and a separate count of candidate USB panels. |
| Device details and Settings | Inspect system, BIOS and application versions, change language or theme, pause or resume updates. |

**Shortcuts**　Use `Ctrl+1` through `Ctrl+8` in sidebar order. Press `Ctrl+P` to pause or resume, `Ctrl+R` to copy a text report, `Ctrl+L` to switch between English and Simplified Chinese and `Ctrl+D` to change theme. Settings offers seven languages and saves preferences locally.

## Choose your download

Sign in to GitHub, open a successful [Linux preview run](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml?query=branch%3Alinux) and scroll to **Artifacts**. Extract the entire **`aoostar-linux-preview`** ZIP. Builds are kept for 14 days. Developers can download [`aoostar-linux-core`](#embed-the-linux-core) separately.

| Environment | File | Start here |
| --- | --- | --- |
| Debian or Ubuntu desktop | `.deb` | `sudo apt install ./aoostar-linux_*_amd64.deb` |
| Fedora desktop | `.rpm` | `sudo dnf install ./aoostar-linux-*.x86_64.rpm` |
| Other glibc desktops | `.AppImage` | Make it executable, then open it from your file manager. |
| glibc host without a desktop | `*-linux-x64.tar.gz` | Extract and run the terminal app. |
| Alpine or another musl host | `*-linux-musl-x64.tar.gz` | Use the separate musl runtime archive. |

Before installing, check the architecture, C library and package checksums from the extracted folder. Pick just one format.

```sh
uname -m
ldd --version 2>&1 | head -n 2
sha256sum -c SHA256SUMS
```

### Open the monitor

After installing the DEB or RPM, choose **AOOSTAR Monitor** from the applications menu or run `aoostar-linux --desktop`. The window uses GTK 3 on X11 or Wayland. If GTK is missing, install your distribution's runtime (`libgtk-3-0` on Debian 12, `libgtk-3-0t64` on Ubuntu 24.04 or `gtk3` on Fedora). The runtime archives and desktop builds include .NET.

For the portable AppImage, run these commands in the download directory.

```sh
chmod +x AOOSTAR-Monitor-*-x86_64.AppImage
./AOOSTAR-Monitor-*-x86_64.AppImage --desktop
```

Without FUSE, run `./AOOSTAR-Monitor-*-x86_64.AppImage --appimage-extract-and-run --desktop` with an executable temporary directory. To uninstall, delete the AppImage or run `sudo apt remove aoostar-linux` or `sudo dnf remove aoostar-linux` for the installed package.

### Use a terminal or export a report

No GTK or graphical session is required. For musl, replace `linux-x64` with `linux-musl-x64` in both paths. Keep the extracted directory intact. With a system package, skip the first two commands and use `aoostar-linux` without `./`.

```sh
tar -xzf aoostar-*-linux-x64.tar.gz
cd aoostar-linux-x64
./aoostar-linux --version
./aoostar-linux --json > snapshot.json
./aoostar-linux --html > report.html
./aoostar-linux --watch
```

Stop live monitoring with **Ctrl+C**. Use `--jsonl` to stream one JSON object per sample, or omit the mode for a single text snapshot. Open the HTML file offline. Pass `--zh` or `--en` to select the language. To remove an archive build, delete the extracted directory and any reports you saved.

## What the readings mean

- The first CPU sample uses a short interval. CPU topology and memory come from procfs. Containers may expose host totals. The environment check is best effort. A lack of virtualization markers does not prove the host is physical.
- Model names use the shared AOOSTAR catalog as display hints. VMs and containers detected by the probe omit machine and BIOS date. Test on the host to assess actual board support.
- The [hwmon interface](https://docs.kernel.org/hwmon/sysfs-interface.html) provides labeled temperatures, fan RPM and power where available. The report keeps the original driver and channel names. A fan reading of zero is valid. Missing values appear as a dash or JSON `null`. The probe skips the `drivetemp` driver.
- Graphics devices show PCI IDs and driver-provided usage and VRAM counters. Matching USB IDs (`0416:90a1`) are only panel candidates. The application never opens a serial port.
- CLI sampling is read-only. The optional NEX 395 control service requires a matching board, BIOS and driver. Selecting a model in the desktop cannot grant hardware access. USB panel and BIOS writes remain unavailable.

Before reporting a problem, review the snapshot locally. Include OS, kernel, board, expected and observed values, plus the relevant driver and channel. The probe does not request serial numbers, machine IDs or hostnames. Review any vendor-provided labels before sharing. The output stays local unless you share it.

## Embed the Linux core

Download **`aoostar-linux-core`** from the same run. Extract the kit and run `dotnet run --project example/Sample.csproj` on Linux with the .NET 10 SDK. It includes both managed assemblies and a [sample project](packaging/linux/core). It has no dependency on the desktop app.

Reference `src/AOOSTAR.Linux.Core/AOOSTAR.Linux.Core.csproj` from .NET 10 and reuse a sampler for CPU deltas. Root filesystem usage excludes reserved free blocks. The current user may see less available space.

```csharp
var monitor = new AOOSTAR.Linux.LinuxMonitor();
var snapshot = await monitor.ReadAsync();
Console.WriteLine(snapshot.ToJson());
```

## Build and test

Use the .NET 10 SDK and Python 3.9+ on a build machine.

```sh
git clone --branch linux --single-branch https://github.com/Sasakisaku114514/AOOSTAR-Controller.git
cd AOOSTAR-Controller
dotnet build AOOSTAR.slnx -c Release
dotnet test AOOSTAR.slnx -c Release --no-build
python3 tools/package-linux-core.py
python3 tools/package-linux.py
```

The scripts create the developer kit in `artifacts/linux-core/`, then two runtime archives and `SHA256SUMS` in `dist/`. For DEB, RPM and AppImage builds, install `rpm squashfs-tools desktop-file-utils curl` on Ubuntu x86-64 and run `bash packaging/linux/build.sh`.

Windows source files remain in the repository. The [Linux solution](AOOSTAR.slnx) builds only the [monitoring core](src/AOOSTAR.Linux.Core), [shared model catalog](src/AOOSTAR.Domain), [desktop and terminal app](src/AOOSTAR.Linux) and tests. The packages contain no Windows UI, device service or drivers.

## Validation scope

| Environment | Checks |
| --- | --- |
| NEX 395 on Ubuntu 26.04.1 LTS, BIOS 1.03 | Power presets, custom watts, linked fans, startup preferences, reboot recovery and device defaults on one test machine |
| Ubuntu 24.04 runner | Monitoring and exports, standalone library example, virtual X11 interactions, Wayland window startup and extracted AppImage |
| Debian 12 and Fedora 43 containers | Package installation, CLI execution, integrity and removal |
| Debian 12 and Alpine containers | Non-root JSON sampling on a read-only filesystem without network access |

These checks cannot establish sensor coverage for a specific board or compatibility with every desktop. The `pveKernel` flag identifies the `-pve` kernel suffix. Proxmox VE host testing is pending. Track NAS work separately for [fnOS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/fnOS) and [GEAK OS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/geakOS).

[Build workflow](.github/workflows/linux.yml) · [Core tests](tests/AOOSTAR.Linux.Tests) · [Desktop checks](packaging/linux/desktop-test.sh) · [License](LICENSE)
