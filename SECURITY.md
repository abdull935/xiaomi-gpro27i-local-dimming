# Security & Hardware Safety Model

> **Honest disclosure:** This project was **self-reviewed** (not audited by an independent third-party security firm). All source code is plain C# in [`src/`](src/) (Windows) and plain Python 3 in [`linux/`](linux/) (Linux) so you can inspect every line and build it yourself.

---

## 1. Threat Model & Scope

`XiaomiDimming` is a local, offline user-mode utility (Windows & Linux) that controls Mini LED Local Dimming on verified **Xiaomi G Pro 27i** (`XMI27B2`) and **Redmi G Pro 27 CN** (`XMIB015`) monitors over DDC/CI.

Because it writes undocumented MediaTek/MStar scaler registers over DDC/CI, the primary safety risks are:
1. Sending vendor commands to the **wrong monitor** or an **incompatible firmware revision**.
2. Sending an unsafe DDC/CI command or pre-shifted register address that **stalls the monitor MCU** or **corrupts EEPROM/OSD state**.
3. Corrupting unrelated hardware bits due to **stale DDC/CI replies** over lossy DisplayPort AUX links.
4. Standard Windows host risks: **DLL search-order hijacking**, **anti-cheat conflicts**, or **supply-chain tampering**.

---

## 2. Non-Bypassable Command Allowlist (`DdcCommandPolicy`)

Every outgoing I2C address and DDC/CI payload passes through `DdcCommandPolicy` in [`src/Protocol.cs`](src/Protocol.cs), which throws `PolicyViolationException` on any violation. Automated tests in [`tests/SelfTests.cs`](tests/SelfTests.cs) assert every allow and deny rule.

### Permitted Commands ONLY
| I2C / Command | Direction | Purpose |
|---|---|---|
| I2C `0x6E` / `0x6F` (7-bit `0x37`) | Read / Write | Standard VESA DDC/CI channel only |
| VCP Get (`0x01`) for `0x10`, `0xC6`, `0xC8`, `0xC9`, `0xDF`, `0xFD` | Read-only | Buffer priming & hardware/firmware identity |
| `CMD 0xCC 0x36` | Read-only | Scaler/panel ID string (`MST9U5_PanelCMIM236HGJ_L21`) |
| `CMD 0xCC 0xA8 <addr>` | Read-only | Allowlisted volatile register reads (`SC2E`: `4A, 4B, 8C, 78, 79, 3E, 87, 49, 48, B0` + `RIU 0x042C`) |
| `CMD 0xCC 0xA7 <addr> <val>` | Volatile write | Only the allowlisted Local Dimming registers below, with masked RMW verification |

### Strictly Permitted Write Masks (`CC A7`)
- `0x2E80004A`: only `0x00` or `0xFF`
- `0x2E80004B`: LD Global Strength brightness (`0x10..0xFF` only — `0x00..0x0F` forbidden so black screen is impossible)
- `0x2E80008C`: only bit 6 (`0x40`) may differ from pre-read value
- `0x2E800078`: low nibble must match pre-read value; high nibble must be in `{0x00, 0x80, 0xB0, 0xF0}`
- `0x2E800079`: upper 7 bits must match pre-read value; bit 0 must be `0`
- `0x2E80003E`: high nibble must match pre-read value; low nibble must be in `{0x00, 0x01, 0x06, 0x08}`
- `0x2E800087`, `0x2E800049`: only `0xF5` or `0x00`
- `0x0000042C`: only bit 2 (`0x04`, Global PWM vs LD-SPI backlight mode GPIO) may differ from pre-read value; all other 7 GPIO bits must match pre-read value

### Explicitly Forbidden (Never Emitted)
- **Any VCP Set (`0x03 ...`)**, especially VCP `0xDC` and `0xD6` (known on Xiaomi firmware to corrupt EEPROM and lock the OSD joystick).
- **`CMD 0xCC 0x30`** (factory solid-black test pattern that locks the OSD joystick).
- **`CMD 0xCC 0x54`** and all AlignControl Table #2/#3 commands (overwrite `UserPref` / force Brightness=100).
- **Opcode `0xFB`** and any non-DDC I2C address, especially **`0x92` (MStar ISP flash bridge)** and **`0xB2` (MStar SERDB)**.
- **Pre-shifted `0x2E902Fxx` addresses** (firmware adds `sc_base 0x00102F00` internally; passing `0x2E902Fxx` stalls the MCU until a 5-second power unplug).
- **Zero EEPROM / SPI Flash writes:** Every permitted `CC A7` write targets volatile scaler RAM registers only. A 5-second power unplug always restores the monitor cleanly.

---

## 3. Multi-Layer Hardware Guardrails

