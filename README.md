# Xiaomi G Pro 27i — Local Dimming Tray Controller

A silent **Windows & Linux** system-tray, global-hotkey, and CLI utility that toggles **Mini LED Local Dimming** (**Off · Low · Medium · High**) on the **Xiaomi Mini LED Gaming Monitor G Pro 27i** (`P27QBA-RGPGL` / EDID `XMI27B2`) and **Redmi G Pro 27 CN** (EDID `XMIB015`) over **DisplayPort (180Hz)** or **HDMI** — across **AMD, NVIDIA, and Intel GPUs**, without reaching behind your monitor for the OSD joystick.

---

## Why This Exists

Standard monitor utilities (`Monitorian`, `Twinkle Tray`, `ControlMyMonitor`, `ddcutil`) cannot control Local Dimming on the Xiaomi G Pro 27i because the monitor does not expose Local Dimming through any standard VESA DDC/CI VCP code (`0x00`–`0xFF`).

This tool uses the monitor's MediaTek/MStar `CMD 0xCC` Table #1 DDC/CI scaler register interface (`0xA8` read / `0xA7` write) to control the `SC2E` Mini LED Local Dimming hardware engine directly with request-bound reads, a multi-factor firmware gate, masked read-modify-write preservation, and transactional rollback. See [docs/PROTOCOL.md](docs/PROTOCOL.md) for the complete protocol breakdown.

---

## Features

- **Lightweight, Silent System-Tray Utility (Windows & Linux)** — Lives quietly in your system tray (~1–2 MB idle RAM on Windows, 0% idle CPU) with crisp 64×64 icons, Dark/Light themes, 4K & multi-monitor DPI scaling, and settings tucked cleanly under **Preferences & Hotkey** on Windows (**Settings ▸** on Linux). Never opens a window on boot, never steals focus from fullscreen games, and keeps routine notifications off by default.
- **All Major GPUs on Windows & Linux** — Hardware-verified on **AMD**, **NVIDIA**, and **Intel** (Windows `atiadlxx.dll` / `nvapi64.dll` / `ControlLib.dll` and Linux `/dev/i2c-*` `I2C_RDWR`).
- **Fast, Glitch-Free Switching** — Pre-warms the read-only firmware gate silently on launch/wake and uses staged, verified register ordering so switching works smoothly whether monitor OSD Local Dimming is **On or Off** (no blinding brightness bug and no dark-flash glitches).
- **Separate SDR & HDR Memory for Enforce Mode (Windows & Linux)** — Enable **Enforce Mode** on the tray sheet (**Settings ▸ Enforce Chosen Mode** on Linux) and the app remembers your preferred mode **independently for SDR and HDR**. Switching between SDR and HDR automatically applies your saved mode for each range, and leaving Enforce Mode **off** sends **zero background DDC/CI traffic** on fullscreen game launches.
- **Custom Global Hotkey Recorder (Windows)** — Default `Ctrl + Alt + F11`, plus presets and a live **Preferences & Hotkey ▸ Global Hotkey ▸ Custom** recorder supporting any `Ctrl/Alt/Shift + key` or `F1–F24` combo with real-time Windows conflict detection.
- **Zero-`pip` Linux CLI & Native Tray GUI** — Ships two standalone executable bundles: **`xiaomi-dimming-linux`** (~28 KB pure Python 3 stdlib CLI) and **`xiaomi-dimming-linux-gui`** (~63 KB native D-Bus `StatusNotifierItem` tray GUI at ~20 MB RAM / 0% idle CPU, with automatic fallback for GNOME, KDE, XFCE, Waybar, Hyprland, and X11). See [linux/README.md](linux/README.md) for Linux setup details.
- **Zero EEPROM Wear** — Talks exclusively to volatile hardware registers (`SC2E` + `RIU 0x042C` bit 2), never touches flash/EEPROM, never locks the OSD, and preserves your Brightness setting.

---

## Quick Start

### Windows (`XiaomiDimming.exe`)
1. Download **`XiaomiDimming.exe`** from the [Releases](../../releases) page.
2. Double-click **`XiaomiDimming.exe`**. Look for the circular icon in your system tray (click `^` next to the clock if hidden):
   - **Amber sunburst** = Local Dimming **ON** (`High` / `Medium` / `Low`)
   - **Gray slashed circle** = Local Dimming **OFF**
   - **Blue sunburst** = Communicating with monitor
   - **Red `!` badge** = Error (hover or right-click to see the exact reason, or click **Copy Diag**)
