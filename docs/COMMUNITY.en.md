# Windows community edition · 1.0.6 test build

**English** · [简体中文](COMMUNITY.md) · [Project overview](../README.md) · [1.0.6 changes and checklist](1.0.6.en.md) · [1.0.5 feature list](1.0.5.en.md)

[Installation](#install-and-uninstall) · [Mini window](#mini-window) · [Hardware testing](#testing-power-and-fan-control) · [Build from source](#build-from-source) · [Package an installer](#package-the-community-installer)

## Install and uninstall

This build targets **Windows 11 x64**. The main branch may have changed since an older installer was built. Use the Git tag for that installer to check the corresponding source.

**The community installer is unsigned.** In PowerShell, replace the example filename with the name of the file you downloaded and run the following command.

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\AOOSTAR-Controller-Setup.exe
```

Compare the result with the SHA-256 value from a trusted source. A matching hash confirms the file contents but cannot identify the publisher. If the source is unclear, the hash differs or Windows blocks the installer, cancel the installation and leave your security settings in place.

1. Uninstall any other edition first. The editions use the same Windows service names.
2. Run the installer and approve the administrator prompt. Choose the installation folder, model, language and shortcuts. The confirmation dialog defaults to **No**.
3. If you confirm, the installer sets up the controller, display watchdog and the Agent and Guardian services. If PawnIO is missing, it tries to install the official driver bundled with the installer. It adds no certificates to the Windows trust store.
4. After installation, upgrade or repair, select **Launch** to open the controller or **Close** to leave it closed. Closing the installer keeps the background services running.
5. Read and accept the usage notice on first launch. The controller checks the detected hardware before enabling controls. Selecting a model manually cannot enable hardware writes.

To uninstall, open **Windows Settings → Apps → Installed apps**. You can keep your personal settings. The PawnIO driver may remain on the system after you uninstall the app or interrupt installation.

## Close the main window

With **Ask before closing the window** enabled, clicking **×** gives you three options.

| Option | Result |
| --- | --- |
| Cancel | Keep the window open. |
| Minimize to taskbar | Keep the controller running with its current settings. Click the taskbar icon to restore the window. |
| Exit | Return fan control to the firmware and quit the app. |

If you turn off the confirmation, **×** exits immediately.

## Mini window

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

The strip is read-only. Open the main window to adjust power or cooling or select a different GPU.

## Testing power and fan control

This build retains the hardware write tests introduced in 1.0.1 for MACO PRO 6850H, MACO-L 7735U, WORK H 255, GT37 HX 370, GEM12 and GEM12+ PRO 8845HS. Power and fan control each have their own hardware checks.

On the **GT37**, each preset sets STAPM, slow PPT and fast PPT to the same value.

| Quiet | Balanced | Performance |
| --- | --- | --- |
| 35 W | 45 W | 54 W |

The 7735U and NEX 395 retain their own power limits.

MACO, MACO-L and WORK show only the CPU fan. On newly added test units, the controller tries only the first IT8613E control channel and requires matching speed feedback. Check that the fan speed actually responds to changes, then return control to the firmware. The chip, wiring and response still need verification on each unit.

### Linked fans on NEX 395

Linked control requires a detected NEX system with a Ryzen AI Max+ 395, BIOS 1.02 and valid speed readings from both fans.

Choose a preset or apply a curve under **Cooling**. Both fans receive the same duty cycle. Their RPM readings appear separately and may differ. Select **Auto fan** to return both fans to automatic firmware control. If a write or readback fails on either channel, the controller attempts to return both channels to the firmware.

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

The installer is written to `artifacts\community`. Add `-Offline` if all dependencies are cached.

The build script creates a one-time key to sign the internal configuration and component manifest. It does not ship the private key. The internal verification credentials expire after five years, at which point you need a new build. The EXE itself has no Windows code signature.

## Optional cloud services

Accounts, feedback and update checks have no production endpoint configured by default. For local testing, start the service with the following command.

```powershell
dotnet run --project src/AOOSTAR.Cloud -c Release -- --urls http://127.0.0.1:5086
```

Save a copy of [cloud.json.example](../src/AOOSTAR.Cloud/cloud.json.example) as `cloud.json` alongside the desktop host, then launch the controller.

Use HTTPS for remote services. The update check only queries the available version. See the [project license](../LICENSE) and [third-party notices](../THIRD-PARTY-NOTICES.en.md) for licensing and credits.
