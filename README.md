# Xiaomi G Pro 27i — Local Dimming Tray & CLI Controller

A silent Windows system-tray, global-hotkey, and console CLI utility that toggles **Mini LED Local Dimming** (**Off · Low · Medium · High**) on the **Xiaomi Mini LED Gaming Monitor G Pro 27i** (`P27QBA-RGPGL` / EDID `XMI27B2`) directly from Windows over **DisplayPort (180Hz)** or **HDMI** — without reaching behind your monitor for the OSD joystick.

---

## Why This Exists

Standard Windows monitor utilities (`Monitorian`, `Twinkle Tray`, `ControlMyMonitor`, `ddcutil`) cannot control Local Dimming on the Xiaomi G Pro 27i because the monitor does not expose Local Dimming through any standard VESA DDC/CI VCP code (`0x00`–`0xFF`).

This tool uses the monitor's MediaTek/MStar `CMD 0xCC` Table #1 DDC/CI scaler register interface (`0xA8` read / `0xA7` write) to control the `SC2E` Mini LED Local Dimming hardware engine directly with request-bound reads, a multi-factor firmware gate, masked read-modify-write preservation, and transactional rollback. See [docs/PROTOCOL.md](docs/PROTOCOL.md) for the complete protocol breakdown.

---

## Features

- **100% Silent System Tray Utility (`XiaomiDimming.exe`)** — Lives quietly in your system tray. Never opens a window on boot, never steals focus from fullscreen games, and keeps routine toast notifications **off by default** (only safety aborts surface a one-time warning balloon).
- **AltGr-Safe Global Hotkey** — Default `Ctrl + Alt + F11` (customizable to `Ctrl+Alt+F9`, `Alt+F12`, `Ctrl+Shift+L`, `Ctrl+Alt+L`, `Ctrl+Alt+D`, or `Disabled`).
- **Configurable Left-Click + Debounce** — Single left-click toggles **Off ↔ High** (or **Off ↔ Medium**), or can be switched to **Open Menu**; includes a 400 ms double-click debounce.
- **All 4 Hardware Modes + Opt-In Enforce Mode** — Right-click to select **High, Medium, Low, or Off**, change your **Toggle Target**, switch **Dark / Light Theme**, or enable **Enforce Chosen Mode (after wake/HDR)** to re-apply your chosen mode once after wake, display change, or monitor reconnect.
- **Dedicated Console CLI (`XiaomiDimmingCli.exe`)** — True synchronous console executable with machine-readable `--json`, read-only `probe`, and structured exit codes for scripts, Stream Deck, and AutoHotkey.
- **Diagnostics & Rolling Log** — Logs every operation, retry metric, and error to `%AppData%\XiaomiDimming\log.txt` (256 KB rolling + `.old`), with a 1-click **Copy Diagnostics** button in the tray menu.
- **Zero EEPROM Wear** — Talks exclusively to volatile hardware scaler registers (`SC2E`), never touches flash/EEPROM, never locks the OSD, and never resets Brightness.

---

## Quick Start

1. Download **`XiaomiDimming.exe`** (tray app) and optionally **`XiaomiDimmingCli.exe`** (console CLI) from the [Releases](../../releases) page — or build locally from source.
2. Double-click **`XiaomiDimming.exe`**. Look for the circular icon in your Windows system tray (click `^` next to the clock if hidden):
   - **Amber sunburst** = Local Dimming **ON** (`High` / `Medium` / `Low`)
   - **Gray slashed circle** = Local Dimming **OFF**
   - **Blue sunburst** = Communicating with monitor
   - **Red icon** = Error (hover or right-click to see the exact reason, or click **Copy Diagnostics**)
3. Press **`Ctrl + Alt + F11`** (or **left-click** the tray icon) to toggle **Off ↔ High**.
4. Right-click the tray icon to choose **High / Medium / Low / Off**, configure **Toggle Target**, **Global Hotkey**, **Left-Click Action**, **Enforce Chosen Mode**, **Dark / Light Theme**, **Start with Windows**, or **Copy Diagnostics**.

> **Known firmware limitations:**
> - **OSD menu text:** Because this utility writes volatile hardware registers directly (avoiding EEPROM wear), the monitor's on-screen menu text continues to show whatever power-on default was saved in the OSD while the Mini LED backlight switches in hardware. The tray icon refreshes automatically when opened (>5 s stale) and reflects the live hardware state.
> - **Firmware resets:** Power cycling the monitor, switching video inputs, or toggling Windows HDR (`Win + Alt + B`) may cause the monitor firmware to revert Local Dimming back to its saved OSD/HDR default. Enable **Enforce Chosen Mode** in the tray menu if you want the app to re-apply your chosen mode once after wake or display-change events.

---

## Console CLI (`XiaomiDimmingCli.exe`)

Use **`XiaomiDimmingCli.exe`** (recommended over `XiaomiDimming.exe` for batch files, PowerShell scripts, and Stream Deck because it blocks synchronously and returns reliable exit codes):