3. Press **`Ctrl + Alt + F11`** (or **left-click** the tray icon) to toggle **Off ↔ High**.
4. Right-click the tray icon to open the popover sheet: pick **Off / Low / Med / High**, toggle **Enforce Mode** (with direct **SDR** / **HDR** targets), click **Copy Diag**, or open **Preferences & Hotkey** to configure **Toggle Target** (`Low` / `Med` / `High`), **Left-Click** (`Toggle` / `Sheet`), **Global Hotkey**, **Light Appearance**, **Show Notifications**, **Start with Windows**, and **Check for Updates**.

> [!TIP]
> **Recommended setup:** Due to a limitation in the monitor's firmware (brightness controls don't update live while Local Dimming is forced on from OSD-Off), leave **Local Dimming = High** in your monitor's OSD, control it from this app, and turn **Enforce Mode** on (**Settings ▸ Enforce Chosen Mode** on Linux). That way SDR and HDR switch automatically and monitor brightness works live at all times.

> **Intel GPU users on Windows (short note):**
> Intel's Windows graphics driver requires Administrator privileges for DDC/CI writes. Just double-click `XiaomiDimming.exe`, right-click the tray icon and click **Restart as Administrator** once, then enable **Preferences & Hotkey ▸ Start with Windows** — the app copies itself to a protected `C:\Program Files\XiaomiDimming\XiaomiDimming.exe` location and registers an elevated logon task so it launches automatically on every reboot with **no UAC popups**. *(AMD, NVIDIA, and Linux users do not need Admin.)*

### Linux (`xiaomi-dimming-linux-gui` & `xiaomi-dimming-linux`)
Download either single-file bundle from [Releases](../../releases) (zero `pip` packages required):

```bash
# Silent system-tray GUI (KDE, GNOME, Ubuntu, Mint, Arch, XFCE, Waybar)
chmod +x xiaomi-dimming-linux-gui
./xiaomi-dimming-linux-gui &

# Or pure CLI for scripts / desktop hotkeys / SteamOS
chmod +x xiaomi-dimming-linux
./xiaomi-dimming-linux probe
./xiaomi-dimming-linux toggle
```

See **[linux/README.md](linux/README.md)** for `/dev/i2c-*` udev permissions and Wayland/X11 global hotkey setup.

---

> **Known firmware limitations:**
> - **OSD menu text:** Because this utility writes volatile hardware registers directly (avoiding EEPROM wear), the monitor's on-screen menu text continues to show whatever power-on default was saved in the OSD while the Mini LED backlight switches in hardware.
> - **OSD-Off brightness slider:** If monitor OSD Local Dimming is **Off** and you turn Local Dimming **On** via the app, adjusting the monitor's OSD brightness slider won't visibly take effect until you toggle Local Dimming **Off** and back **On**.
> - **Firmware resets:** Restarting your PC, waking the monitor from idle standby, switching video inputs, or toggling Windows HDR (`Win + Alt + B`) may cause the monitor firmware to revert Local Dimming back to its saved OSD default. Enable **Enforce Mode** (**Settings ▸ Enforce Chosen Mode** on Linux) alongside **Start with Windows** so the app automatically re-applies your saved SDR or HDR mode once after boot, wake, unlock, or HDR transitions.

---

## Optional Command-Line Usage (PowerShell / Stream Deck / AutoHotkey)

You can also pass commands to `XiaomiDimming.exe` directly from PowerShell (append `| Out-Host` so PowerShell waits to print console output):

```powershell
.\XiaomiDimming.exe probe  | Out-Host        # Full read-only EDID, VCP, panel ID & firmware gate diagnostics
.\XiaomiDimming.exe probe --json | Out-Host  # Machine-readable JSON output
.\XiaomiDimming.exe status | Out-Host        # Read current hardware state & SC2E registers (read-only)
.\XiaomiDimming.exe toggle | Out-Host        # Flip Off <-> High (or Medium/Low, based on Toggle Target)
.\XiaomiDimming.exe high   | Out-Host        # Switch to High
.\XiaomiDimming.exe medium | Out-Host        # Switch to Medium
.\XiaomiDimming.exe low    | Out-Host        # Switch to Low
.\XiaomiDimming.exe off    | Out-Host        # Switch to Off
```

### Exit Codes
| Code | Meaning |
|---|---|
| `0` | Success |
| `1` | Unexpected error |
| `2` | Invalid command or usage |
| `3` | Monitor not found (`XMI27B2` / `XMIB015` not detected on AMD/NVIDIA/Intel outputs) |
| `4` | Firmware not verified (read-only mode) or blocked by `DdcCommandPolicy` |
| `5` | DDC/CI timeout or protocol error |
| `6` | Partial state (write failed and rollback could not confirm clean restoration) |

---

## Compatibility

