# Windows community edition · 1.1.1.7

**English** · [简体中文](COMMUNITY.md) · [Project overview](../README.md) · [Download](https://github.com/Sasakisaku114514/AOOSTAR-Controller/releases/tag/v1.1.1.7) · [1.1.1.7 changes](1.1.1.7.en.md) · [USB panel guide](usb-panel-1.1.en.md) · [1.0.5 feature list](1.0.5.en.md)

[Installation](#install-and-uninstall) · [Mini window](#mini-window) · [Hardware testing](#testing-power-and-fan-control) · [Build from source](#build-from-source) · [Package an installer](#package-the-community-installer)

## Install and uninstall

This build targets **Windows 11 x64**. The `Windows` branch may have changed since an older installer was built. Use the Git tag for that installer to check the corresponding source.

**The community installer is unsigned.** In PowerShell, replace the example filename with the name of the file you downloaded and run the following command.

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\AOOSTAR-Controller-Setup-1.1.1.7-x64.exe
```

Compare the result with the SHA-256 value from a trusted source. A matching hash confirms the file contents but cannot identify the publisher. If the source is unclear, the hash differs or Windows blocks the installer, cancel the installation and leave your security settings in place.

1. Uninstall any other edition first. The editions use the same Windows service names.
2. Run the installer and approve the administrator prompt. Read the agreement and license on the first page. Select the checkbox and **Next** to review the installation options, or **Cancel** to stop. Returning to the agreement or switching its language clears the checkbox.
3. If you confirm, the installer sets up the controller, display watchdog and the Agent and Guardian services. If PawnIO is missing, it tries to install the official driver bundled with the installer. It adds no certificates to the Windows trust store.
4. After installation, upgrade or repair, select **Launch** to open the controller or **Close** to leave it closed. Closing the installer keeps the background services running.
5. The installed app recognizes the agreement recorded by setup. A standalone copy without a record may still prompt on first launch. The controller checks the detected hardware before enabling controls. Selecting a model manually cannot enable hardware writes.

To uninstall, open **Windows Settings → Apps → Installed apps**. You can keep your personal settings. The PawnIO driver may remain on the system after you uninstall the app or interrupt installation.

## Close the main window

With **Ask before closing the window** enabled, clicking **×** gives you three options.

| Option | Result |
| --- | --- |
| Cancel | Keep the window open. |
| Minimize to taskbar | Keep the controller running with its current settings. Click the taskbar icon to restore the window. |
| Exit | Close the desktop app and tray icon. The device service continues running. |

If you turn off the confirmation, **×** exits immediately.

Desktop confirmation dialogs scale up on larger windows. The main window keeps its theme and blocks input until you respond. Choose **Cancel** to resume using the window.

## Mini window

The floating orb and expanded strip share the main window’s taskbar entry. Use the sidebar to reopen the overlay.

Open **Mini panel** from the sidebar or the **Displays** page. G-FLIP defaults to **Panel**. To use the orb and strip instead, go to **Settings → Theme → Mini window → Floating strip**. The app reopens an active mini window in the selected style and preserves the built-in display's power and touch settings. Other models default to the floating strip.

### G-FLIP panel

The seasonal clock fills the built-in screen or floating panel with a landscape. A frosted glass panel on the right shows the readings. Each season has morning, daytime and night scenes. Custom photos and the gaming dashboard keep their own layouts.

### Orb and floating strip

The orb starts on the right side of the screen. It measures 56 × 56 logical pixels and follows Windows display scaling and the controller's light or dark theme.

| Action | Result |
| --- | --- |
| Click the orb | Expand to a 476 × 68 strip. Near the right edge, it opens to the left. |
| Click the CPU ring or press **Esc** while expanded | Collapse the strip to the orb. |
| Drag the ring or the readings | Move the mini window. |
| Double-click the expanded readings | Return to the main window. |
| Click the pin | Toggle always on top. |
| Click **×** or press **Esc** while collapsed | Close the mini window. |

**At the screen edge.** Drag the orb or strip to any edge of the work area and move the pointer away. After about 0.8 seconds, only a small tab remains. Hover over it or click it to restore the window.

**During a game or full-screen app.** The overlay hides by default when an app fills the same monitor. Under **Settings → Theme → Orb and strip in full screen**, you can also choose **Keep edge tab** or **Keep on top**. All three modes pass mouse input through to the underlying app. The overlay becomes interactive again when you switch away or leave full screen. An exclusive full-screen game may cover a pinned window.

### Read the metrics

Every 3 seconds the orb advances to the next available reading. It cycles through CPU usage, CPU temperature, CPU power, GPU usage, RAM usage and fan speed. It skips unavailable values and keeps valid **0 RPM** readings.

- The expanded ring shows CPU usage. Temperature and power are live CPU readings.
- GPU usage follows the adapter selected in the main window. RAM shows the percentage of system memory in use.
- MACO, MACO-L and WORK show CPU fan speed only. NEX 395 displays both speeds in fan 1, fan 2 order. A dash (**—**) indicates a missing or invalid reading.

The strip is read-only. Open the main window to adjust power or cooling or choose which GPU to monitor.

## Testing power and fan control

All Intel configurations, GOD Y and GOD Z support monitoring only. Power limits, fan control and power restoration at startup are unavailable. On GEM10, the N100 configuration is monitor only. GEM10 AMD configurations use the standard table. See the [model list](models-1.1.md) for other exceptions. Selecting another profile cannot grant write access.

Each cell lists STAPM, slow PPT and fast PPT in watts.

| Configuration | Quiet | Balanced | Performance |
| --- | --- | --- | --- |
| Standard AMD, including MACO 6850H, WORK H255 and G-FLIP HX370 | 30 / 35 / 40 | 40 / 45 / 54 | 45 / 54 / 65 |
| MACO, MACO-L or WORK with 7735U | 15 / 20 / 25 | 20 / 25 / 28 | 25 / 28 / 35 |
| AI Max 395 family, including NEX 395 and NEX 395S | 55 / 65 / 80 | 85 / 95 / 110 | 120 / 120 / 140 |
| GT37 with HX370 | 35 / 35 / 35 | 45 / 45 / 45 | 54 / 54 / 54 |

The main window and G-FLIP touchscreen share the same power and fan presets. In normal operation, selecting a power preset takes control of the fan and matches its profile. The controller checks cooling before raising power and waits for power readback before lowering the fan speed. Taking control of the fan or changing its profile keeps the power limits unchanged. Selecting a lower fan profile than the current power tier opens a separate confirmation window on the desktop. The G-FLIP touchscreen keeps the confirmation on the panel.

Firmware manages the fan by default on first launch. Upgrades preserve startup preferences. Select **Apply** to use custom curves or wattages. Applying a custom power limit also takes control of a firmware-managed fan.

For the standard table, MACO 6850H is the reference test machine. The 40, 54 and 65 W labels refer to fast PPT. Check all three limits in the power table at about 1, 10 and 60 seconds. The controller compares each limit to its target within 1 W. A command acknowledgement alone cannot confirm the result. A new change starts a new check.

In reduction-only mode, the main window and G-FLIP touchscreen enable only presets approved by the service. None of the three limits may rise and at least one must fall. A temporary reduction preserves the current fan strategy and startup settings. Presets remain disabled for stale readings, locked writes and monitoring-only models.

MACO, MACO-L and WORK show only the CPU fan. On newly added test units, the controller tries only the first IT8613E control channel and requires matching speed feedback. Check that the fan speed actually responds to changes, then return control to the firmware. The chip, wiring and response still need verification on each unit.

The AI Max 395 family allows a custom range of 40 to 140 W. STAPM and slow PPT are capped at 120 W. Fan wiring is board-specific. The 395S does not inherit the dual-fan mapping of the 395.

### Linked fans on NEX 395

Linked control requires a detected NEX system with a Ryzen AI Max+ 395, BIOS 1.02 and valid speed readings from both fans.

Choose a preset or apply a curve under **Cooling**. Both fans receive the same duty cycle. Their RPM readings appear separately and may differ. Select **Auto fan** to return both fans to automatic firmware control. If a fan does not respond, stop the workload and save a diagnostic report.

## Build from source

Install the .NET 10 SDK, the stable Rust MSVC toolchain, Visual Studio C++ Build Tools and the Windows SDK. Run these commands from the repository root.

```powershell
dotnet build AOOSTAR.slnx -c Release
dotnet test AOOSTAR.slnx -c Release --no-build
cargo build --manifest-path src/AOOSTAR.RustUI/Cargo.toml --release --locked
cargo test --manifest-path src/AOOSTAR.RustUI/Cargo.toml --release --locked
```

Rust provides the desktop UI, details pages and mini window. The .NET host handles the system tray and Windows integration. These commands build and test the components separately without registering services or installing drivers.

## Package the community installer

You need PowerShell 7.4 or later, the Microsoft Visual C++ x64 runtime and the [official PawnIO 2.2.0 installer](https://github.com/namazso/PawnIO/releases). Keep the PawnIO installer outside the repository. Its expected SHA-256 is `1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032`.

```powershell
.\tools\Build-Community.ps1 -PawnIoSetup 'D:\Downloads\PawnIO_setup.exe'
```

The installer and `SHA256SUMS.txt` are written to `artifacts\community\<tag>\`. See [versioning and release checks](WINDOWS-RELEASE.md). Add `-Offline` if all dependencies are cached.

The build script creates a one-time key to sign the internal configuration and component manifest. It does not ship the private key. The internal verification credentials expire after five years, at which point you need a new build. The EXE itself has no Windows code signature.

## Optional cloud services

Local diagnostic reports and GitHub Issues work without a cloud account. Accounts and update checks have no production endpoint configured by default. For local testing, start the service with the following command.

```powershell
dotnet run --project src/AOOSTAR.Cloud -c Release -- --urls http://127.0.0.1:5086
```

Save a copy of [cloud.json.example](../src/AOOSTAR.Cloud/cloud.json.example) as `cloud.json` alongside the desktop host, then launch the controller.

Use HTTPS for remote services. The update check only queries the available version. See the [project license](../LICENSE) and [third-party notices](../THIRD-PARTY-NOTICES.en.md) for licensing and credits.
