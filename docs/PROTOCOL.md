# Xiaomi G Pro 27i DDC/CI Protocol Reference (`SC2E` Engine)

This document records the wire protocol, hardware register map, local dimming pipeline, hardware quirks, and safety mechanisms implemented in `src/Protocol.cs` and `src/MonitorBackend.cs` (and mirrored in `linux/xiaomi_dimming/`) for the **Xiaomi Mini LED Gaming Monitor G Pro 27i** (`P27QBA-RGPGL`, EDID `XMI27B2`, firmware `1.0.0.7`) and **Redmi G Pro 27 CN** (EDID `XMIB015`, firmware `1.0.12` / `1.0.19`). Both models share the MediaTek/MStar `MT9800` / `MST9U5` scaler driving a **48 × 24 (1,152-zone)** Mini-LED backlight (`MST9U5_PanelCMIM236HGJ_L21`).

---

## 1. DDC/CI Wire Framing & Transports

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

### Platform Transport Notes
- **Windows:** Uses native GPU I2C/AUX APIs — AMD ADL (`atiadlxx.dll`), NVIDIA NVAPI (`nvapi64.dll`, `NvAPI_I2CWriteEx` / `NvAPI_I2CReadEx`), and Intel IGCL (`ControlLib.dll`, `ctlI2CAccess`).
- **Linux (`/dev/i2c-*`):** Uses kernel `I2C_RDWR` targeting 7-bit address `0x37`. The kernel transmits the `0x6E`/`0x6F` address byte automatically, so the write buffer starts at `0x51` (omitting the leading `0x6E`), while `xor_chk` **still includes `0x6E`**.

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

## 2. Scaler & RIU Addressing (`CMD 0xCC 0xA8 / 0xA7`)

AlignControl Table #1 (`0xCC`) exposes three commands used by this app:
- `CMD 0xCC 0x36` — Read the 27-byte null-terminated panel ID string (30-byte reply frame).
- `CMD 0xCC 0xA8 <u32_be addr>` — Read 1 volatile register byte (`6E 81 VAL CHK`).
- `CMD 0xCC 0xA7 <u32_be addr> <u8 val>` — Write 1 volatile register byte (RAM/scaler register only — no NVRAM/flash writes).

### Bit 23 Addressing Rule (`0x00800000`)
The firmware's register helper (`0x0542B0`) interprets `<u32_be addr>` based on bit 23:
- **Bit 23 = `1` (Window-relative sub-banked scaler register, e.g. `0x2E8000xx`):**
  The firmware adds `window[0].sc_base = 0x00102F00` internally and switches scaler sub-bank `0x00102F00` to `addr >> 24` (`0x2E`).
  Passing **`0x2E8000xx`** resolves cleanly to `0x2E902Fxx` (`SC2E` sub-bank offset `xx`).
- **Bit 23 = `0` (Direct RIU register, e.g. `0x0000042C`):**
  Bypasses both `sc_base` addition and scaler sub-bank switching, accessing the RIU address directly (not subject to the `SC2E` sub-bank ISR race in Section 6).

### Hard-Blocked Dangerous Commands & Addresses
`DdcCommandPolicy` rejects the following unconditionally:
- **`0x2E902Fxx` (pre-shifted `SC2E` address):** Because bit 23 is already set, firmware double-adds `0x00102F00`, producing invalid RIU address `0x00205E00` and stalling the monitor MCU until a ~5-second AC power unplug.
- **`VCP Set (0x03)`:** Writes to non-volatile NVRAM/EEPROM (unnecessary flash wear and OSD side effects).
- **`CMD 0xCC 0x30 / 0x54` and `0xFB`:** Factory / NVRAM-adjacent opcodes outside volatile register access.
- **`SC2E_4B = 0x00`:** Blanks the backlight completely in LD-SPI mode; minimum permitted `SC2E_4B` value is `0x10`.

---

## 3. Stale-Reply Defense & Staged Write Verification

