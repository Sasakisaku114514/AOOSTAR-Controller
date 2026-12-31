# Linux desktop coverage

The comparison target is the Windows 1.1.1.7 community edition. The features below describe the development tree. Published Linux Preview 4 packages predate these changes.

## Ubuntu on NEX 395

| Windows feature | Linux implementation | Where to check |
| --- | --- | --- |
| Overview and device identification | Automatic detection and searchable display override. The selected name never enables hardware access. Device copy includes CPU, OS, kernel, BIOS version and date, without a serial number. | Click the model or press Ctrl+M on Overview. Open Device details to copy. |
| Performance | CPU usage history, core and thread counts, frequency, temperature, governor, memory and cache. GPU load, PCI ID, VRAM, GTT, temperature, clock, VBIOS and power where exposed. GPU selection or six-second rotation on multi-GPU systems. | Performance, Ctrl+U or Ctrl+G. Only the 8060S was tested on hardware. |
| Storage | Root filesystem capacity, used and available space. Individual disks, partitions, firmware, negotiated NVMe link, cached SMART warnings, hours and temperature. | Storage, Ctrl+S. Esc returns. Missing SMART information is shown as unavailable. |
| Power | The NEX 395 panel shows measured watts, temperature and four profiles. Power details contains the history and separate APU and GPU readings. Without the service, the page shows monitoring and available Linux power profiles. | Ctrl+5 opens the page. Quiet, Balanced and Performance apply immediately. Custom opens the slider and watt input. Only Apply commits the draft. The check mark stays on the active mode until the service accepts a change. |
| Fans | The NEX 395 lab service drives both fans from one curve and reads two tachometers. Three fixed curves and a custom editor use the Windows curve definitions. | Ctrl+4. Choose New profile and a preset to edit a copy. Drag points or use the arrow keys and +/− buttons. Add, remove, undo and redo work on the draft. Only Apply curve sends a custom fan request. Reducing cooling below the recommended tier asks for confirmation and leaves power unchanged. |
| Fan profiles | Save up to 20 named curves per user. Loading, saving, reverting or deleting a profile does not affect the running curve. A newly opened editor starts from the active curve, the last applied custom curve or Balanced. | Open New profile, select a saved name to load it, use Save to update it or Save as for another name. Profiles live in `fan-profiles.json` beside the desktop preferences. Applying a curve stores the last applied points separately. |
| Compact view | Click to expand and collapse, three-second rotation, optional keep-above, no focus request, taskbar exclusion hint. | Ctrl+K. Right-drag to move where the compositor permits. |
| Display | Separate live desktop dashboard in a window or on a selected monitor. Layout changes drop the fullscreen request. | Displays, Ctrl+J to toggle the window, Esc to leave fullscreen. Actual placement depends on the desktop. |
| Preferences | Seven interface languages, light and dark themes, 0.5/1/2 s refresh, pause, login launch for recognized desktop installations, separate confirmation window with cancel, minimize and quit. | Settings. Local preferences under the XDG config directory in aoostar-linux/desktop.json. Login launch is off by default. |
| Diagnostics | Copy or save an HTML snapshot locally and open GitHub Issues manually. The app never submits a report. | Ctrl+R to copy. Ctrl+E on Settings to save. Reports use English or Simplified Chinese. |

## Integration points

- The [NEX 395 control service](../packaging/linux/control/README.md) is a separate opt-in lab component. The desktop runs as the regular user. Closing the window or pausing charts leaves control active. With the tested driver present, systemd can restore settings before login. The switch on Power (Ctrl+5) controls restoration at startup. It leaves the running limits unchanged. Settings (Ctrl+8) offers Ask, Always or Never for fan takeover. Fan control (Ctrl+4) lets you take or release both fans without changing power or startup preferences. Device defaults clears startup targets and restores the previous limits and automatic curves. The standard packages do not load the test driver.

- Standard kernel readings use procfs and sysfs. [Optional RAPL sampling](../packaging/linux/rapl/README.md) serves one account. Its measurement window is one second even at the fastest display refresh. APU PPT and package power overlap. The application keeps them separate.
- Cached SMART uses UDisks2 over the system bus. Queries never request a refresh or self-test. The summary can be older than the current temperature. Partition sizes differ from filesystem sizes and reserved blocks may affect available space.
- System power profiles use the UPower PowerProfiles interface via busctl as the desktop user. The UI hides the selector if the service is missing. CLI reports and sampling only read. The NEX 395 policy allows switching from an active local session. The SSH test received access denied and kept the performance profile selected. A private D-Bus test double accepted balanced and the UI followed the readback. Successful switching from an active physical desktop remains unverified.

## Remaining Windows features

1. Boot restoration has been verified on the NEX 395 lab host only. Signed driver delivery, longer load tests and support for additional boards and BIOS versions remain open. Linux system profiles do not apply the Windows watt tables.
2. The custom editor supports three to eight points, with the last fixed at 100 °C and 100% duty. One Ubuntu s2idle cycle preserved a custom fan curve and the Balanced power limits. Other sleep modes are untested.
3. The G-FLIP touch UI, saved monitor layouts, seasonal themes and GEM12/WTR USB screen handshake, power, GIF import and playback still require dedicated ports and hardware tests. The desktop dashboard only uses graphical desktop outputs.
4. The compact view still needs edge retraction, per-game fullscreen behavior and tray integration. Compositor behavior for always-on-top and taskbar hints needs verification on physical desktops.
5. Installer consent, distribution-specific updates and fresh DEB, RPM and AppImage builds still need validation. A lab build is separate from a public release.
