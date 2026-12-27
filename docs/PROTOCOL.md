# Xiaomi G Pro 27i DDC/CI Protocol Reference (`SC2E` Engine)

This document records the wire protocol, hardware quirks, and safety mechanisms implemented in `src/Protocol.cs` and `src/MonitorBackend.cs` (and mirrored in `linux/xiaomi_dimming/`) for the **Xiaomi Mini LED Gaming Monitor G Pro 27i** (`P27QBA-RGPGL`, EDID `XMI27B2`, firmware `1.0.0.7`) and **Redmi G Pro 27 CN** (EDID `XMIB015`, firmware `1.0.12` / `1.0.19`), both using the MediaTek/MStar `MT9800` / `MST9U5` scaler.

---

## 1. DDC/CI Wire Framing

All traffic uses standard VESA DDC/CI I2C address **7-bit `0x37`** (**8-bit `0x6E` write / `0x6F` read**):

- **Host -> Monitor write frame:**
  ```text
  [0x6E, 0x51, 0x80 | payload_len, payload[0..len-1], xor_chk]
  xor_chk = 0x6E ^ 0x51 ^ (0x80 | len) ^ payload[0] ^ ... ^ payload[len-1]
  ```
- **Monitor -> Host reply frame:**
  ```text
  [0x6E, 0x80 | data_len, data[0..data_len-1], xor_chk]
  xor_chk = 0x50 ^ 0x6E ^ (0x80 | data_len) ^ data[0] ^ ... ^ data[data_len-1]
  ```
  *(Per VESA DDC/CI, the monitor reply checksum includes the implicit virtual host address `0x50`.)*

### Verified Test Vectors (Observed Live on `1.0.0.7`)
| Operation | Wire Frame (Hex) |
|---|---|
| Read `SC2E_4A` (`0x2E80004A`) | `6E 51 86 CC A8 2E 80 00 4A 39` |
| Write `SC2E_4A = 0x00` | `6E 51 87 CC A7 2E 80 00 4A 00 37` |
| Register reply (`val = 0xFF`) | `6E 81 FF 40` |
| VCP Get `0x10` (Brightness) reply | `6E 88 02 00 10 00 00 64 00 64 A4` |
| VCP Get `0xC9` (Firmware Level) reply | `6E 88 02 00 C9 01 FF FF 00 00 7C` (`0x0000`) |
| VCP Get `0xC8` (Controller Type) reply | `6E 88 02 00 C8 01 00 00 56 05 2E` (`0x5605`) |
| VCP Get `0xC6` (App Enable Key) reply | `6E 88 02 00 C6 01 FF FF 45 CC FA` (`0x45CC`) |
| VCP Get `0xFD` (Vendor VCP) reply | `6E 88 02 00 FD 01 FF FF 00 74 3C` (`0x0074`) |
| `CMD 0xCC 0x36` (Panel String, 30 bytes) | `6E 9B "MST9U5_PanelCMIM236HGJ_L21\0" D7` |

---

## 2. Window-Relative `SC2E` Addressing (`0x2E8000xx`)

Inside `MT9800` firmware `1.0.0.7`, AlignControl Table #1 exposes:
- `CMD 0xCC 0xA8 <u32_be addr>` — Read 1 scaler register byte (`6E 81 VAL CHK`).
- `CMD 0xCC 0xA7 <u32_be addr> <u8 val>` — Write 1 volatile scaler register byte.

When bit 23 (`0x00800000`) is set, the firmware helper **adds** `window[0].sc_base = 0x00102F00` internally before switching to sub-bank `addr >> 24` (`0x2E`):
- Passing **`0x2E8000xx`** produces `0x2E8000xx + 0x00102F00 = 0x2E902Fxx` (exact atomic `SC2E` access).
- **Never** pass `0x2E902Fxx`: double-adding `0x00102F00` writes to invalid RIU address `0x00205E00` and stalls the monitor MCU until a 5-second power unplug. `DdcCommandPolicy` blocks `0x2E902Fxx` unconditionally.

