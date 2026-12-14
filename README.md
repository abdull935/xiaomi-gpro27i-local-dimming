# Xiaomi G Pro 27i — Local Dimming Tray Controller

A tiny (~42 KB), 100% silent Windows system-tray & global-hotkey utility that toggles **Mini LED Local Dimming** (**Off · Low · Medium · High**) on the **Xiaomi Mini LED Gaming Monitor G Pro 27i** (`P27QBA-RGPGL` / EDID `XMI27B2`) directly from Windows over **DisplayPort (180Hz)** or **HDMI** — without ever reaching behind your monitor for the OSD joystick.

---

## Why This Exists

Standard Windows monitor utilities (`Monitorian`, `Twinkle Tray`, `ControlMyMonitor`, `ddcutil`) cannot control Local Dimming on the Xiaomi G Pro 27i because the monitor does not expose Local Dimming through any standard VESA DDC/CI VCP code (`0x00`–`0xFF`).

This tool uses the monitor's native MediaTek/MStar `CMD 0xCC` DDC/CI scaler register interface (`0xA8` read / `0xA7` write) to control the `SC2E` Mini LED Local Dimming hardware engine directly, with automatic readback verification on every register write.

---

## Features

- **100% Silent System Tray Utility** — Lives quietly in your system tray forever. Never pops up a window, never opens on boot, never steals focus from fullscreen games, and has toast notifications **off by default**.
- **Instant Global Hotkey** — Default `Ctrl + Alt + L` (customizable to `Ctrl+Shift+L`, `Ctrl+Alt+D`, `Alt+F12`, `Ctrl+Alt+F9`, `F9`, or `Disabled`).
- **Left-Click to Toggle** — Single left-click on the tray icon instantly flips **Off ↔ High** (or **Off ↔ Medium**).
- **All 4 Hardware Modes + Custom Toggle Target** — Right-click the tray icon to choose **High, Medium, Low, or Off**, and pick whether your hotkey / left-click toggles **Off ↔ High** or **Off ↔ Medium**.
- **Dark & Light Tray Theme** — 1-click **☀ Switch to Light Theme / ☾ Switch to Dark Theme** toggle right inside the tray menu.
- **AMD + NVIDIA GPU Auto-Detection** — Automatically detects your Xiaomi G Pro 27i via official **AMD ADL (`atiadlxx.dll`)** or **NVIDIA NVAPI (`nvapi64.dll`)** (including hybrid iGPU + dGPU systems).
- **Start with Windows** — Optional 1-click toggle in the tray menu (per-user `HKCU\...\Run` key, no admin privileges required).
- **Zero EEPROM Wear** — Talks directly to volatile hardware scaler registers (`SC2E`) without touching monitor flash/EEPROM, never locks the OSD, and never resets Brightness.
- **CLI Support** — Bind directly to Stream Deck, mouse buttons, or AutoHotkey:
  ```powershell
  XiaomiDimming.exe toggle   # Flips Off <-> High (or Medium, based on your Toggle Target)
  XiaomiDimming.exe high     # Switch to High
  XiaomiDimming.exe medium   # Switch to Medium
  XiaomiDimming.exe low      # Switch to Low
  XiaomiDimming.exe off      # Switch to Off
  XiaomiDimming.exe status   # Print current hardware state & SC2E register values
  ```

---

## Quick Start

1. Download **`XiaomiDimming.exe`** from the [Releases](../../releases) page (or build it yourself in 2 seconds with `.\build.ps1` — zero SDKs needed!).
2. Double-click **`XiaomiDimming.exe`**. No window will pop up — look for the small circular icon in your Windows system tray (click `^` next to the clock if hidden, and drag it onto the taskbar if you want it always visible):
   - **Amber sunburst** = Local Dimming **ON** (`High` / `Medium` / `Low`)
   - **Gray slashed circle** = Local Dimming **OFF**
3. Press **`Ctrl + Alt + L`** (or **left-click** the tray icon) to toggle **Off ↔ High**.
4. **Right-click** the tray icon to pick **High / Medium / Low / Off**, change your **Toggle Target**, change the **Global Hotkey**, switch **Dark / Light Theme**, or enable **Start with Windows**.

> **Note about OSD text:** Because this utility controls the Mini LED hardware registers directly (avoiding EEPROM wear), the monitor's on-screen menu text remains on whatever power-on default you saved in the OSD, while the Mini LED backlight switches cleanly in hardware. The tray icon always reflects the live hardware state.

---

## Compatibility