Because `CMD 0xCC 0xA8` replies (`6E 81 VAL CHK`) do not echo the requested register address, an unbound read loop can silently accept an older `6E 81` reply if a previous read did not consume offset 0 or if a GPU driver replays offset 0 after a dropped DisplayPort AUX write.

`DimmingEngine.TryReadRegBound` eliminates this via `IBufferPrimer`:
1. **`VcpBufferPrimer` (`AlwaysVcp0x10`):** Sends VCP Get `01 10` (`6E 88 02 00 10 ...`, length `0x88`) before every register read so offset 0 never holds a `6E 81` reply.
2. **`AdaptiveProbeOrPrimeBufferPrimer` (default):**
   - Hard-primes with VCP `01 10` on session start, after any transport fault, and every 64 fast reads (`MaxFastReadsBetweenHardPrimes = 64`). Any valid VCP Get (`6E 88`) also resets the counter via `NotifyVcpPrimed()`.
   - Before each `CC A8`, issues a fast (~2 ms) 8-byte probe read:
     - On real AMD DP 180Hz hardware (where reading advances the TX FIFO linearly into non-`6E 81` bytes), the probe proves offset 0 is not sitting at the read head without waiting 20+ ms per register.
     - If the probe read fails, it hard-primes with VCP `01 10` for that read without latching replay mode.
     - If the probe returns a valid `6E 81` reply (unconsumed reply or a `ReplayLastReply`-style transport), it hard-primes with VCP `01 10` **and latches `AlwaysVcp0x10`** (`Adaptive(LatchedVcp0x10)`) for the rest of the session.
3. **Adaptive reply timing:** `TryReadRegBound` uses an adaptive read delay ramp (`6 ms` attempts 0–3 -> `12 ms` attempts 4–7 -> `25 ms` attempts 8+) with `2 ms` / `8 ms` retry backoff, tuned to 180Hz DisplayPort while tolerating slower HDMI/NVIDIA links.
4. **Glitch-free verified write stages & transactional rollback:** `SetModeInternal` pre-validates every changed register against `DdcCommandPolicy` before touching hardware, paces writes by `12 ms`, and verifies each stage before advancing so invalid intermediate states never occur even if a DP AUX write drops:
   - **Entering Medium/High (4 stages):**
     1. `SC2E_4B` (if OSD-Off handoff) + `SC2E_78`/`79` (LDC Gain) + `SC2E_3E` (LDF Max/Mean weight)
     2. `RIU 0x042C bit 2 -> 1` (if OSD-Off handoff)
     3. `SC2E_4A` (Strength) + `SC2E_8C bit 6 -> 1` (Enable)
     4. `SC2E_87` & `SC2E_49 -> 0x00` (fast Temporal Filter)
   - **Entering Off or raising Temporal Filter (e.g. High -> Low, 3 stages):**
     1. `SC2E_87` & `SC2E_49 -> 0xF5` (smooth Temporal Filter)
     2. `SC2E_8C bit 6 -> 0` + `SC2E_4A -> 0x00` (no-op on High -> Low)
     3. `SC2E_4B` (if handoff) + `SC2E_78`/`79` + `SC2E_3E` + restore `RIU 0x042C bit 2 -> 0` (when returning to Off after an OSD-Off handoff)
   - On timeout, every attempted register is rolled back in **reverse stage order** within a dedicated rollback deadline, preserving live masked bits.
5. **Read-only startup warm-up (`WarmStatus`):** Silently evaluates and caches the firmware gate and masked-register preserved bits (`SC2E_8C`, `SC2E_78`, `SC2E_3E`, and `RIU 0x042C` — excluding `SC2E_79`, whose upper bits mutate during HDR/picture changes) on startup/wake with 0 writes, and clears stale `pwm_handoff` state whenever hardware confirms `State == Off` and `RIU 0x042C bit 2 == 0`.

---