---

## 3. Stale-Reply Defense (Request-Bound Reads)

Because `CMD 0xCC 0xA8` replies (`6E 81 VAL CHK`) do not echo the requested register address, an unbound read loop can silently accept an older `6E 81` reply if a previous read failed without consuming offset 0 or if a driver/GPU replays offset 0 after a dropped DisplayPort AUX write.

`DimmingEngine.TryReadRegBound` eliminates this via `IBufferPrimer`:
1. **`VcpBufferPrimer` (`AlwaysVcp0x10`):** Sends VCP Get `01 10` (`6E 88 02 00 10 ...`, length `0x88`) before every register read so offset 0 never holds a `6E 81` reply.
2. **`AdaptiveProbeOrPrimeBufferPrimer` (default):**
   - Hard-primes with VCP `01 10` on session start, after any transport fault, and every 64 reads.
   - Before each `CC A8`, issues a fast (~2 ms) 8-byte probe read:
     - On real AMD DP 180Hz hardware (where reading advances the TX FIFO linearly into non-`6E 81` SRAM bytes such as `E6 D2 D0 A4`), the probe proves offset 0 is not sitting at the read head without waiting 30+ ms per register.
     - If the probe fails **or** returns any `6E 81` frame (e.g., an unconsumed reply or a `ReplayLastReply`-style driver), it immediately hard-primes with VCP `01 10` and latches `AlwaysVcp0x10` mode for the rest of the session.
3. **Adaptive reply timing & glitch-free staged write verification:** `TryReadRegBound` uses an adaptive delay ramp (`6 ms -> 12 ms -> 25 ms` on retries) tuned to the `MT9800` 180Hz reply latency while still accommodating slower HDMI/NVIDIA links. `SetModeInternal` pre-validates all changed registers against `DdcCommandPolicy` and applies them in **verified hardware stages** (`12 ms` write pacing) so `Enable=ON` never sees `Gain=0` or `0x042C bit 2 = 0` and `Floor=0x00` never sees `Enable=OFF` or `Gain=0`, rolling back transactionally in reverse stage order on timeout.
4. **Read-only startup warm-up (`WarmStatus`):** Silently evaluates and caches the firmware gate and masked-register preserved bits (including `RIU 0x042C`) on tray startup/wake (0 writes) so the user's first toggle runs at full cached speed.

---

## 4. DisplayPort 1.4 AUX 16-Byte Chunking (`CMD 0xCC 0x36`)

`CMD 0xCC 0x36` returns a 30-byte frame (`6E 9B` + 27-byte null-terminated string + checksum `0xD7`). Over AMD ADL DisplayPort AUX, requesting `>16` bytes in a single `ADL_Display_DDCBlockAccess_Get` read silently discards bytes `0..15`. `DimmingEngine.TryReadPanelId` therefore reads **two consecutive 16-byte chunks** (`16 + 16`) and validates the full 30-byte XOR checksum.

---

## 5. Multi-Factor Firmware Gate

Live probing on Xiaomi G Pro 27i `1.0.0.7` showed that Xiaomi left VCP `0xC9` (Display Firmware Level) unpopulated (`0x0000`, max `0xFFFF`). Therefore, `EvaluateFirmwareGate` checks **three independent layers** before permitting any write:
1. **Panel ID (`CMD 0xCC 0x36`):** Must verify checksum and contain `MST9U5_PanelCMIM236HGJ_L21` (never skippable).
2. **Bound `SC2E` sanity:** `SC2E_48 == 0xFF`, `SC2E_B0 == 0xFF`, and `(SC2E_79 & 0x01) == 0` (never skippable). Note: `SC2E_79` bits 2, 5, and 7 have active runtime writers in firmware for picture/HDR paths, so only bit 0 (gain MSB) is invariant.
3. **VCP Identity Fingerprint:** Matches `0xC9` (`0x0000`), `0xC8` (`0x5605`), `0xC6` (`0x45CC`), and `0xFD` (`0x0074`) against `KnownFirmware.VerifiedProfiles`. Unrecognized firmware defaults to **read-only mode** unless `allow_unknown_firmware=true` is explicitly configured.