| Component | Status | Notes |
|---|---|---|
| **Monitor** | Xiaomi G Pro 27i (`XMI27B2`) | Strictly verified by EDID (`61 A9 B2 27`) so other monitors are never touched |
| **Firmware** | Verified on **`V1.0.07`** | Other firmware versions (`1.0.0.6`, `1.0.0.8`+): run `XiaomiDimming.exe status` (read-only) first to check |
| **AMD GPUs** | Hardware-verified | Tested on Radeon RX 9070 XT over **DisplayPort 180Hz** and **HDMI** (`atiadlxx.dll`) |
| **NVIDIA GPUs** | Implemented via NVAPI | Uses official `nvapi64.dll` `NvAPI_I2CWrite`/`Read` on DDC port `0x6E`/`0x6F` (community feedback welcome!) |
| **OS** | Windows 10 / 11 (64-bit) | Uses built-in .NET Framework 4.x — zero extra runtimes to install |

---

## Security & Anti-Cheat Safety

This utility was explicitly audited and hardened for everyday gaming PCs:

- **No kernel driver** — Pure user-mode executable. Does **not** install or load `WinRing0.sys`, custom `.sys` drivers, or any vulnerable kernel helper (the #1 cause of Riot Vanguard / FACEIT / EAC blocks in hardware tools).
- **No process access or memory injection** — Never calls `OpenProcess`, `ReadProcessMemory`, `WriteProcessMemory`, or injects DLLs into any process.
- **No keyboard/mouse hooks or overlays** — Uses Windows' standard OS-managed `RegisterHotKey` API (`user32.dll`), not `SetWindowsHookEx` or `SendInput`, and draws zero screen overlays.
- **No network access** — Completely offline; makes zero HTTP/socket calls and collects zero telemetry.
- **Hardened against DLL hijacking** — Uses `LoadLibraryEx(..., LOAD_LIBRARY_SEARCH_SYSTEM32)` so `atiadlxx.dll` / `nvapi64.dll` are loaded **strictly** from `C:\Windows\System32`.
- **Double hardware safety guardrails:**
  1. **Strict EDID verification (`XMI27B2`)** — Refuses to send commands to any monitor whose EDID does not match the Xiaomi G Pro 27i.
  2. **Pre-write register signature check** — Before writing any byte, performs a read-only check verifying the `MT9800` `SC2E` constant signature (`SC2E_48 == 0xFF` & `SC2E_B0 == 0xFF`). If a different firmware ever changes register layout, it safely aborts without writing.
- **Fully transparent & auditable** — Under ~750 lines of clean, dependency-free C# source code in [`src/`](src/). Anyone can read every line and compile it themselves locally with Windows' built-in compiler.

> **Windows SmartScreen note:** Because this is a free, open-source, unsigned hobbyist binary (no paid EV code-signing certificate), Windows Defender SmartScreen may show a warning on first download. If you prefer not to run a prebuilt binary, you can inspect the source in `src/` and compile your own executable in 2 seconds using `.\build.ps1`.
>
> **Anti-cheat disclaimer:** While this tool only uses standard user-mode Windows APIs and signed GPU DDC/CI driver interfaces (just like `Twinkle Tray` and `Monitorian`), anti-cheat vendors control their own detection policies. Use at your own discretion.

---

## Building from Source

No Visual Studio, .NET SDK, or NuGet packages required — Windows 10/11 includes the 64-bit C# compiler out of the box:

```powershell
git clone https://github.com/abdull935/xiaomi-gpro27i-local-dimming.git
cd xiaomi-gpro27i-local-dimming
.\build.ps1
```

This compiles `dist\XiaomiDimming.exe` with `/warn:4 /warnaserror` and prints its SHA-256 checksum.

---

## Technical Reference (`SC2E` Registers)

Communication uses DDC/CI `CMD 0xCC` Table #1 (`0xA8` Read / `0xA7` Write) with window-relative `SC2E` addresses (`0x2E8000xx`, to which the monitor firmware atomically adds `0x00102F00` -> `0x2E902Fxx`):

| Register | Field | Mask | Off | Low | Medium | High |
|---|---|---|---|---|---|---|
| `0x2E80004A` | LD Strength | `0xFF` | `0x00` | `0xFF` | `0xFF` | `0xFF` |
| `0x2E80008C` | LD Enable | `0x40` (bit 6) | `0` | `1` | `1` | `1` |
| `0x2E800078` | LD Gain (lo) | `0xF0` (bits 7:4) | `0x00` | `0x80` (8) | `0xB0` (11) | `0xF0` (15) |
| `0x2E800079` | LD Gain (hi) | `0x01` (bit 0) | `0` | `0` | `0` | `0` |
| `0x2E80003E` | LD Param2 | `0x0F` (bits 3:0) | `0x00` | `0x01` | `0x06` | `0x08` |
| `0x2E800087` | LD Floor 1 | `0xFF` | `0xF5` | `0xF5` | `0x00` | `0x00` |
| `0x2E800049` | LD Floor 2 | `0xFF` | `0xF5` | `0xF5` | `0x00` | `0x00` |

---

## License

MIT License — see [LICENSE](LICENSE). Not affiliated with Xiaomi or MediaTek; provided as-is with no warranty.
