"""Simulated Xiaomi G Pro 27i / Redmi G Pro 27 monitor for unit tests.

Faithfully mirrors tests/FakeMonitor.cs including both stale-reply modes
(PointerNotReset and ReplayLastReply), silent write drops, read failures,
DP AUX 16-byte burst truncation, one-shot VSync ISR bank-race glitches,
forced register write failures, permanent hangs, and independent hardware allowlist checks.
"""

from __future__ import annotations

import random
from enum import Enum
from typing import Callable, Dict, Optional

from xiaomi_dimming.backend import DimmingEngine
from xiaomi_dimming.protocol import DdcCommandPolicy, DdcFrames, DimmingState, KnownFirmware


class FakeStaleMode(Enum):
    POINTER_NOT_RESET = "PointerNotReset"
    REPLAY_LAST_REPLY = "ReplayLastReply"


class FakeMonitor:
    def __init__(self, seed: int = 1337) -> None:
        self._rng = random.Random(seed)
        self.edid_model: str = "XMI27B2"

        self.regs: Dict[int, int] = {
            DdcCommandPolicy.REG_STRENGTH:        0x00,
            DdcCommandPolicy.REG_GLOBAL_STRENGTH: 0xFF,
            DdcCommandPolicy.REG_ENABLE:          0x00,
            DdcCommandPolicy.REG_GAIN_LO:         0x03,  # Preserved low nibble 0x03
            DdcCommandPolicy.REG_GAIN_HI:         0x24,  # Preserved upper bits 0x24
            DdcCommandPolicy.REG_PARAM2:          0x80,  # Preserved high nibble 0x80
            DdcCommandPolicy.REG_FLOOR1:          0xF5,
            DdcCommandPolicy.REG_FLOOR2:          0xF5,
            DdcCommandPolicy.REG_BL_MODE_GPIO:    0xF5,  # Default OSD-ON LD-SPI mode (bit 2 = 1)
            DdcCommandPolicy.REG_SIG_48:          0xFF,
            DdcCommandPolicy.REG_SIG_B0:          0xFF,
        }

        tail = bytes((
            0xE6, 0xD2, 0xD0, 0xA4, 0x0A, 0xF9, 0xAB, 0x2F,
            0x63, 0x23, 0x6E, 0xA3, 0x4E, 0x58, 0xEF, 0xD2,
            0x78, 0x6D, 0x3B, 0xDE, 0xFD, 0x7E, 0x4D, 0xAA,
            0xB6, 0x0C, 0x59, 0x4F, 0x74, 0x3C, 0xF8, 0xDA,
        ))
        self.tx_buf = bytearray(tail * 5)  # 160 bytes

        self.stale_mode = FakeStaleMode.POINTER_NOT_RESET
        self.write_drop_rate = 0.0
        self.read_fail_rate = 0.0
        self.hang_after_n_ops = -1
        self.hang_after_reg_write_count = -1
        self.force_write_fail_address = 0
        self.simulate_dp_aux_16byte_bug = False

        self.one_shot_read_glitch_addr = 0
        self.one_shot_read_glitch_val = 0
        self.on_reg_written: Optional[Callable[[int, int], None]] = None

        self.panel_id_string = KnownFirmware.EXPECTED_PANEL_SUBSTRING
        self.vcp_brightness = 100
        self.vcp_c9 = 0x0000
        self.vcp_c8 = 0x5605
        self.vcp_c6 = 0x45CC
        self.vcp_fd = 0x0074
        self.vcp_df = 0x0201

        self.total_ops = 0
        self.write_commands_delivered = 0
        self.reg_write_attempts = 0
        self.reg_writes_applied = 0

        self._tx_ptr = 0
        self._last_reply_len = 0
        self._last_write_dropped = False

    @property
    def gpu_vendor(self) -> str:
        return "FakeGPU"

    @property
    def connector(self) -> str:
        return "FakeDP"

    def set_mode_registers_directly(self, state: DimmingState) -> None:
        if state == DimmingState.OFF:
            self.regs[DdcCommandPolicy.REG_STRENGTH] = 0x00
            self.regs[DdcCommandPolicy.REG_ENABLE] = self.regs[DdcCommandPolicy.REG_ENABLE] & 0xBF
            self.regs[DdcCommandPolicy.REG_GAIN_LO] = (self.regs[DdcCommandPolicy.REG_GAIN_LO] & 0x0F) | 0x00
            self.regs[DdcCommandPolicy.REG_GAIN_HI] = self.regs[DdcCommandPolicy.REG_GAIN_HI] & 0xFE
            self.regs[DdcCommandPolicy.REG_PARAM2] = (self.regs[DdcCommandPolicy.REG_PARAM2] & 0xF0) | 0x00
            self.regs[DdcCommandPolicy.REG_FLOOR1] = 0xF5
            self.regs[DdcCommandPolicy.REG_FLOOR2] = 0xF5
        elif state == DimmingState.LOW:
            self.regs[DdcCommandPolicy.REG_STRENGTH] = 0xFF
            self.regs[DdcCommandPolicy.REG_ENABLE] = self.regs[DdcCommandPolicy.REG_ENABLE] | 0x40
            self.regs[DdcCommandPolicy.REG_GAIN_LO] = (self.regs[DdcCommandPolicy.REG_GAIN_LO] & 0x0F) | 0x80
            self.regs[DdcCommandPolicy.REG_GAIN_HI] = self.regs[DdcCommandPolicy.REG_GAIN_HI] & 0xFE
            self.regs[DdcCommandPolicy.REG_PARAM2] = (self.regs[DdcCommandPolicy.REG_PARAM2] & 0xF0) | 0x01
            self.regs[DdcCommandPolicy.REG_FLOOR1] = 0xF5
            self.regs[DdcCommandPolicy.REG_FLOOR2] = 0xF5
        elif state == DimmingState.MEDIUM:
            self.regs[DdcCommandPolicy.REG_STRENGTH] = 0xFF
            self.regs[DdcCommandPolicy.REG_ENABLE] = self.regs[DdcCommandPolicy.REG_ENABLE] | 0x40
            self.regs[DdcCommandPolicy.REG_GAIN_LO] = (self.regs[DdcCommandPolicy.REG_GAIN_LO] & 0x0F) | 0xB0
            self.regs[DdcCommandPolicy.REG_GAIN_HI] = self.regs[DdcCommandPolicy.REG_GAIN_HI] & 0xFE
            self.regs[DdcCommandPolicy.REG_PARAM2] = (self.regs[DdcCommandPolicy.REG_PARAM2] & 0xF0) | 0x06
            self.regs[DdcCommandPolicy.REG_FLOOR1] = 0x00
            self.regs[DdcCommandPolicy.REG_FLOOR2] = 0x00
        elif state == DimmingState.HIGH:
            self.regs[DdcCommandPolicy.REG_STRENGTH] = 0xFF
            self.regs[DdcCommandPolicy.REG_ENABLE] = self.regs[DdcCommandPolicy.REG_ENABLE] | 0x40
            self.regs[DdcCommandPolicy.REG_GAIN_LO] = (self.regs[DdcCommandPolicy.REG_GAIN_LO] & 0x0F) | 0xF0
            self.regs[DdcCommandPolicy.REG_GAIN_HI] = self.regs[DdcCommandPolicy.REG_GAIN_HI] & 0xFE
            self.regs[DdcCommandPolicy.REG_PARAM2] = (self.regs[DdcCommandPolicy.REG_PARAM2] & 0xF0) | 0x08
            self.regs[DdcCommandPolicy.REG_FLOOR1] = 0x00
            self.regs[DdcCommandPolicy.REG_FLOOR2] = 0x00

    def get_exact_hardware_state(self) -> DimmingState:
        return DimmingEngine.decode_state(
            self.regs[DdcCommandPolicy.REG_STRENGTH],
            self.regs[DdcCommandPolicy.REG_ENABLE],
            self.regs[DdcCommandPolicy.REG_GAIN_LO],
            self.regs[DdcCommandPolicy.REG_GAIN_HI],
            self.regs[DdcCommandPolicy.REG_PARAM2],
            self.regs[DdcCommandPolicy.REG_FLOOR1],
            self.regs[DdcCommandPolicy.REG_FLOOR2],
        )

    @staticmethod
    def _read_u32_be(b: bytes, offset: int) -> int:
        return (
            (b[offset] << 24)
            | (b[offset + 1] << 16)
            | (b[offset + 2] << 8)
            | b[offset + 3]
        )

    def _enforce_hardware_allowlist(self, payload: bytes) -> None:
        if not payload or len(payload) < 2:
            raise AssertionError("FakeMonitor received empty/short payload!")

        op = payload[0]
        if op == 0x01:
            v = payload[1]
            if len(payload) != 2 or v not in (0x10, 0xC6, 0xC8, 0xC9, 0xDF, 0xFD):
                raise AssertionError(f"FakeMonitor received forbidden VCP Get: 0x{v:02X}")
            return

        if op == 0xCC:
            sub = payload[1]
            if sub == 0x36 and len(payload) == 2:
                return
            if sub == 0xA8 and len(payload) == 6:
                addr = self._read_u32_be(payload, 2)
                if (addr & 0xFFFF0000) == 0x2E900000:
                    raise AssertionError("FATAL: FakeMonitor received pre-shifted 0x2E902Fxx MCU-stall address!")
                if not DdcCommandPolicy.is_allowed_read_address(addr):
                    raise AssertionError(f"FakeMonitor received disallowed read addr: 0x{addr:08X}")
                return
            if sub == 0xA7 and len(payload) == 7:
                addr = self._read_u32_be(payload, 2)
                if (addr & 0xFFFF0000) == 0x2E900000:
                    raise AssertionError("FATAL: FakeMonitor received pre-shifted 0x2E902Fxx write address!")
                if not DdcCommandPolicy.is_allowed_write_address(addr):
                    raise AssertionError(f"FakeMonitor received disallowed write addr: 0x{addr:08X}")
                pre = self.regs[addr]
                DdcCommandPolicy.check_write(addr, payload[6], pre)
                return

        raise AssertionError(f"FakeMonitor received FORBIDDEN command opcode 0x{op:02X}")

    def _load_tx_reply(self, reply: bytes) -> None:
        self.tx_buf[: len(reply)] = reply
        self._last_reply_len = len(reply)
        self._tx_ptr = 0

    def write_ddc_payload(self, payload: bytes) -> bool:
        self._enforce_hardware_allowlist(payload)
        self.total_ops += 1

        if self.hang_after_n_ops >= 0 and self.total_ops > self.hang_after_n_ops:
            return False
        if self.hang_after_reg_write_count >= 0 and self.reg_writes_applied >= self.hang_after_reg_write_count:
            return False

        if payload[0] == 0xCC and payload[1] == 0xA7:
            self.reg_write_attempts += 1
            waddr = self._read_u32_be(payload, 2)
            if self.force_write_fail_address != 0 and waddr == self.force_write_fail_address:
                self._last_write_dropped = True
                return False

        if self.write_drop_rate > 0.0 and self._rng.random() < self.write_drop_rate:
            self._last_write_dropped = True
            return True

        self._last_write_dropped = False
        self.write_commands_delivered += 1

        op = payload[0]
        if op == 0x01:
            vcp = payload[1]
            max_v, cur_v = 0xFFFF, 0
            if vcp == 0x10:
                max_v, cur_v = 100, self.vcp_brightness
            elif vcp == 0xC9:
                max_v, cur_v = 0xFFFF, self.vcp_c9
            elif vcp == 0xC8:
                max_v, cur_v = 0x0000, self.vcp_c8
            elif vcp == 0xC6:
                max_v, cur_v = 0xFFFF, self.vcp_c6
            elif vcp == 0xFD:
                max_v, cur_v = 0xFFFF, self.vcp_fd
            elif vcp == 0xDF:
                max_v, cur_v = 0x00FF, self.vcp_df

            reply = bytearray(11)
            reply[0] = 0x6E
            reply[1] = 0x88
            reply[2] = 0x02
            reply[3] = 0x00
            reply[4] = vcp
            reply[5] = 0x00 if vcp == 0x10 else 0x01
            reply[6] = (max_v >> 8) & 0xFF
            reply[7] = max_v & 0xFF
            reply[8] = (cur_v >> 8) & 0xFF
            reply[9] = cur_v & 0xFF
            reply[10] = DdcFrames.compute_reply_checksum(bytes(reply), 8)
            self._load_tx_reply(bytes(reply))
            return True

        if op == 0xCC and payload[1] == 0x36:
            ascii_bytes = self.panel_id_string.encode("ascii")
            dlen = len(ascii_bytes) + 1  # include NUL terminator
            reply = bytearray(dlen + 3)
            reply[0] = 0x6E
            reply[1] = 0x80 | dlen
            reply[2 : 2 + len(ascii_bytes)] = ascii_bytes
            reply[2 + len(ascii_bytes)] = 0x00
            reply[dlen + 2] = DdcFrames.compute_reply_checksum(bytes(reply), dlen)
            self._load_tx_reply(bytes(reply))
            return True

        if op == 0xCC and payload[1] == 0xA8:
            addr = self._read_u32_be(payload, 2)
            val = self.regs[addr]
            if self.one_shot_read_glitch_addr != 0 and addr == self.one_shot_read_glitch_addr:
                val = self.one_shot_read_glitch_val
                self.one_shot_read_glitch_addr = 0
            reply = bytearray(4)
            reply[0] = 0x6E
            reply[1] = 0x81
            reply[2] = val
            reply[3] = DdcFrames.compute_reply_checksum(bytes(reply), 1)
            self._load_tx_reply(bytes(reply))
            return True

        if op == 0xCC and payload[1] == 0xA7:
            addr = self._read_u32_be(payload, 2)
            self.regs[addr] = payload[6]
            self.reg_writes_applied += 1
            if self.on_reg_written is not None:
                self.on_reg_written(addr, payload[6])
            return True

        return True

    def read_ddc_raw(self, length: int) -> Optional[bytes]:
        self.total_ops += 1
        if self.hang_after_n_ops >= 0 and self.total_ops > self.hang_after_n_ops:
            return None
        if self.hang_after_reg_write_count >= 0 and self.reg_writes_applied >= self.hang_after_reg_write_count:
            return None

        if self.read_fail_rate > 0.0 and self._rng.random() < self.read_fail_rate:
            return None

        if self.simulate_dp_aux_16byte_bug and length > 16:
            start = min(16, len(self.tx_buf) - length)
            self._tx_ptr = start + length
            return bytes(self.tx_buf[start : start + length])

        if self.stale_mode == FakeStaleMode.REPLAY_LAST_REPLY and (
            self._last_write_dropped or self._tx_ptr >= self._last_reply_len
        ):
            copy_len = min(length, len(self.tx_buf))
            out = bytearray(length)
            out[:copy_len] = self.tx_buf[:copy_len]
            return bytes(out)

        out = bytearray(length)
        for i in range(length):
            idx = self._tx_ptr + i
            out[i] = self.tx_buf[idx] if idx < len(self.tx_buf) else 0xAA
        self._tx_ptr += length
        return bytes(out)

    def close(self) -> None:
        pass