---

## 6. MT9800 180Hz VSync ISR Bank-Race Guard (`0x0542B0`)

Live 200-status stress testing at 180Hz uncovered a ~1-in-1,400 firmware race: `ReadRegByte` (`0x0542B0`) writes sub-bank `0x2E` to `0x00102F00` (`0x0542D3`) and reads `0x00102Fxx` (`0x0542EF`) **without disabling interrupts**. If the 180Hz VSync ISR preempts that window and switches scaler sub-banks, `ReadRegByte` returns a valid checksummed reply containing the byte at offset `xx` from the wrong bank (e.g. `SC2E_4A = 0x2E` instead of `0x00`).

`DimmingEngine` defeats this in three places:
1. **`TryReadSnapshot`:** If a 7-register snapshot decodes to `Unknown`, automatically re-reads once (0 ms overhead on normal reads).
2. **`EvaluateFirmwareGate`:** If `SC2E_48`/`B0`/`79` looks mismatched, re-reads once before aborting into read-only mode.
3. **`SetModeInternal` (`TryReadRegConsensus`):** Requires **2 consecutive agreeing bound reads** on every masked RMW register (`8C`, `78`, `79`, `3E`) before computing its masked target byte, preventing a wrong-bank read from ever corrupting preserved bits.

---

## 7. `SC2E` Local Dimming Register Table

| Register | Field | Mask | Off | Low | Medium | High |
|---|---|---|---|---|---|---|
| `0x2E80004A` | LD Strength | `0xFF` | `0x00` | `0xFF` | `0xFF` | `0xFF` |
| `0x2E80008C` | LD Enable | `0x40` (bit 6) | `0` | `1` | `1` | `1` |
| `0x2E800078` | LD Gain (lo) | `0xF0` (bits 7:4) | `0x00` | `0x80` (8) | `0xB0` (11) | `0xF0` (15) |
| `0x2E800079` | LD Gain (hi) | `0x01` (bit 0) | `0` | `0` | `0` | `0` |
| `0x2E80003E` | LD Param2 | `0x0F` (bits 3:0) | `0x00` | `0x01` | `0x06` | `0x08` |
| `0x2E800087` | LD Floor 1 | `0xFF` | `0xF5` | `0xF5` | `0x00` | `0x00` |
| `0x2E800049` | LD Floor 2 | `0xFF` | `0xF5` | `0xF5` | `0x00` | `0x00` |
| `0x2E80004B` | LD Global Strength | `0x10..0xFF` | — | LUT(`VCP 0x10`) / `0xFF` (HDR) | LUT(`VCP 0x10`) / `0xFF` (HDR) | LUT(`VCP 0x10`) / `0xFF` (HDR) |
| `0x0000042C` | Backlight Mode GPIO (direct RIU) | `0x04` (bit 2) | `0` (if entered from OSD-Off) | `1` (LD-SPI) | `1` (LD-SPI) | `1` (LD-SPI) |

Note: Firmware's internal `SetLocalDimming()` enum is non-linear (`0 = Off`, `2 = Low`, `1 = Medium`, `3 = High`), which is why Low keeps Floors at `0xF5` while Medium and High set Floors to `0x00`. When monitor OSD Local Dimming is Off (`0x042C bit 2 = 0`), the app syncs `SC2E_4B` to the firmware's 11-point brightness LUT in SDR — or **`0xFF` (100% peak brightness) in HDR** — before setting `0x042C bit 2 = 1`, and restores `bit 2 = 0` when returning to Off. When OSD Local Dimming is already On (`bit 2 = 1`), neither `SC2E_4B` nor `0x042C` is modified.
