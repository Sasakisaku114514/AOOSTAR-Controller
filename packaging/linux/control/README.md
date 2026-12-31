# NEX 395 Linux control lab

The GTK desktop and CLI run as the regular user. Only the optional local service has hardware access. The desktop shows the fan and power selectors when the service responds to the signed-in account. Selecting another model in the UI never enables writes. This is a test path for one confirmed configuration.

## Hardware tested

- Ubuntu x86-64, kernel `7.0.0-48-generic`, product and board `HCAIMAX-MI2`, BIOS `1.03`, Ryzen AI Max+ 395 with Radeon 8060S, SMU table `0x64020c`.
- The test host used a restricted build of the [Linux IT87 driver](https://github.com/torvalds/linux/commit/600a85f556b783b5c619c4b6a576d5b2471be1ca) for IT8613E revision C at 0x0a30. The service expects the `it8613` hwmon device under `it87.2608`, both automatic curves, both tachometers, PWM 2 and 3 and CPU temperature from `k10temp`. Fan A means channel 2 and B means 3. Physical fan locations have not been assigned.
- The driver and native SMU library are separate lab prerequisites. The normal installer does not install either. Avoid multiple fan controllers or competing SMU writers. Keep existing kernel lockdown, device permissions and module verification policies intact. The lab module was unsigned and leaves a [kernel taint flag](https://docs.kernel.org/admin-guide/tainted-kernels.html) for the boot session.

## Behavior

| Power selection | STAPM / slow PPT / fast PPT in W | Cooling after takeover |
| --- | --- | --- |
| Quiet | 55 / 65 / 80 | Quiet |
| Balanced | 85 / 95 / 110 | Balanced |
| Performance | 120 / 120 / 140 | Performance |
| Custom | 40–140, sustained limits capped at 120 | First suitable tier, retaining stronger cooling where possible |

The service uses the shared Windows presets, three to eight control points and hysteresis. The original presets are read-only. **New profile** opens the template chooser and the saved profile list. Changes stay in the editor until **Apply curve**. **Release control** returns both fans to automatic control and preserves the power limits and startup policy. Raising limits prepares cooling first. A power decrease is verified before lowering cooling. A failed fan check blocks increases and allows a strict reduction. A single fan action never changes power. Choosing a weaker curve asks for confirmation against the last verified limits. Each accepted action invalidates previous confirmations.

The loop runs about once per second even when the UI is paused or closed. At 90 °C the controller requests full duty. At 85 °C or above it blocks increases. Missing temperature, a fan write failure or three successive invalid tachometer samples trigger an attempt to run both fans at full duty. Monitoring resumes as readings recover. A failed write can leave the hardware state unknown. Check both tachometers before applying load.

The service observes `/sys/power/suspend_stats/success`. A new sleep cycle invalidates the SMU mapping and any pending confirmation. The next sample reevaluates the active curve and checks the power limits. Only a previously selected power mode can restore a lost cap, with up to five attempts while the power interface comes back. The service respects lower firmware limits. Fan-only sessions never request a power write. A new power choice or reset cancels pending retries.

On the test unit, full speed can appear as mode 0 with duty 255. This pair is accepted only for a 100% request. Both channels are checked before skipping an unchanged duty. During the first sample after wake a tachometer can briefly read zero. Power increases wait for both sensors.

## Startup choices

The optional system service runs before the desktop opens. It recovers any interrupted session first and checks both automatic curves. It reads the last saved policy once, before accepting commands. Starting the service with no saved targets leaves the hardware untouched.

| Desktop control | On startup |
| --- | --- |
| Power management → Restore power at startup | Enabled initially. Restores the last applied preset or custom wattage. Turning it off retains the target and stays off through later mode changes. Changing this switch alone never writes power. |
| Settings → Fans at startup → Never take over | Default. Leaves automatic cooling active, including when restoring a power limit. Choosing a mode manually still takes control. |
| Settings → Fans at startup → Ask at startup | Waits for the desktop to open. Always applies the profile and remembers the choice. Never keeps automatic control. Dismissing the prompt keeps Ask. |
| Settings → Fans at startup → Always take over | Restores the last applied curve after power is checked. With no saved curve, selects the tier for the current limits. |

Linux uses the limits read at startup as the ceiling. If any component would increase, it keeps the device limits and reports a skipped restore. A confirmed reduction in cooling applies only to that curve at the same or lower limits. A stronger power envelope can require fresh confirmation. The service never uses a saved setting as proof of a higher factory limit.

The service stores the selected account's validated settings in `/var/lib/aoostar-control/strategy.json` (root only). A failed request, unconfirmed edit or temporary reduction with failed cooling leaves the previous target intact. Named curves stay in the user's desktop profile. **Restore device defaults** clears the startup targets and returns the fan policy to Never. Stopping the daemon restores the current session's original hardware settings but keeps the startup choices. The temporary journal in `/run/aoostar-control/original.json` is only for recovery during the same boot.

## Build for a lab host

Build the managed programs from the repository root with .NET 10.

```sh
dotnet test AOOSTAR.slnx -c Release
dotnet publish src/AOOSTAR.Linux -c Release -o out/desktop
dotnet publish src/AOOSTAR.Linux.Control -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o out/control
```

Build the native library in a clean [RyzenAdj checkout](https://github.com/FlyGoat/RyzenAdj/tree/44438e1ba2bd5882b7ce68b6d2cfae9599fcf2b8) with libpci development headers. Review its hardware access path for the target system. On the lab host it used the existing privileged memory interface. The desktop never receives access to that interface.

```sh
gcc -shared -O2 -DNDEBUG -fPIC -D_LIBRYZENADJ_INTERNAL -Ilib \
    lib/api.c lib/cpuid.c lib/nb_smu_ops.c lib/linux/osdep_linux.c \
    lib/linux/osdep_linux_mem.c lib/linux/osdep_linux_smu_kernel_module.c \
    -lpci -lm -o libryzenadj.so
```

On a verified lab system with the matching hwmon driver already active, stage the reviewed executable and library in a root-only directory. The following example runs for one boot and grants access to the invoking desktop account. Run the commands from that account with the two build outputs in the current directory.

```sh
set -eu
test "$(id -u)" -gt 0
test "$(id -g)" -gt 0
dir=$(sudo mktemp -d /run/aoostar-bin-XXXXXXXX)
sudo install -m 0700 aoostar-control "$dir/"
sudo install -m 0600 libryzenadj.so "$dir/"
sudo install -d -o root -g root -m 0755 /run/aoostar-control
sudo systemd-run --collect --unit=aoostar-control \
    -p StateDirectory=aoostar-control -p StateDirectoryMode=0700 \
    -p Type=notify -p WatchdogSec=14s -p TimeoutStartSec=22s -p TimeoutStopSec=18s \
    -p UMask=0077 -p NoNewPrivileges=yes -p LimitCORE=0 -p ProtectHome=yes -p PrivateTmp=yes \
    -p "WorkingDirectory=$dir" -p "ExecStopPost=$dir/aoostar-control recover" \
    "$dir/aoostar-control" "$(id -u)" "$(id -g)"
```

The root-owned socket in `/run/aoostar-control` checks the connecting UID. It accepts status, curve, takeover, release, power, startup preference and reset requests. No arbitrary ports, device paths, SMU message IDs or shell commands are exposed. The process records the two automatic start values, the original curve fields and any changed power limits in a root-only journal before writing. The IT8613E manual PWM and automatic start share a register.

## Validation and shutdown

Open the desktop, use Ctrl+5 to select Balanced, then Ctrl+4 to check the linked preset and both RPM readings. Cancel a reduction once, confirm it once and verify that power stays Balanced. Verify the original settings with Restore device defaults. Stop the service with `sudo systemctl stop aoostar-control.service`. A stop attempts restoration and the post-stop helper retries any outstanding journal. Check the journal and both automatic modes before unloading a driver. Keep the service files and recovery journal intact if restoration fails.

## Staging an optional system service

From this directory, run as the desktop user with both fans under automatic control.

```sh
python3 -IS preflight.py
sh stage.sh ./private-stage /path/to/aoostar-control /path/to/libryzenadj.so
(cd private-stage && sha256sum -c SHA256SUMS)
```

The probe reads DMI, CPU identification and hwmon files. The service checks the SMU table when started. The staging script requires a new directory, records the intended user's numeric UID and GID and prepares a private tree for review. It leaves the live system untouched. Checksums verify the staged copies and do not establish the provenance of the inputs.

Install the reviewed files as root in root-owned directories and preserve the listed modes. Never point a privileged unit at a user-owned staging tree or run it alongside the transient service. The unit can be enabled when a matching driver is available at boot. The NEX lab host orders a separate board-specific driver check before the service. This private prerequisite is tied to the tested kernel, module build and BIOS. The general package does not supply it. Recheck prerequisites after kernel and firmware updates.

On a provisioned lab host, verify the installed unit with `systemd-analyze verify aoostar-control.service` before using `sudo systemctl enable --now aoostar-control.service`. Check `systemctl is-enabled aoostar-control.service` and `journalctl -b -u aoostar-control.service` after reboot. Use `sudo systemctl disable --now aoostar-control.service` to stop control and disable future starts. Neither command removes saved profiles.

The Ubuntu lab run covered 100 seconds of 28-worker CPU load on Performance and one 24-second s2idle cycle. Longer thermal runs, hibernation, other controllers and additional BIOS revisions still need separate validation.
