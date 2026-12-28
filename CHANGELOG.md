# Changelog

All notable changes to this project will be documented in this file.

## [1.3.2] - 2026-12-28

### Security Hardening, Redesigned Windows Popover UI, Redmi `1.0.12` Support, Manual Update Check & Linux Wayland Fixes
- **Windows security hardening:**
  - Elevated Intel auto-start (`XiaomiDimmingAutoStart`) now installs a locked copy to `C:\Program Files\XiaomiDimming\XiaomiDimming.exe` and registers the logon task in-memory via the Windows Task Scheduler COM API (no temporary XML files in `%TEMP%` and no unsupervised rewriting of elevated tasks to user-writable folders).
  - Hardened cross-privilege DDC bus and single-instance mutex ACLs (current user + Administrators) and enabled UIPI message delivery so non-elevated CLI calls refresh an elevated tray cleanly.
- **Redesigned Windows tray popover UI:** Replaced the legacy WinForms context menu with a grouped Dark/Light popover sheet featuring a 4-stop Local Dimming pill bar, direct SDR/HDR Enforce controls, a Preferences view (`Toggle Target: Low/Med/High`, `Left-Click`, `Global Hotkey`, theme/notifications/startup switches), and native OS cursor & per-monitor DPI handling.
- **Official Redmi G Pro 27 CN (`XMIB015`) firmware `1.0.12` support (Issue #8):** Verified byte-for-byte compatibility with `1.0.19` and updated the verified profile label to `Redmi G Pro 27 1.0.12 / 1.0.19` across Windows, Linux, diagnostics, and docs.
- **Cleaner HDMI -> DisplayPort wake & input switching (Windows):** Suppressed false-alarm "Firmware not verified" Safety Notice popups during automated background Enforce retries on already-verified monitors, and added a single-shot cancelable 2-second retry when post-wake status catches the monitor mid-input-switch (`State=Unknown`) instead of writing into a waking scaler.
- **Windows tray polish & stability:**
  - Added **Toggle Target: Low** alongside High and Medium (`Preferences ▸ Toggle Target`), matching Linux.
  - Added on-demand **Preferences ▸ Check for Updates** (strictly manual — zero automatic or background network requests, hard-pinned to official GitHub Releases).
  - Fixed rollback bit-preservation, atomic config saves, bounded diagnostics tail reads, non-blocking graceful exit, reusable idle-trim timer, CLI-to-Enforce target syncing, and Enforce-OFF SDR -> HDR brightness resync.
- **Linux Wayland HDR, lifecycle & tray fixes:**
  - Fixed KDE Plasma 6.3+ Wayland HDR detection (`wp_color_manager_v1` luminance headroom + `kde_output_device_v2` fallback without dual binding), thread-safe Wayland state, and NVIDIA connector matching.
  - Matched Windows `desired_mode_hdr` default (`Unknown`), fixed safe `state.json` clearing (only when hardware confirms Global PWM), fixed X11 SDR detection, and prevented CLI `--target` from overwriting saved config.
  - Fixed KDE tray radio-button checkmark sync, added **Toggle Target: Low**, attached D-Bus wake listeners on Qt/Tk backends, reaped dialog child processes (0 zombies), escaped `.desktop` `Exec=` paths cleanly, hardened runtime directory creation (no `/tmp` fallback), and restricted explicit `--bus` to display I2C adapters only.
- **63 automated safety tests:** 30 Windows SelfTests + 33 Linux unit tests.

## [1.3.1] - 2026-12-21

### Fix Windows 11 ACM/HDR Detection, OSD-Off Brightness, Mixed-DPI Scaling & Linux Enforce Mode
- **Fixed Windows 11 Auto Color Management (ACM) breaking SDR/HDR Enforce (Issue #7):** Updated `WindowsHdrDetector` to query Windows 11 24H2+ `DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO_2` (`type = 15`), strictly treating only `activeColorMode == HDR (2)` as HDR while keeping `WCG / ACM (1)` and `SDR (0)` as SDR (with legacy `!wideColorEnforced` fallback for Windows 10 / pre-24H2). Diagnostics now show `Active=SDR`, `Active=SDR (ACM)`, or `Active=HDR`.
- **Fixed brightness jumping to 100% on HDR → SDR and dropping to SDR brightness in HDR (Issue #7):** Preserves `pwm_handoff.flag` across `DisplaySettingsChanged`, exposes `RIU 0x042C` in `WarmStatus`, restores Global PWM (`bit 2 -> 0`) when returning to SDR (both with Enforce Mode on and off), always keeps `SC2E_4B = 0xFF` (100% peak brightness) in HDR, and re-syncs `SC2E_4B` on `High/Medium -> Low` transitions in both Windows and Linux.
- **Fixed giant tray menu when switching from a 4K primary display to 1440p/1080p:** Menu fonts now use `GraphicsUnit.Pixel` computed directly from the active monitor's DPI under the cursor, preventing WinForms' stale startup-DPI blowup.
- **Debounced idle RAM trim after hotkey presses:** Spamming the global hotkey now returns working set to ~1–2 MB automatically ~2 seconds after you stop.
- **Linux `Enforce Chosen Mode` & Wayland HDR support:** Added **Settings ▸ Enforce Chosen Mode** with separate SDR/HDR memory across all Linux GUI backends, using a zero-polling D-Bus wake listener (`login1`, `ScreenSaver`, GNOME Mutter, KDE KScreen/Solid) and an event-driven pure-stdlib Wayland HDR listener (`wp_color_manager_v1` + `kde_output_device_v2`, 0% idle CPU), plus OSD-Off HDR `SC2E_4B = 0xFF` & `High ↔ Medium ↔ Low` brightness sync.
- **59 automated safety tests:** 28 Windows SelfTests + 31 Linux unit tests.

## [1.3.0] - 2026-12-16

### Intel GPU Support, Linux Support, Updated Windows Tray UI & SDR/HDR Enforce
- **Intel GPU support (Windows):** Added `IntelIgclSession` (`ControlLib.dll`) supporting 11th-gen+ Intel Core UHD / Iris Xe iGPUs and discrete Intel Arc GPUs, with 1-click **Restart as Administrator**, automatic elevated logon task (`XiaomiDimmingAutoStart`) when **Start with Windows** is checked, and clean `--json` output. Hardware-verified on Intel Iris Xe HDMI.
- **Linux support (`xiaomi-dimming-linux-gui` & `xiaomi-dimming-linux`):** Added standalone Python 3 system-tray GUI (~47 KB) and CLI (~25 KB) over `/dev/i2c-*` covering **AMD, NVIDIA, and Intel** GPUs with zero `pip` packages. Hardware-verified on Fedora KDE Plasma Wayland.
- **Updated Windows Tray UI & Low Idle RAM:** Refined Windows 11 rounded-corner Dark/Light tray menu with `Segoe UI Variable Text`, 4K & mixed-DPI scaling, same-monitor submenu placement, live stay-open theme/setting toggles, minimal vector icons, and post-idle working-set trimming (~1–2 MB idle RAM).
- **Separate SDR & HDR Memory for Enforce Mode:** Remembers `desired_mode_sdr` and `desired_mode_hdr` independently via Windows `DisplayConfig` so toggling HDR (`Win + Alt + B`) never overwrites your SDR choice.
- **Zero Background DDC/CI Traffic on Game Launch:** When **Enforce Chosen Mode** is off, display/resolution changes only invalidate the cached session (`0 ms` I2C traffic).
- **Boot-Scoped CLI Handoff & Clean NVIDIA Label:** Scoped cross-process `pwm_handoff.flag` to the current Windows boot session (auto-cleared on wake/HDR/display changes) and removed the old `"NVIDIA (Experimental)"` label from the compiled binary.
- **50 Automated Safety Tests & Multi-Platform CI:** 27 Windows SelfTests + 23 Linux unit tests, dual-build deterministic SHA-256 verification for all 3 binaries, and GitHub build provenance attestations.

## [1.2.3] - 2026-12-15

### Fix OSD-Off Blinding Brightness Bug, Glitch-Free Staged Switching & Faster Toggles
- **Fixed blinding brightness when OSD Local Dimming is Off:** When the monitor OSD has Local Dimming set to Off, the backlight driver stays in Global PWM mode (`RIU 0x042C bit 2 = 0`) with a stale LD brightness register (`SC2E_4B`). Enabling Local Dimming from the app now reads current brightness (`VCP 0x10`), syncs `SC2E_4B` using the firmware's exact 11-point brightness LUT (`0x10..0xFF`), switches `RIU 0x042C bit 2 -> 1` (LD-SPI zone mode) in its own verified stage, and cleanly restores `bit 2 -> 0` when returning to Off so the monitor's OSD brightness slider keeps working natively. When OSD Local Dimming is already On (`bit 2 = 1`), neither register is touched.
- **Fixed rare ~0.01 s dark flash & transient mid-switch banding:** Replaced the blind 6-register burst with staged verified write ordering (`[SC2E_4B, 78, 79, 3E]` -> `[0x042C]` -> `[4A, 8C]` -> `[87, 49]` when enabling; `[87, 49]` -> `[8C, 4A]` -> `[78, 79, 3E, 0x042C]` when disabling) with `12 ms` write pacing and full unified reverse-order rollback.
- **Faster hotkey switching (OSD-Off & OSD-On):** Reuses `VCP 0x10` brightness reads as a free buffer prime (`NotifyVcpPrimed`), caches `RIU 0x042C` preserved GPIO bits on startup/wake (`WarmStatus`), and tunes read wait timing (`6 ms` first-try ramp).
- **Expanded `probe` diagnostics:** Read-only `probe` output now includes `BL Mode/Str : RIU_042C=0x.. (bit2=.., ..) SC2E_4B=0x..`.
- **22 automated self-tests:** Added Test #21 (OSD-Off handoff, LUT vectors, policy bounds, rollback, OSD-On no-op) and Test #22 (zero dark-flash & bright-flash intermediate states across 1,000+ transitions at 30% packet drops).

## [1.2.2] - 2026-12-15

### Redmi G Pro 27 (`XMIB015`, `1.0.19`) Full Switching Support
- **Enabled out-of-the-box switching for Redmi G Pro 27 CN (`XMIB015`, firmware `1.0.19`):** Community read-only probe across all 4 OSD modes (`Off / Low / Medium / High`) confirmed identical panel string (`MST9U5_PanelCMIM236HGJ_L21`), VCP fingerprint (`C9=0x0000`, `C8=0x5605`, `C6=0x45CC`, `FD=0x0074`), `SC2E` signature (`48=0xFF`, `B0=0xFF`, `79=0x24`), and exact byte-for-byte `SC2E` register layout across all 4 modes. Added `"Redmi G Pro 27 1.0.19"` (`XMIB015`) to `KnownFirmware.VerifiedProfiles`.
- **Updated Test #20 & README:** Verifies both `XMI27B2` and `XMIB015` pass the firmware gate while unrecognized EDIDs remain strictly read-only. NVIDIA remains labeled Experimental pending community write confirmation.

## [1.2.1] - 2026-12-15

### Redmi G Pro 27 (`XMIB015`) Read-Only Support & Diagnostics
- **Added `XMIB015` EDID detection (read-only by default):** Recognizes both `XMI27B2` (Xiaomi G Pro 27i Global) and `XMIB015` (Redmi G Pro 27 CN) so `XMIB015` owners can safely run `probe` and `status` with 0 hardware writes. Bound `KnownFirmware.VerifiedProfiles` to `EdidModel` so writes remain blocked on `XMIB015` until community probe reports confirm the register layout.
- **Active EDID diagnostics:** `MonitorNotFound` messages on AMD ADL and NVIDIA NVAPI now list all active monitor PNP IDs detected on GPU outputs.
- **Cleaner CLI `probe` output:** Reports the exact matched EDID model (`XMI27B2` vs `XMIB015`) in text and `--json` output and replaces console em-dashes with plain ASCII `-`.
- **20 automated self-tests:** Added Test #20 covering `XMI27B2`/`XMIB015` EDID decoding, `XMIB015` read-only gate enforcement, and `allow_unknown_firmware` override verification.

## [1.2.0] - 2026-12-14

### Compact UI & Custom Global Hotkeys
- **Redesigned compact tray menu:** Shrunk from 17 top-level rows down to 8 crisp rows (`Segoe UI 8.6 pt`, `4×1 px` row padding, `3 px` menu padding, slim check gutter with `6 px` accent dots, compact `OFF · DisplayPort` header, and native Windows 11 rounded corners via `DWMWA_WINDOW_CORNER_PREFERENCE` on the main menu and all submenus).
- **`Settings ▸` submenu:** Grouped `Toggle Target`, `Global Hotkey`, `Left-Click Action`, `Enforce Chosen Mode`, `Light/Dark Theme`, `Show Popups`, `Start with Windows`, `Refresh Status`, and `Copy Diagnostics` cleanly under `Settings ▸`.
- **Custom Global Hotkey Recorder (`Settings ▸ Global Hotkey ▸ Custom...`):** Press any `Ctrl/Alt/Shift + key` or `F1–F24` combo in a themed dark/light capture dialog with live Windows `RegisterHotKey` conflict checking, AltGr warnings, and persistence in `config.txt` (`Custom:<mods>:<vk>`).

### ~3× Faster Switching & Pre-Warmed First Toggle
- **Pre-warmed read-only startup (`WarmStatus`):** Silently verifies and caches the firmware gate + masked-register preserved bits on app launch/wake (0 writes), cutting the **very first toggle** on DP 180Hz from `~3,500 ms` down to **`~514 ms`**.
- **Adaptive fast DDC timing:** Measured real `MT9800` 180Hz reply latency (`~6–8 ms`) and switched to an adaptive delay ramp (`8 ms → 16 ms → 30 ms` on retries) with `0 ms` post-read gap, cutting `status` reads from `~900 ms` to **`~338 ms`**.
- **Optimistic burst write + full bound readback:** Sends pre-validated register writes in a rapid `8 ms`-spaced burst (~250 ms visual switch) followed by full bound readback verification and retry on any dropped packet (cached toggles: **421–788 ms**, **615 ms median**, 24/24 live DP 180Hz toggles passed with 0 failures).
- **Session-cached preserved-bit consensus:** Avoids redundant masked-register reads when preserved bits already match an earlier confirmed read in the same session, while still triggering full 2-read VSync ISR consensus immediately on any mismatch.
- **Reduced mid-toggle hard-prime pauses:** Raised periodic VCP `0x10` hard-prime interval from `16` to `64` fast reads (still fast-probes before every read and latches hard-priming on any `6E 81` replay).

### Complete Auto-Remember (`Enforce Chosen Mode`)
- **PC boot / app launch:** Re-applies your saved mode once at Windows startup if the monitor reverted during reboot (with a 1-time 3 s retry if the GPU driver is still initializing at login).
- **Monitor idle standby wake (`GUID_CONSOLE_DISPLAY_STATE`):** Catches Windows "turn off my screen after X minutes" OFF → ON transitions (which do not fire `PowerModes.Resume`).
- **Windows Lock / Unlock (`SessionUnlock`):** Added alongside PC sleep/wake and HDR/display changes, with atomic event debouncing so overlapping wake/unlock events trigger only one clean refresh.
- **Lock-in fix:** Enabling `Enforce Chosen Mode` now immediately records the current active mode.

### Testing
- Expanded automated simulated-monitor test suite to **19/19 SelfTests** (added Test #19 covering `WarmStatus` read-only pre-warming, burst-write verification under 30% packet drops, and cached-session ISR glitch recovery).

## [1.1.0] - 2026-12-14

### Hardware Verification Summary
- Verified on **Xiaomi G Pro 27i (`XMI27B2`, `1.0.0.7`, AMD Radeon RX 9070 XT)** across **DisplayPort 180Hz** (`probe`, 200× `status`, 150× consecutive `toggle` with 0 failures, all 4 modes, Windows HDR toggle, mid-write DP cable unplug & replug recovery, and safe Exit mid-toggle) and **HDMI** (`probe`, all 4 modes, and 10× `toggle` with 0 failures).
- **NVIDIA NVAPI** remains **Experimental — not hardware-verified** until community hardware testing confirms it.

### Security & Protocol Safety
- **Request-bound register reads (fixes stale-reply aliasing):** Replaced unbound `ReadReg` with `TryReadRegBound` backed by a pluggable `IBufferPrimer` (`AdaptiveProbeOrPrimeBufferPrimer` + `VcpBufferPrimer`). Proven 0 stale reads across 200,000 simulated reads under 30% DP AUX drops and worst-case `ReplayLastReply`.
- **Non-bypassable command allowlist (`DdcCommandPolicy`):** Every outgoing I2C address and DDC/CI payload is validated centrally in code, enforcing strict masked-write preservation on `SC2E_8C`, `SC2E_78`, `SC2E_79`, and `SC2E_3E` and explicitly blocking VCP Set (`0x03`), `0x92`, `0xB2`, `CC 30`, `CC 54`, `0xFB`, and `0x2E902Fxx`.
- **Multi-factor firmware gate:** Before any write, verifies `CMD 0xCC 0x36` panel string (`MST9U5_PanelCMIM236HGJ_L21` via DP AUX-safe 16+16 chunked reads), bound `SC2E_48 == 0xFF` / `SC2E_B0 == 0xFF` / `(SC2E_79 & 1) == 0`, and VCP fingerprint (`0xC9`, `0xC8`, `0xC6`, `0xFD`). Unmatched firmware runs read-only unless `allow_unknown_firmware=true` is explicitly enabled.
- **MT9800 180Hz VSync ISR bank-race consensus guard:** Caught live during 200-status DP 180Hz stress testing (~1-in-1,400 wrong-bank read in firmware `ReadRegByte 0x0542B0`). Added automatic single retry on `Unknown` snapshot / gate signature mismatch and 2-read consensus (`TryReadRegConsensus`) on every masked RMW register (`8C`, `78`, `79`, `3E`) before writing.
- **Transactional rollback & shared deadlines:** Every operation is bounded by a `Stopwatch` deadline. Partial write failures perform best-effort rollback and return the measured hardware state (`PartialStateException`) rather than assumed target bytes.

### Robustness & Backends
- **Persistent `SessionManager`:** Keeps the AMD ADL / NVAPI session open across tray toggles, caches the firmware gate per session (cutting cached tray toggle latency to ~1.4–1.8 s on DP 180Hz), and auto-invalidates on 3 consecutive transport failures, `MonitorNotFound`, wake from sleep, or display changes.
- **Single-pass `Toggle()`:** Reads all 7 registers once instead of double-reading `4A`/`8C`.
- **NVIDIA NVAPI hardening (still Experimental — not hardware-verified):** Removed undocumented `I2CReadEx`/`I2CWriteEx` fallbacks, switched NVAPI to process-lifetime initialization (never calling `NvAPI_Unload` or `FreeLibrary` repeatedly), and added checksum-validated `0x6F`/`0x6E` read-address latching (`NvapiReadAddrSelector`).
- **AMD ADL active-output check:** Now checks `(iDisplayInfoMask & 1) != 0` before trusting `iDisplayInfoValue & 1`.
- **Error surfacing & rolling log:** Added `%AppData%\XiaomiDimming\log.txt` (256 KB rolling + `.old`), explicit short error reasons in tray status/tooltip, one-time session safety warning balloons on gate/policy/partial-state aborts, and a **Copy Diagnostics** menu item.
- **Safe graceful Exit:** Runs DDC transactions on a tracked foreground thread and waits up to 7 s on Exit instead of terminating mid-write.

### CLI & UX
- **Built-in CLI (`probe`, `--json`, structured exit codes):** `XiaomiDimming.exe` supports `status`, `probe` (read-only), `toggle`, `high`, `medium`, `low`, `off`, `--json`, and structured exit codes (`0=ok, 1=error, 2=usage, 3=not-found, 4=firmware/policy, 5=timeout/protocol, 6=partial-state`).
- **Safer hotkeys:** Changed default hotkey to `Ctrl + Alt + F11` (AltGr-safe), removed bare `F9` (migrating old configs with a log warning), and labeled `Ctrl + Alt + L` / `D` with an AltGr note.
- **Opt-in Enforce Mode:** Optionally re-applies your last chosen mode once after wake, display change, or monitor reconnect (default off, strictly non-looping).
- **Menu & input polish:** Refresh on menu open (>5 s stale, zero background polling), single-slot latest-wins pending queue while busy, auto-updating Start-with-Windows path when the `.exe` moves, configurable Left-Click Action (`Toggle` / `Open Menu`) with 400 ms debounce, and embedded `PerMonitorV2` + Windows 10/11 `app.manifest`.

### Build, Testing & Documentation
- **18 automated simulated-monitor self-tests (`SelfTests.exe`):** Run automatically in `build.ps1` and GitHub Actions CI.
- **True deterministic release builds:** Added SDK-style `XiaomiDimming.csproj` and `SelfTests.csproj` with `<Deterministic>true</Deterministic>` and dual-build SHA-256 equality verification in CI.
- **Hardened CI:** Least-privilege workflow permissions (`contents: read` top-level; write/attestation scoped to tag-only `release` job), SHA-pinned GitHub Actions, `.github/dependabot.yml`, `SHA256SUMS.txt`, and build provenance attestation.
- **Honest docs:** Corrected README metrics and claims; added `SECURITY.md`, `CHANGELOG.md`, and `docs/PROTOCOL.md`.

## [1.0.0] - 2026-12-14

- Initial public release: silent Windows tray utility toggling Local Dimming (`Off`, `Low`, `Medium`, `High`) on Xiaomi G Pro 27i (`XMI27B2`, `1.0.0.7`) via AMD ADL (`atiadlxx.dll`) and initial NVIDIA NVAPI (`nvapi64.dll`) implementation.
