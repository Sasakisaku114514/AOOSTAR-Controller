# USB serial panel protocol and validation for 1.1.x

**English** · [简体中文](usb-panel-1.1.md) · [Project overview](../README.md)

The host protocol was recovered by static inspection of AOOSTAR-X 1.3.6. The Windows adapter and offline encoder are available for testing. **Hardware validation is pending** for each model and panel revision. Nominal panel size is 76.2 mm × 31.2 mm.

| Host | Panel model key | Legacy layout |
| --- | --- | --- |
| GEM12 Pro | `gem12pro` | GEM12 |
| GEM12 Pro Max | `gem12promax` | GEM12 |
| GEM12+ Pro | `gem12pluspro` | GEM12 |
| NAS WTR Max AMD | `wtrmaxamd` | WTR MAX |
| NAS WTR Max Intel | `wtrmaxintel` | WTR MAX |

## Using the panel

- GEM12 Pro Max and GEM12+ Pro have a USB panel page. On systems reporting only **GEM12** with a **PRO 8845HS**, the UI suggests GEM12+ Pro. A standard 8845HS does not trigger this rule. You can also select one of the two profiles manually if firmware identification is incomplete. Connection still requires a matching port and explicit confirmation.
- The [download center](https://aoostar.com/pages/drives-systems) excludes the original GEM12 Pro from its screen control utility. Its profile and both WTR Max profiles remain reserved in the controller.
- Close AOOSTAR-X and the probe. Open **Displays → USB panel** to list matching devices. A single panel is preselected. Choose by number if several are present. Select **Connect panel**. The status changes to **Panel connected** after the handshake and first frame submission. Only local diagnostics include the port name and timings.
- Choose a season or Gaming. Gaming follows the confirmed Quiet, Balanced, Performance or Custom power mode. The app remembers the theme. Reconnect manually after restarting. USB panels do not participate in Windows desktop layout or touch mapping.
- The display shows local time, CPU/GPU/RAM usage, CPU temperature, CPU power and fan speed. Missing or stale readings appear as dashes. A new sample is taken one second after each completed frame. Disconnect, exit and suspend request a stop. Rescan after errors. Verify orientation, colors and refresh on the physical panel.

## Custom GIFs and panel power

Choose **Displays → USB panel → Import GIF**. The file picker opens over the controller. Cancel to return without changing the active display. The animation loops in place of the dashboard while the panel is connected. Choose a built-in theme to switch back. Use **Play** to return to the saved GIF. One copy is saved locally for the current Windows user. A failed replacement keeps the previous copy. **Remove** leaves the original file intact.

- Fit preserves the full image with black margins. Fill and crop centers the image and trims the edges. Original size centers the source pixels at native resolution. For best results use 960 × 376 artwork with small moving regions.
- Pause holds the current frame. Turning off **Panel power** finishes the current transfer and blanks the panel while keeping the serial connection. Turning it back on sends a full frame. Disconnect to release the port for other software.
- The computer decodes and streams the animation. It sends only changed blocks after the first frame and does not install the animation in firmware. The minimum interval is 67 ms. Slow transfers stretch playback without queuing frames. The gif_frames and elapsed_ms log fields measure host submissions.
- The decoder accepts up to 16 MiB and 500 frames. Each canvas dimension must be at most 4096 pixels with a total area of at most 4,194,304 pixels. Frame rectangles are checked before decoding and may cover up to 33,554,432 pixels in total. Reduce the size, duration or frame rate if needed.

## Port and handshake

The legacy client selects the first COM port matching USB VID `0416` and PID `90A1`. It sets 1,500,000 baud, 8 data bits, no parity, 1 stop bit and 1 second each for read and write timeouts. The bundled serial library defaults to no flow control and asserts DTR and RTS. The actual device requirements remain unknown.

1. On opening, send the power command selected by the legacy `offDisplay` flag. True sends `0B`, false sends `0A`.
2. Wait one second and read all bytes currently available once. The client decodes strict UTF-8 and accepts a reply containing uppercase `A`. No separate hello or version request was found. The exact reply, length and device error codes are unknown.
3. After a successful handshake the client waits about one more second before starting its display loop. Otherwise it closes, waits about a second and searches again. Later power toggles on the same connection do not check for a reply.
4. Normal exit sends off, waits one second and closes the port. The suspend path also powers off the display and closes the port.

## Commands

The values are hexadecimal bytes in wire order.

| Command | Bytes | Contents |
| --- | ---: | --- |
| Display on | 8 | `AA 55 AA 55 0B 00 00 00` |
| Display off | 8 | `AA 55 AA 55 0A 00 00 00` |
| Start frame | 16 | `AA 55 AA 55 05 00 00 00 04 00 0F 2F 00 04 0B 00` |
| Pixel block | 59 | `AA 55 AA 55 08 00 00 00` + little-endian 32-bit byte offset + 47 bytes |
| End frame | 8 | `AA 55 AA 55 06 00 00 00` |

Byte 11 (zero-based) of the start command is `2F`, matching 47. The last four bytes `00 04 0B 00` decode to 721,920 in little-endian order. The field meanings are inferred. Bytes 8–10 (`04 00 0F`) are opaque. The adapter preserves the fixed header. No extra checksum, sequence number, per-block or per-frame acknowledgement was found in the client.

## Encoding and updates

- Read a 960 × 376 RGB image in top-down row order. Ignore alpha. Write each pixel as little-endian RGB565 using `((R >> 3) << 11) | ((G >> 2) << 5) | (B >> 3)`. Red, green and blue encode as `00 F8`, `E0 07` and `1F 00`.
- Split the 721,920 bytes into 15,360 consecutive blocks of 47 bytes each. Pixels can straddle block boundaries. There is no row padding. Absolute byte offsets are `i × 47`, starting at 0 and ending at 721,873.
- Send start, all changed blocks in ascending order, then end. Each full update is `16 + 15,360 × 59 + 8 = 906,264` bytes. Compare the converted RGB565 blocks against the last completed frame, keeping original offsets for sparse updates. Even an identical frame uses 24 bytes for start and end.
- If throughput is strictly bounded by 8N1 at the selected baud rate, a full update takes about 6.04 seconds. Measure actual USB throughput. A successful write alone cannot verify the image on the panel.

## Failure handling

The original writer checks the byte count and retries the entire packet after about 50 ms. The attempt limits are 2 for power, 5 for start and 3 for a block or end. The exhaustion path waits about 5 seconds, closes, then waits about 1 second.

The probe requires an explicit model and port, then rechecks the USB identity and unique port match. It rejects oversized or invalid replies and explicit negative words such as `NAK`. Only a definite zero-byte write is retried. Windows serial writes return no byte count. A timeout, short write or mid-frame cancellation closes the session. The first frame after reconnect or power cycling is always full. A failed handshake or interrupted transfer may leave the display in its previous state.

## Testing

Double-click `AOOSTAR.PanelProbe.exe` and press Enter for an offline test. Run one operation at a time. The CLI accepts the following commands. Replace the example port and model with your verified selection.

```text
AOOSTAR.PanelProbe.exe --self-test
AOOSTAR.PanelProbe.exe --trace NEW.bin
AOOSTAR.PanelProbe.exe --list
AOOSTAR.PanelProbe.exe --handshake gem12pro COM7
AOOSTAR.PanelProbe.exe --test gem12pro COM7
```

The first two modes are offline. The trace creates a new file with display on, full left, delta right, identical right, forced full right and display off. It excludes the simulated reply. The four block counts are 15,360, 474, 0 and 15,360. An independently constructed reference stream has 1,840,558 bytes and SHA-256 `4771ef3e81a545685223763b78e3639d59680e31f6e1eb0424d2027a6c7ee892`.

1. Close AOOSTAR-X and press 1 to list matching ports. Check the model, driver, USB ID and port. Stop if the port cannot be identified. The operator selects the model manually.
2. Press 2 for the power handshake. Record reply length, hex prefix and the actual on/off behavior. Investigate failed handshakes before testing images.
3. Press 3 for a full frame, a delta update and a forced refresh, with a three-second pause after each write. Check the four white edges, red, green, blue, cyan, magenta and yellow bars, and the white square moving from left to right. The final two images should match. Record timings, orientation and any ghosting.
4. Verify each SKU separately, including repeated opens, busy port, reconnect and resume. Redact usernames and serial numbers. Physical resolution, orientation, actual reply, throughput and firmware compatibility remain open.

## Implementation

The reference executable AOOSTAR-X.exe 1.3.6 has SHA-256 `c53981a158f214fd9b7ab7fd3c6ebadd32c911ca7fa4574a60cd63a079c55616`. Main module line metadata locates discovery and encoding at 102–149, writes at 152–172, packet constants at 3856–3858, setup and handshake at 4219–4275, power toggles at 4441–4457, frames at 5588–5641 and exit at 5729–5732.

The [catalog](../src/AOOSTAR.Domain/UsbPanelCatalog.cs) takes the complete product name and a separate CPU vendor for ambiguous WTR Max names. Conflicting variants do not match. The [endpoint](../src/AOOSTAR.Application/Display/UsbPanelEndpoint.cs) requires explicit registration and opening. Both the [probe](../tools/AOOSTAR.PanelProbe) and the [controller](../src/AOOSTAR.UI/Runtime/GemPanel.cs) can open the [adapter](../src/AOOSTAR.Adapters.UsbPanel) on request. [Protocol tests](../tests/AOOSTAR.UsbPanel.Tests) use a simulated device. Selecting a panel does not enable fan or power writes.