## 4. DisplayPort 1.4 AUX 16-Byte Chunking (`CMD 0xCC 0x36`)

`CMD 0xCC 0x36` returns a 30-byte frame (`6E 9B` + 27-byte null-terminated string `"MST9U5_PanelCMIM236HGJ_L21\0"` + checksum `0xD7`). Over AMD ADL DisplayPort AUX, requesting `>16` bytes in a single `ADL_Display_DDCBlockAccess_Get` read silently discards bytes `0..15`. `DimmingEngine.TryReadPanelId` therefore reads **two consecutive 16-byte chunks** (`16 + 16`) and validates the full 30-byte XOR checksum.

---

## 5. Multi-Factor Firmware Gate

Live probing on Xiaomi G Pro 27i `1.0.0.7` and Redmi G Pro 27 `1.0.12` / `1.0.19` showed that VCP `0xC9` (Display Firmware Level) is left unpopulated (`0x0000`, max `0xFFFF`). Therefore, `EvaluateFirmwareGate` checks **three independent layers** before permitting any write:
1. **Panel ID (`CMD 0xCC 0x36`):** Must pass checksum and contain `MST9U5_PanelCMIM236HGJ_L21` (never skippable).
2. **Bound `SC2E` sanity:** `SC2E_48 == 0xFF` (Spatial Filter 1), `SC2E_B0 == 0xFF` (Spatial Filter 2), and `(SC2E_79 & 0x01) == 0` (LDC gain MSB) (never skippable). Note: `SC2E_79` bits 2, 5, and 7 have active runtime firmware writers for picture/HDR paths, so only bit 0 is invariant.
3. **EDID + VCP Identity Fingerprint:** Matches EDID model (`XMI27B2` or `XMIB015`) together with VCP `0xC9` (`0x0000`), `0xC8` (`0x5605`, MediaTek/MStar controller), `0xC6` (`0x45CC`), and `0xFD` (`0x0074`) against `KnownFirmware.VerifiedProfiles`. Unrecognized models/firmware default to **read-only mode** unless `allow_unknown_firmware=true` is explicitly configured.

---

## 6. MT9800 180Hz VSync ISR Bank-Race Guard (`0x0542B0`)

Live 200-status stress testing at 180Hz uncovered a ~1-in-1,400 firmware race: `ReadRegByte` (`0x0542B0`) writes sub-bank `0x2E` to `0x00102F00` (`0x0542D3`) and reads `0x00102Fxx` (`0x0542EF`) **without disabling interrupts**. If the 180Hz VSync ISR preempts that window and switches scaler sub-banks, `ReadRegByte` returns a valid checksummed reply containing offset `xx` from the wrong bank (e.g., `SC2E_4A = 0x2E` instead of `0x00`). Direct RIU reads (`0x0000042C`, bit 23 = 0) do not touch `0x00102F00` and are not affected by this sub-bank race.

`DimmingEngine` defeats this in three places:
1. **`TryReadSnapshot`:** If a 7-register snapshot decodes to `Unknown`, automatically re-reads once (0 ms overhead on normal reads).
2. **`EvaluateFirmwareGate`:** If `SC2E_48`/`B0`/`79` looks mismatched, re-reads once before aborting into read-only mode.
3. **`SetModeInternal` & `WarmStatus` (`TryReadRegConsensus`):** Confirms every masked RMW register (`8C`, `78`, `79`, `3E`, and `RIU 0x042C`) via **2 consecutive agreeing bound reads** before computing its target byte. Once preserved bits are confirmed in the session, later writes skip the extra read whenever the pre-read's preserved bits still match the cached confirmed bits (time-separated agreement with zero steady-state overhead; any dynamic change in `SC2E_79` bits 7:1 automatically re-triggers consensus).

---

## 7. App-Controlled Local Dimming Register Table

These 9 volatile registers are the only addresses permitted for writes by `DdcCommandPolicy`:

| Register | Field | Controlled Mask | Off | Low | Medium | High |
|---|---|---|---|---|---|---|
| `0x2E80004A` | LD Strength (`0x00`..`0xFF` blend) | `0xFF` | `0x00` | `0xFF` | `0xFF` | `0xFF` |
| `0x2E80008C` | LD Enable | `0x40` (bit 6) | `0` | `1` | `1` | `1` |
| `0x2E800078` | LDC Pixel Compensation Gain (lo) | `0xF0` (bits 7:4) | `0x00` | `0x80` (8) | `0xB0` (11) | `0xF0` (15) |
| `0x2E800079` | LDC Pixel Compensation Gain (hi) | `0x01` (bit 0) | `0` | `0` | `0` | `0` |
| `0x2E80003E` | LDF Max/Mean Weight (`REG_PARAM2`) | `0x0F` (bits 3:0) | `0x00` | `0x01` | `0x06` | `0x08` |
| `0x2E800087` | Temporal Filter Up (`REG_FLOOR1`) | `0xFF` | `0xF5` | `0xF5` | `0x00` | `0x00` |
| `0x2E800049` | Temporal Filter Down (`REG_FLOOR2`) | `0xFF` | `0xF5` | `0xF5` | `0x00` | `0x00` |
| `0x2E80004B` | LD Global Brightness (`0x10..0xFF`) | `0xFF` | — | LUT(`VCP 0x10`) / `0xFF` (HDR) | LUT(`VCP 0x10`) / `0xFF` (HDR) | LUT(`VCP 0x10`) / `0xFF` (HDR) |
| `0x0000042C` | Backlight Mode GPIO (direct RIU) | `0x04` (bit 2) | `0` (if entered from OSD-Off) | `1` (LD-SPI) | `1` (LD-SPI) | `1` (LD-SPI) |

*Historical naming note:* `SC2E_87` and `SC2E_49` were originally nicknamed `LD Floor 1 / 2` (identifiers `REG_FLOOR1` / `REG_FLOOR2` remain in source code for continuity), and `SC2E_3E` was nicknamed `LD Param2` (`REG_PARAM2`). Firmware pipeline analysis proves `SC2E_87`/`49` are **Temporal Filter Up / Down** fade strengths and `SC2E_3E` bits `3:0` are the **LDF Max-vs-Mean alpha weight**. Firmware's internal `SetLocalDimming()` enum is non-linear (`0 = Off`, `2 = Low`, `1 = Medium`, `3 = High`), which is why `Low` keeps Temporal Filter Up/Down at `0xF5` (slower/smoother transitions) while `Medium` and `High` set them to `0x00` (fast response).

### OSD-Off Backlight Handoff (`RIU 0x042C` + `SC2E_4B` Brightness LUT)
The monitor uses two physical backlight drive modes selected by **`RIU 0x042C` bit 2 (`0x04`)**:
- **`bit 2 = 0` (Global PWM):** Used when monitor OSD Local Dimming is **Off**. Brightness is driven by global PWM duty cycle; `SC2E_4B` is ignored.
- **`bit 2 = 1` (LD-SPI Zone Mode):** Used when monitor OSD Local Dimming is **Low / Medium / High**. All 1,152 Mini-LED zones are driven over SPI, and overall backlight brightness is scaled by **`SC2E_4B` (`0x10..0xFF`)**.

When OSD Local Dimming is **Off** (`0x042C bit 2 = 0`):
- Before flipping `0x042C bit 2 -> 1`, the app syncs `SC2E_4B` to **`0xFF` (100% peak luminance) in HDR**, or maps `VCP 0x10` brightness (`0..100`) in SDR through the monitor firmware's exact **11-point lookup table** (linearly interpolated between 10% steps):
  ```text
  OSD Brightness (%):   0     10    20    30    40    50    60    70    80    90    100
  SC2E_4B (Hex):       0x10  0x1F  0x2E  0x48  0x60  0x7A  0x94  0xAE  0xC8  0xE2  0xFF
  ```