```powershell
XiaomiDimmingCli.exe probe           # Full read-only EDID, VCP, panel ID & firmware gate diagnostics
XiaomiDimmingCli.exe probe --json    # Machine-readable JSON output
XiaomiDimmingCli.exe status          # Read current hardware state & SC2E registers (read-only)
XiaomiDimmingCli.exe toggle          # Flip Off <-> High (or Medium, based on Toggle Target)
XiaomiDimmingCli.exe high            # Switch to High
XiaomiDimmingCli.exe medium          # Switch to Medium
XiaomiDimmingCli.exe low             # Switch to Low
XiaomiDimmingCli.exe off             # Switch to Off
```

### CLI Exit Codes
| Code | Meaning |
|---|---|
| `0` | Success |
| `1` | Unexpected error |
| `2` | Invalid command or usage |
| `3` | Monitor not found (`XMI27B2` not detected on AMD/NVIDIA outputs) |
| `4` | Firmware not verified (read-only mode) or blocked by `DdcCommandPolicy` |
| `5` | DDC/CI timeout or protocol error |
| `6` | Partial state (write failed and rollback could not confirm clean restoration) |

---

## Compatibility

| Component | Status | Notes |
|---|---|---|
| **Monitor** | **Xiaomi G Pro 27i (`XMI27B2`)** | Strictly verified by 12-byte EDID header (`00 FF FF FF FF FF FF 00 61 A9 B2 27`) |
| **Firmware** | **Verified on `V1.0.07`** | Only firmware fingerprints listed in `KnownFirmware.VerifiedProfiles` allow writes. All other firmware runs in **read-only mode** (`probe` / `status` only). Advanced escape hatch: `allow_unknown_firmware=true` in `%AppData%\XiaomiDimming\config.txt` (skips VCP fingerprint only — never skips panel string or `SC2E` sanity checks). |
| **AMD GPUs** | **Hardware-verified** | Tested on Radeon RX 9070 XT over **DisplayPort 180Hz** and **HDMI** (`atiadlxx.dll`) |
| **NVIDIA GPUs** | **Experimental — not hardware-verified** | Implemented via `nvapi64.dll` (`NvAPI_I2CWrite`/`Read`), gated behind checksum-validated address probing + bound VCP round-trip + firmware gate before any write. Community testing welcome via `XiaomiDimmingCli.exe probe`! |
| **Intel GPUs** | **Not supported** | Monitors connected directly to Intel integrated or discrete graphics outputs are **not supported**. |
| **OS** | **Windows 10 / 11 (64-bit)** | Uses built-in .NET Framework 4.8 — zero extra runtimes required |

> **On another firmware (`1.0.0.6`, `1.0.0.8`+) or an NVIDIA GPU?**
> Run the 100% read-only probe command and paste the output into a [Firmware / NVIDIA Probe Issue](../../issues/new?template=firmware-or-nvidia-probe.yml) so we can verify compatibility and add your firmware fingerprint:
> ```powershell
> .\XiaomiDimmingCli.exe probe
> ```

---

## Security & Anti-Cheat Safety

This utility was **self-reviewed** (not externally audited); see **[SECURITY.md](SECURITY.md)** for the full threat model, non-bypassable command allowlist (`DdcCommandPolicy`), and what is never sent. Key points:

- **Pure user-mode .NET 4.8 x64 binaries** — zero kernel drivers (no `WinRing0.sys`), zero process memory access/injection, zero `SetWindowsHookEx` hooks, zero screen overlays, zero network traffic.
- **Anti-DLL Hijacking** — loads `atiadlxx.dll` and `nvapi64.dll` strictly from `C:\Windows\System32` via `LoadLibraryEx(..., LOAD_LIBRARY_SEARCH_SYSTEM32)`.
- **Transparent source** — dependency-free C# source in [`src/`](src/) with 18 automated simulated-monitor safety tests in [`tests/`](tests/).

> **Windows SmartScreen note:** Because this is a free, open-source, unsigned binary (no EV code-signing certificate), Windows Defender SmartScreen may warn on first download. You can inspect [`src/`](src/) and build locally.
>
> **Anti-cheat disclaimer:** Anti-cheat vendors control their own detection policies. Use at your own discretion.

---

## Building from Source

### 1. Deterministic Release Build (Recommended — Matches CI SHA-256)
Requires the [.NET SDK](https://dotnet.microsoft.com/) (build-time `Microsoft.NETFramework.ReferenceAssemblies.net48` only; zero runtime dependencies):

```powershell
git clone https://github.com/abdull935/xiaomi-gpro27i-local-dimming.git
cd xiaomi-gpro27i-local-dimming
dotnet build XiaomiDimming.csproj -c Release -o dist
dotnet build XiaomiDimmingCli.csproj -c Release -o dist
dotnet build SelfTests.csproj -c Release -o dist
.\dist\SelfTests.exe
```

### 2. Zero-SDK Convenience Build (Built-In Windows Compiler)
Windows 10/11 includes legacy 64-bit `csc.exe` out of the box (no SDK required):

```powershell
.\build.ps1
```

This compiles `dist\XiaomiDimming.exe`, `dist\XiaomiDimmingCli.exe`, and `dist\SelfTests.exe` with `/warn:4 /warnaserror` and runs all automated tests. *(Note: legacy `csc.exe` embeds random MVIDs/timestamps, so `build.ps1` binaries are functionally equivalent but **not** byte-identical to the deterministic `dotnet` CI release SHA-256.)*

---

## License

MIT License — see [LICENSE](LICENSE). Not affiliated with Xiaomi or MediaTek; provided as-is with no warranty.