1. **Strict 12-byte EDID Verification:** Windows AMD (ADL), NVIDIA (NVAPI), Intel (IGCL), and Linux (`/dev/i2c-*`) backends match `00 FF FF FF FF FF FF 00 61 A9 B2 27` (`XMI27B2`) or `00 FF FF FF FF FF FF 00 61 A9 15 B0` (`XMIB015`) via read-only EDID reads before opening a session.
2. **Request-Bound Register Reads:** Every register read runs through `TryReadRegBound` with `IBufferPrimer` (`AdaptiveProbeOrPrimeBufferPrimer` / `VcpBufferPrimer`), eliminating silent stale-reply aliasing (`0` wrong reads across `200,000` simulated reads under 30% packet drops and worst-case `ReplayLastReply`).
3. **Multi-Factor Firmware Gate:** Before any write in a session, `EvaluateFirmwareGate` verifies:
   - Panel string via chunked 16+16 `CMD 0xCC 0x36` (`MST9U5_PanelCMIM236HGJ_L21`, XOR checksum verified) — **never skippable**.
   - Bound `SC2E_48 == 0xFF`, `SC2E_B0 == 0xFF`, and `(SC2E_79 & 0x01) == 0` — **never skippable**.
   - Multi-factor EDID model (`XMI27B2` / `XMIB015`) + VCP fingerprint (`0xC9`, `0xC8`, `0xC6`, `0xFD`) against `KnownFirmware.VerifiedProfiles`. Unmatched models/firmware run in **read-only mode** unless the user explicitly sets `allow_unknown_firmware=true` in `%AppData%\XiaomiDimming\config.txt` (Windows) or `~/.config/xiaomi-dimming/config.txt` (Linux).
4. **VSync ISR Bank-Race Consensus Guard:** Because MT9800 firmware `ReadRegByte (0x0542B0)` does not disable interrupts around its bank-select write (~1-in-1,400 wrong-bank read at 180Hz), `SetMode` requires **2 consecutive agreeing bound reads** (`TryReadRegConsensus`, cached per session once confirmed) on every masked RMW register (`8C`, `78`, `79`, `3E`, and `0x042C`) before computing the write byte, and `ReadSnapshot` / `EvaluateFirmwareGate` automatically retry once on transient inconsistency.
5. **Transactional Rollback & Deadlines:** All operations share strict `Stopwatch` deadlines. Partial failures roll back already-written registers and report the **measured** hardware state (`PartialState`, CLI exit code `6`) rather than guessing.

---

## 4. Windows Host & Anti-Cheat Safety

- **No kernel drivers:** Pure user-mode .NET Framework 4.8 x64 binary (`XiaomiDimming.exe`, `asInvoker` / `uiAccess="false"`) and pure Python 3 Linux bundles. Zero `.sys` drivers (no `WinRing0.sys`).
- **No process injection or input hooks:** Zero `OpenProcess`, `ReadProcessMemory`, `WriteProcessMemory`, `SetWindowsHookEx`, or screen overlays. Uses standard OS-managed `RegisterHotKey` and read-only `user32.dll` DisplayConfig HDR queries.
- **Zero automatic or background network traffic:** The app never contacts the internet on startup, never runs background update timers, never sends telemetry, and never auto-downloads or executes binaries. The Windows popover sheet provides a strictly manual **Preferences & Hotkey ▸ Check for Updates** button that performs a single on-demand HTTPS GET to `https://api.github.com/repos/abdull935/xiaomi-gpro27i-local-dimming/releases/latest` (TLS 1.2, 8 s timeout) and only opens the hardcoded official GitHub Releases page in your browser if you click **Yes**.
- **Anti-DLL Hijacking:** `atiadlxx.dll`, `nvapi64.dll`, and `ControlLib.dll` are loaded exclusively via `LoadLibraryEx(..., LOAD_LIBRARY_SEARCH_SYSTEM32)` (`0x800`), so a malicious DLL placed next to the `.exe` in `Downloads` is ignored.
- **Intel IGCL Elevation Scope:** Intel's Windows driver (`ControlLib.dll`) enforces Administrator privileges for raw I2C writes; `app.manifest` stays `asInvoker` so AMD and NVIDIA users never run elevated. When an elevated Intel user ticks **Start with Windows**, the app copies itself to the admin-protected path `C:\Program Files\XiaomiDimming\XiaomiDimming.exe` (rejecting reparse points and user-writable folders) and registers the logon task (`XiaomiDimmingAutoStart`) in-memory via the Windows Task Scheduler COM API (`Schedule.Service`) with zero temporary XML files on disk.
- **Linux Runtime & I2C Safety:** Linux lock/state files stay inside `XDG_RUNTIME_DIR` or `~/.cache/xiaomi-dimming/run` (`0700`, symlink-checked, never `/tmp`), and explicit `--bus /dev/i2c-N` refuses non-display SMBus/SPD buses before probing.
- **Deterministic Releases & CI:** Windows and Linux release binaries (`XiaomiDimming.exe`, `xiaomi-dimming-linux`, `xiaomi-dimming-linux-gui`) are verified by dual clean builds with identical SHA-256 digests in GitHub Actions, with least-privilege permissions, **63 automated safety tests** (30 Windows + 33 Linux), and build provenance attestation.

> **Anti-cheat note:** Anti-cheat vendors control their own detection policies and can flag any third-party tool at any time. Use at your own discretion.

---

## 5. Reporting Issues

If you discover a safety bug or protocol issue, please open a GitHub issue with the output of `.\XiaomiDimming.exe probe | Out-Host` (`./xiaomi-dimming-linux probe` on Linux) or the tray's **Copy Diag** (**Copy Diagnostics** on Linux) button (which contains no personal data).
