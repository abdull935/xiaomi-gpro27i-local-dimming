# Changelog

All notable changes to this project will be documented in this file.

## [1.1.0] - 2026-12-14

### Hardware Verification Summary
- Verified on **Xiaomi G Pro 27i (`XMI27B2`, `V1.0.07`, AMD Radeon RX 9070 XT)** across **DisplayPort 180Hz** (`probe`, 200× `status`, 150× consecutive `toggle` with 0 failures, all 4 modes, Windows HDR toggle, mid-write DP cable unplug & replug recovery, and safe Exit mid-toggle) and **HDMI** (`probe`, all 4 modes, and 10× `toggle` with 0 failures).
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
- **Dedicated console CLI (`XiaomiDimmingCli.exe`):** Synchronous `/target:exe` binary for scripts and Stream Deck with `status`, `probe` (read-only), `toggle`, `high`, `medium`, `low`, `off`, `--json`, and structured exit codes (`0=ok, 1=error, 2=usage, 3=not-found, 4=firmware/policy, 5=timeout/protocol, 6=partial-state`).
- **Safer hotkeys:** Changed default hotkey to `Ctrl + Alt + F11` (AltGr-safe), removed bare `F9` (migrating old configs with a log warning), and labeled `Ctrl + Alt + L` / `D` with an AltGr note.
- **Opt-in Enforce Mode:** Optionally re-applies your last chosen mode once after wake, display change, or monitor reconnect (default off, strictly non-looping).
- **Menu & input polish:** Refresh on menu open (>5 s stale, zero background polling), single-slot latest-wins pending queue while busy, auto-updating Start-with-Windows path when the `.exe` moves, configurable Left-Click Action (`Toggle` / `Open Menu`) with 400 ms debounce, and embedded `PerMonitorV2` + Windows 10/11 `app.manifest`.

### Build, Testing & Documentation
- **18 automated simulated-monitor self-tests (`SelfTests.exe`):** Run automatically in `build.ps1` and GitHub Actions CI.
- **True deterministic release builds:** Added SDK-style `XiaomiDimming.csproj`, `XiaomiDimmingCli.csproj`, and `SelfTests.csproj` with `<Deterministic>true</Deterministic>` and dual-build SHA-256 equality verification in CI.
- **Hardened CI:** Least-privilege workflow permissions (`contents: read` top-level; write/attestation scoped to tag-only `release` job), SHA-pinned GitHub Actions, `.github/dependabot.yml`, `SHA256SUMS.txt`, and build provenance attestation.
- **Honest docs:** Corrected README metrics and claims; added `SECURITY.md`, `CHANGELOG.md`, and `docs/PROTOCOL.md`.

## [1.0.0] - 2026-12-14

- Initial public release: silent Windows tray utility toggling Local Dimming (`Off`, `Low`, `Medium`, `High`) on Xiaomi G Pro 27i (`XMI27B2`, `V1.0.07`) via AMD ADL (`atiadlxx.dll`) and initial NVIDIA NVAPI (`nvapi64.dll`) implementation.