- When returning to `Off`, `0x042C bit 2` is restored back to `0` so the OSD brightness slider continues controlling Global PWM normally.
- **HDR exit firmware quirk:** If OSD Local Dimming is Off, entering HDR causes monitor firmware to set `0x042C bit 2 = 1` and `SC2E_4B = 0xFF`, and exiting back to SDR can leave `0x042C bit 2` stuck at `1` (blasting 100% SDR brightness until `bit 2 -> 0` is restored).
- **Recommended OSD setup:** Keep monitor OSD Local Dimming set to **High** so `0x042C bit 2` stays `1` permanently and the monitor's own OSD slider updates `SC2E_4B` natively in real time (neither `SC2E_4B` nor `0x042C` is touched by the app).

---

## 8. `MT9800` VSync Local Dimming Pipeline & Additional `SC2E` Registers (Reference)

Every VSync, the `MT9800` runs the 1,152-zone (`48 × 24`) software + hardware local dimming pipeline (`MDrv_LD_Main`) in the following order. The extra registers below are **never written by this app** (rejected by `DdcCommandPolicy`) and are documented purely as hardware reference for forks or independent tools:

### Pipeline Order & Verified Formulas
1. **Zone Grid Geometry (`SC2E_82`, `SC2E_83`):**
   - `SC2E_82` (`0x2E800082`, factory `0x30` = `48` columns) × `SC2E_83` (`0x2E800083`, factory `0x18` = `24` rows) = **1,152 zones**. Do not alter.
2. **LDF Zone Statistics & Max/Mean Blend (`SC2E_3E` bits `3:0`):**
   - Computes each zone's average (`DC`) and peak (`Max`) luma, clamping `DC <= Max`, then blends using `alpha = SC2E_3E & 0x0F` (range `0..8`):
     ```text
     zone = ((8 - alpha) * DC + alpha * Max + 4) >> 3
     ```
   - `0` (`Off`) = 100% Mean; `1` (`Low`) = 87.5% Mean + 12.5% Max (minimal halo); `6` (`Medium`) = 25% Mean + 75% Max; `8` (`High`) = 100% Max (peak-driven HDR highlights while black zones remain `0`).
3. **5-Tap Spatial Filter (`SC2E_48`, `SC2E_B0`, `SC2E_B1`, `SC2E_84`, `SC2E_85`):**
   - Controls backlight halo spreading across neighboring zones (`0xFF` factory default for all 5).
4. **Temporal Filter (`SC2E_87`, `SC2E_49`, `SC2E_AE`, `SC2E_AF`, `SC2E_52`):**
   - Smooths frame-to-frame zone transitions using Up/Down strengths (`SC2E_87` / `SC2E_49`), low/high scene-change thresholds (`SC2E_AE` / `SC2E_AF`), and secondary strength (`SC2E_52`). Dynamic scene-change stepping is gated by `SC2E_ED` bit 1 (`0x02`).
5. **Local Dimming Strength Blend (`SC2E_4A`) & Per-Zone Minimum Luminance Clamp (`SC2E_86`):**
   - Runs across all `48 × 24 = 1,152` normalized 16-bit zones (`0x0000..0xFF00`):
     ```text
     strength  = (SC2E_4A > 0x80) ? (SC2E_4A + 1) : SC2E_4A       // 0..256 (0x80 = exact 50%, 0xFF = 256)
     min_clamp = SC2E_86 << 8                                      // 0x0000..0xFF00
     v         = (zone[i] * strength + (256 - strength) * 0xFF00 + 0x80) >> 8
     zone[i]   = max(v, min_clamp)
     ```
   - **`SC2E_86` (`0x2E800086`, factory `0x00`)** sets a hard per-zone minimum luminance floor independently of global brightness (`SC2E_4B`) while leaving peak `0xFF00` untouched. Firmware writes it once at panel init and does not overwrite it per frame. Each step is `1/255` (~0.39%) of current peak; non-zero values (e.g. `0x01`–`0x05`) smooth the abrupt off-to-on transition in dark scenes at the tradeoff of lifting *all* zones (including pure black and letterbox bars) to faint grey.
   - **`SC2E_4A` (`0x2E80004A`, stock `0x00` or `0xFF`)** also supports intermediate values (`0x01..0xFE`) to blend partially toward full-bright `0xFF00` without disabling local dimming.