| Component | Status | Notes |
|---|---|---|
| **Monitor** | **Xiaomi G Pro 27i (`XMI27B2`) & Redmi G Pro 27 CN (`XMIB015`)** | Strictly verified by 12-byte EDID header (`00 FF FF FF FF FF FF 00 61 A9 B2 27` or `15 B0`) |
| **Firmware** | **Verified on `1.0.0.7` (`XMI27B2`) & `1.0.12` / `1.0.19` (`XMIB015`)** | Only EDID + firmware fingerprints listed in `KnownFirmware.VerifiedProfiles` allow writes. All other firmware runs in **read-only mode** (`probe` / `status` only). Escape hatch: `allow_unknown_firmware=true` in config (skips VCP/EDID fingerprint only — never skips panel string or `SC2E` sanity checks). |
| **AMD GPUs** | **Hardware-verified** | Windows (`atiadlxx.dll`, RX 9070 XT DP 180Hz & HDMI) & Linux (`amdgpu` `/dev/i2c-*`) |
| **NVIDIA GPUs** | **Hardware-verified** | Windows (`nvapi64.dll`, RTX 3070 DP) & Linux (`nvidia`/`nouveau` `/dev/i2c-*`) |
| **Intel GPUs** | **Hardware-verified** | Windows (`ControlLib.dll` IGCL, 11th-gen+ Core iGPU & Arc — click **Restart as Administrator** once + tick **Start with Windows**) & Linux (`i915`/`xe` `/dev/i2c-*`, no root needed) |
| **OS** | **Windows 10 / 11 (64-bit) & Linux** | Windows uses built-in .NET Framework 4.8; Linux uses Python 3 standard library (zero `pip` packages) |

> **On another firmware (`1.0.0.6`, `1.0.0.8`+) or model?**
> Run the 100% read-only `probe` command and paste the output into a [Firmware Probe Issue](../../issues/new?template=firmware-or-nvidia-probe.yml) to verify compatibility and add the firmware fingerprint:
> ```powershell
> .\XiaomiDimming.exe probe | Out-Host
> ```

---

## Security & Anti-Cheat Safety

This utility was **self-reviewed** (not externally audited); see **[SECURITY.md](SECURITY.md)** for the full threat model, non-bypassable command allowlist (`DdcCommandPolicy`), and what is never sent. Key points:

- **Pure user-mode .NET 4.8 x64 binary (`asInvoker`) & stdlib Python 3 Linux bundles** — zero kernel drivers (no `WinRing0.sys`), zero process memory access/injection, zero `SetWindowsHookEx` hooks, zero screen overlays, zero background or automatic network traffic (only an optional manual **Preferences & Hotkey ▸ Check for Updates** button on Windows that queries GitHub's latest release tag and opens the official Releases page if you choose).
- **Anti-DLL Hijacking** — loads `atiadlxx.dll`, `nvapi64.dll`, and `ControlLib.dll` strictly from `C:\Windows\System32` via `LoadLibraryEx(..., LOAD_LIBRARY_SEARCH_SYSTEM32)`.
- **Transparent source & 63 automated safety tests** — dependency-free C# source in [`src/`](src/) (**30 Windows self-tests** in [`tests/`](tests/)) and Python source in [`linux/`](linux/) (**33 Linux unit tests** in [`linux/tests/`](linux/tests/)).

> **Windows SmartScreen note:** Because this is a free, open-source, unsigned binary (no EV code-signing certificate), Windows Defender SmartScreen may warn on first download. You can inspect [`src/`](src/) and build locally.
>
> **Anti-cheat disclaimer:** Anti-cheat vendors control their own detection policies. Use at your own discretion.

---

## Building from Source

### Windows — Deterministic Release Build (Matches CI SHA-256)
Requires the [.NET SDK](https://dotnet.microsoft.com/) (build-time `Microsoft.NETFramework.ReferenceAssemblies.net48` only; zero runtime dependencies):

```powershell
git clone https://github.com/abdull935/xiaomi-gpro27i-local-dimming.git
cd xiaomi-gpro27i-local-dimming
dotnet build XiaomiDimming.csproj -c Release -o dist
dotnet build SelfTests.csproj -c Release -o dist
.\dist\SelfTests.exe
```

Or use Windows' built-in compiler with zero SDK required: `.\build.ps1` *(functionally identical, non-deterministic timestamp)*.

### Linux — Deterministic Single-File Bundles
```bash
python3 -m unittest discover -s linux/tests -v
python3 linux/build_linux.py --check-reproducible
```

---

## License

MIT License — see [LICENSE](LICENSE). Not affiliated with Xiaomi or MediaTek; provided as-is with no warranty.