6. **Post-Clamp Backlight Curve & Output Flags (`SC2E_ED`):**
   - Controls optional post-clamp software curve/edge stages (`SC2E_ED` bit 3 = `0x08`) and dynamic temporal-filter stepping (`bit 1 = 0x02`).
7. **Global Brightness (`SC2E_4B`) & Hardware Pixel Compensation (`SC2E_78` / `SC2E_79`):**
   - `SC2E_4B` (`0x10..0xFF`) scales overall LD-SPI backlight luminance.
   - 5-bit hardware LDC compensation gain `((SC2E_79 & 0x01) << 4) | (SC2E_78 >> 4)` (range `0..31`; stock uses `0`, `8`, `11`, `15`) boosts pixel RGB to compensate for dimmed backlight zones and preserve shadow/midtone detail.

### Additional Unmodified `SC2E` Register Summary
| Register | Field | Factory Default (`1.0.0.7`) | Notes |
|---|---|---|---|
| `0x2E800082` | Zone Columns (`u8LEDNumW`) | `0x30` (`48`) | Panel geometry — read-only reference; do not alter. |
| `0x2E800083` | Zone Rows (`u8LEDNumH`) | `0x18` (`24`) | Panel geometry — read-only reference; do not alter. |
| `0x2E800086` | Per-Zone Min Luminance Clamp (`u8SWMinClampValue`) | `0x00` | Written once at init; read every VSync. `zone[i] = max(v, SC2E_86 << 8)`, independent of `SC2E_4B`. |
| `0x2E800048`, `B0`, `B1`, `84`, `85` | Spatial Filter Strengths 1–5 (`SFStrength1..5`) | `0xFF` each | Halo spreading across adjacent zones. `48` and `B0` also serve as firmware-gate sanity checks. |
| `0x2E8000AE` | Temporal Filter Low Threshold (`TFLowTh`) | `0x14` | Scene-change lower threshold paired with `SC2E_87`/`49`. |
| `0x2E8000AF` | Temporal Filter High Threshold (`TFHighTh`) | `0x36` | Scene-change upper threshold paired with `SC2E_87`/`49`. |
| `0x2E800052` | Temporal Filter Secondary Strength (`TFStrength2`) | `0x00` | Secondary temporal filter weight. |
| `0x2E8000ED` | Software LD Flags | `0x0C` | Bit 1 (`0x02`): dynamic temporal-filter stepping; Bit 3 (`0x08`): post-clamp backlight curve/pass. |
| `0x2E800088` | Software LD Control Flags | — | Bit 0 (`0x01`): SW LD enable; Bit 3 (`0x08`): demo split-screen mode. Always use masked RMW if read/inspected. |

### Safety Rules for Independent Experimentation
- **Always preserve unrelated bits** via masked read-modify-write on `SC2E_8C` (only bit 6), `SC2E_78` (only bits 7:4), `SC2E_79` (only bit 0 — bits 2, 5, 7 mutate live in HDR/picture modes), `SC2E_3E` (only bits 3:0), `SC2E_88`, `SC2E_ED`, and `RIU 0x042C` (only bit 2).
- **Never write `0x2E902Fxx`** (always use `0x2E8000xx`) and **never write `SC2E_4B = 0x00`** (minimum safe value `0x10`).
- **Volatile recovery:** Every `SC2E` register and `RIU 0x042C` is volatile; unplugging AC power for ~5 seconds restores 100% factory state.
