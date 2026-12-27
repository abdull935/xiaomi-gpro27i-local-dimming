"""Protocol definitions, DDC/CI framing, non-bypassable command policy, primers, and firmware profiles.

Matches the exact v1.2.3 protocol and safety model from src/Protocol.cs.
Zero external dependencies (Python 3 standard library only).
"""

from __future__ import annotations

import time
from dataclasses import dataclass
from enum import Enum
from typing import Callable, Optional, Protocol, Sequence, Tuple


class DimmingState(Enum):
    UNKNOWN = "Unknown"
    OFF = "Off"
    LOW = "Low"
    MEDIUM = "Medium"
    HIGH = "High"


@dataclass(frozen=True)
class DimmingSnapshot:
    state: DimmingState
    gpu_vendor: str
    connector: str
    r4a: int
    r8c: int
    r78: int
    r79: int
    r3e: int
    r87: int
    r49: int
    has_backlight_info: bool = False
    bl_mode_gpio: int = 0      # RIU 0x0000042C (bit 2: 0=Global PWM / OSD LD Off, 1=LD SPI)
    global_strength: int = 0   # SC2E_4B (0x2E80004B, LD backlight brightness 0x10..0xFF)

    def with_backlight_info(self, bl_mode_gpio: int, global_strength: int) -> "DimmingSnapshot":
        return DimmingSnapshot(
            state=self.state,
            gpu_vendor=self.gpu_vendor,
            connector=self.connector,
            r4a=self.r4a,
            r8c=self.r8c,
            r78=self.r78,
            r79=self.r79,
            r3e=self.r3e,
            r87=self.r87,
            r49=self.r49,
            has_backlight_info=True,
            bl_mode_gpio=bl_mode_gpio & 0xFF,
            global_strength=global_strength & 0xFF,
        )

    def format_registers(self) -> str:
        return (
            f"4A={self.r4a:02X} 8C={self.r8c:02X} 78={self.r78:02X} "
            f"79={self.r79:02X} 3E={self.r3e:02X} 87={self.r87:02X} 49={self.r49:02X}"
        )


# =========================================================================
# Typed Exceptions
# =========================================================================

class MonitorNotFoundException(Exception):
    pass


class FirmwareNotVerifiedException(Exception):
    def __init__(self, message: str, gate_result: Optional["FirmwareGateResult"] = None) -> None:
        super().__init__(message)
        self.gate_result = gate_result


class PolicyViolationException(Exception):
    pass


class DdcTimeoutException(Exception):
    pass


class DdcProtocolException(Exception):
    pass


class PartialStateException(Exception):
    def __init__(self, message: str, measured_snapshot: Optional[DimmingSnapshot] = None) -> None:
        super().__init__(message)
        self.measured_snapshot = measured_snapshot


# =========================================================================
# Shared Deadline & Telemetry
# =========================================================================

class Deadline:
    def __init__(self, milliseconds: int) -> None:
        if milliseconds < 0:
            milliseconds = 0
        self._limit_ms = milliseconds
        self._start_ns = time.monotonic_ns()

    @property
    def elapsed_ms(self) -> int:
        return (time.monotonic_ns() - self._start_ns) // 1_000_000

    @property
    def expired(self) -> bool:
        return self.elapsed_ms >= self._limit_ms

    @property
    def remaining_ms(self) -> int:
        rem = self._limit_ms - self.elapsed_ms
        return int(rem) if rem > 0 else 0


@dataclass
class OpStats:
    prime_calls: int = 0
    prime_retries: int = 0
    fast_probes: int = 0
    read_retries: int = 0
    write_retries: int = 0
    elapsed_ms: int = 0


# =========================================================================
# Session Interface
# =========================================================================

class IDdcSession(Protocol):
    @property
    def gpu_vendor(self) -> str: ...
    @property
    def connector(self) -> str: ...
    @property
    def edid_model(self) -> str: ...
    def write_ddc_payload(self, payload: bytes) -> bool: ...
    def read_ddc_raw(self, length: int) -> Optional[bytes]: ...
    def close(self) -> None: ...


# =========================================================================
# Pure DDC/CI Frame Builder & Validator (No I/O)
# =========================================================================

class DdcFrames:
    DDC_I2C_ADDR_7BIT = 0x37
    DDC_WRITE_ADDR = 0x6E
    DDC_READ_ADDR = 0x6F
    DDC_HOST_SRC = 0x51
    DDC_MON_VSRC = 0x50

    @staticmethod
    def build_write_frame(payload: bytes) -> bytes:
        """Builds a complete DDC/CI write frame:
        [0x6E, 0x51, 0x80|len, payload..., xor_chk]

        Note: Linux /dev/i2c-* ioctl sends the 0x6E address byte on the wire
        automatically for 7-bit slave 0x37, so the I2C write buffer is frame[1:].
        """
        if not payload or len(payload) > 127:
            raise ValueError("Invalid DDC/CI payload length.")

        pkt = bytearray(len(payload) + 4)
        pkt[0] = DdcFrames.DDC_WRITE_ADDR
        pkt[1] = DdcFrames.DDC_HOST_SRC
        pkt[2] = 0x80 | len(payload)
        pkt[3 : 3 + len(payload)] = payload
        chk = 0
        for b in pkt[:-1]:
            chk ^= b
        pkt[-1] = chk
        return bytes(pkt)

    @staticmethod
    def build_reg_read_payload(addr: int) -> bytes:
        return bytes((
            0xCC,
            0xA8,
            (addr >> 24) & 0xFF,
            (addr >> 16) & 0xFF,
            (addr >> 8) & 0xFF,
            addr & 0xFF,
        ))

    @staticmethod
    def build_reg_write_payload(addr: int, val: int) -> bytes:
        return bytes((
            0xCC,
            0xA7,
            (addr >> 24) & 0xFF,
            (addr >> 16) & 0xFF,
            (addr >> 8) & 0xFF,
            addr & 0xFF,
            val & 0xFF,
        ))

    @staticmethod
    def build_vcp_get_payload(vcp_code: int) -> bytes:
        return bytes((0x01, vcp_code & 0xFF))

    @staticmethod
    def build_panel_id_payload() -> bytes:
        return bytes((0xCC, 0x36))

    @staticmethod
    def compute_reply_checksum(frame: bytes, data_len: int) -> int:
        """Computes DDC/CI reply XOR checksum with implicit VESA virtual host address 0x50:
        chk = 0x50 ^ frame[0] ^ frame[1] ^ ... ^ frame[data_len + 1].
        """
        chk = DdcFrames.DDC_MON_VSRC
        count = data_len + 2
        for i in range(count):
            chk ^= frame[i]
        return chk

    @staticmethod
    def is_valid_reg_reply(frame: Optional[bytes]) -> bool:
        if frame is None or len(frame) < 4:
            return False
        if frame[0] != DdcFrames.DDC_WRITE_ADDR or frame[1] != 0x81:
            return False
        return frame[3] == DdcFrames.compute_reply_checksum(frame, 1)

    @staticmethod
    def parse_vcp_reply(frame: Optional[bytes], expected_vcp_code: int) -> Tuple[bool, int, int]:
        if frame is None or len(frame) < 11:
            return (False, 0, 0)
        if frame[0] != DdcFrames.DDC_WRITE_ADDR or frame[1] != 0x88:
            return (False, 0, 0)
        if frame[2] != 0x02 or frame[3] != 0x00 or frame[4] != (expected_vcp_code & 0xFF):
            return (False, 0, 0)
        if frame[10] != DdcFrames.compute_reply_checksum(frame, 8):
            return (False, 0, 0)
        max_val = (frame[6] << 8) | frame[7]
        cur_val = (frame[8] << 8) | frame[9]
        return (True, max_val, cur_val)

    @staticmethod
    def is_valid_vcp_reply(frame: Optional[bytes], expected_vcp_code: int) -> bool:
        ok, _, _ = DdcFrames.parse_vcp_reply(frame, expected_vcp_code)
        return ok

    @staticmethod
    def is_checksum_valid_ddc_reply(frame: Optional[bytes]) -> bool:
        if frame is None or len(frame) < 4:
            return False
        if frame[0] != DdcFrames.DDC_WRITE_ADDR or (frame[1] & 0x80) == 0:
            return False
        dlen = frame[1] & 0x7F
        if dlen <= 0 or dlen + 3 > len(frame):
            return False
        return frame[dlen + 2] == DdcFrames.compute_reply_checksum(frame, dlen)

    @staticmethod
    def format_hex(buf: Optional[bytes], count: Optional[int] = None) -> str:
        if not buf:
            return ""
        n = len(buf) if count is None else min(count, len(buf))
        if n <= 0:
            return ""
        return " ".join(f"{b:02X}" for b in buf[:n])

    @staticmethod
    def try_parse_panel_id_reply(frame: Optional[bytes]) -> Tuple[bool, Optional[str]]:
        if frame is None or len(frame) < 4:
            return (False, None)
        if frame[0] != DdcFrames.DDC_WRITE_ADDR:
            return (False, None)
        if (frame[1] & 0x80) == 0:
            return (False, None)
        dlen = frame[1] & 0x7F
        if dlen <= 0 or dlen + 3 > len(frame):
            return (False, None)
        if frame[dlen + 2] != DdcFrames.compute_reply_checksum(frame, dlen):
            return (False, None)

        str_len = dlen
        while str_len > 0 and frame[2 + str_len - 1] == 0x00:
            str_len -= 1
        if str_len <= 0:
            return (False, None)

        for i in range(str_len):
            b = frame[2 + i]
            if b < 0x20 or b > 0x7E:
                return (False, None)

        return (True, frame[2 : 2 + str_len].decode("ascii"))


# =========================================================================
# Non-Bypassable Command & Write Allowlist Policy
# =========================================================================

class DdcCommandPolicy:
    # Window-relative SC2E scaler register addresses (firmware adds sc_base 0x00102F00)
    REG_STRENGTH        = 0x2E80004A  # 0x00 = Off, 0xFF = Low/Med/High
    REG_GLOBAL_STRENGTH = 0x2E80004B  # LD backlight brightness (0x10..0xFF, 0x00..0x0F forbidden)
    REG_ENABLE          = 0x2E80008C  # bit 6 (0x40): 0 = Off, 1 = On
    REG_GAIN_LO         = 0x2E800078  # bits 7:4: 0=Off, 8=Low, 11=Med, 15=High
    REG_GAIN_HI         = 0x2E800079  # bit 0: 0
    REG_PARAM2          = 0x2E80003E  # bits 3:0: 0=Off, 1=Low, 6=Med, 8=High
    REG_FLOOR1          = 0x2E800087  # 0xF5 = Off/Low, 0x00 = Med/High
    REG_FLOOR2          = 0x2E800049  # 0xF5 = Off/Low, 0x00 = Med/High

    # Direct volatile RIU backlight-mode GPIO output (bit 23 = 0 bypasses sc_base addition)
    # bit 2 (0x04): 0 = Global PWM (OSD Local Dimming Off), 1 = Local Dimming SPI zone mode
    REG_BL_MODE_GPIO    = 0x0000042C

    # Read-only signature registers
    REG_SIG_48          = 0x2E800048
    REG_SIG_B0          = 0x2E8000B0

    ALLOWED_VCP_GET_CODES = frozenset((0x10, 0xC6, 0xC8, 0xC9, 0xDF, 0xFD))

    ALLOWED_READ_ADDRS = frozenset((
        REG_STRENGTH,
        REG_GLOBAL_STRENGTH,
        REG_ENABLE,
        REG_GAIN_LO,
        REG_GAIN_HI,
        REG_PARAM2,
        REG_FLOOR1,
        REG_FLOOR2,
        REG_BL_MODE_GPIO,
        REG_SIG_48,
        REG_SIG_B0,
    ))

    ALLOWED_WRITE_ADDRS = frozenset((
        REG_STRENGTH,
        REG_GLOBAL_STRENGTH,
        REG_ENABLE,
        REG_GAIN_LO,
        REG_GAIN_HI,
        REG_PARAM2,
        REG_FLOOR1,
        REG_FLOOR2,
        REG_BL_MODE_GPIO,
    ))

    # Exact 11-entry firmware Global Strength LUT (0%..100% in 10% steps) from firmware 1.0.0.7
    LD_GLOBAL_STRENGTH_LUT: Tuple[int, ...] = (
        0x10, 0x1F, 0x2E, 0x48, 0x60, 0x7A, 0x94, 0xAE, 0xC8, 0xE2, 0xFF
    )

    @classmethod
    def compute_ld_global_strength(cls, brightness_0_to_100: int) -> int:
        """Maps VCP 0x10 brightness (0..100) to SC2E_4B [Global Strength] (0x10..0xFF)
        using the monitor firmware's exact 11-point lookup table with linear interpolation.
        """
        if brightness_0_to_100 <= 0:
            return cls.LD_GLOBAL_STRENGTH_LUT[0]
        if brightness_0_to_100 >= 100:
            return cls.LD_GLOBAL_STRENGTH_LUT[10]

        idx = brightness_0_to_100 // 10
        rem = brightness_0_to_100 % 10
        lo = cls.LD_GLOBAL_STRENGTH_LUT[idx]
        hi = cls.LD_GLOBAL_STRENGTH_LUT[idx + 1]
        val = lo + ((hi - lo) * rem + 5) // 10
        if val < 0x10:
            val = 0x10
        if val > 0xFF:
            val = 0xFF
        return val

    @staticmethod
    def check_i2c_address(addr_8bit: int) -> None:
        if addr_8bit not in (DdcFrames.DDC_WRITE_ADDR, DdcFrames.DDC_READ_ADDR):
            raise PolicyViolationException(
                f"Forbidden I2C address 0x{addr_8bit:02X}. Only DDC/CI 0x6E/0x6F is permitted."
            )

    @classmethod
    def is_allowed_read_address(cls, addr: int) -> bool:
        return addr in cls.ALLOWED_READ_ADDRS

    @classmethod
    def is_allowed_write_address(cls, addr: int) -> bool:
        return addr in cls.ALLOWED_WRITE_ADDRS

    @staticmethod
    def _read_u32_be(b: bytes, offset: int) -> int:
        return (
            (b[offset] << 24)
            | (b[offset + 1] << 16)
            | (b[offset + 2] << 8)
            | b[offset + 3]
        )

    @classmethod
    def check_payload(cls, payload: Optional[bytes]) -> None:
        """Central gate for EVERY outgoing DDC/CI payload.
        Explicitly rejects VCP Set (0x03), CMD 0xCC 0x30/0x54, 0xFB, pre-shifted 0x2E902Fxx,
        and any register/opcode outside the verified allowlist.
        """
        if payload is None or len(payload) < 2:
            raise PolicyViolationException("Empty or truncated DDC/CI payload rejected.")

        op = payload[0]

        # 1. Read-only VCP Get Feature (0x01) — strictly allowlisted VCP codes only
        if op == 0x01:
            if len(payload) != 2:
                raise PolicyViolationException("Invalid VCP Get payload length.")
            vcp = payload[1]
            if vcp in cls.ALLOWED_VCP_GET_CODES:
                return
            raise PolicyViolationException(
                f"VCP Get code 0x{vcp:02X} is not on the read-only allowlist."
            )

        # 2. AlignControl Table #1 (0xCC) — strictly 0x36 (panel ID), 0xA8 (read), 0xA7 (write)
        if op == 0xCC:
            sub = payload[1]
            if sub == 0x36:
                if len(payload) != 2:
                    raise PolicyViolationException("Invalid CC 36 payload length.")
                return

            if sub == 0xA8:
                if len(payload) != 6:
                    raise PolicyViolationException("Invalid CC A8 read payload length.")
                addr = cls._read_u32_be(payload, 2)
                if not cls.is_allowed_read_address(addr):
                    raise PolicyViolationException(
                        f"Forbidden CC A8 read address 0x{addr:08X}."
                    )
                return

            if sub == 0xA7:
                if len(payload) != 7:
                    raise PolicyViolationException("Invalid CC A7 write payload length.")
                addr = cls._read_u32_be(payload, 2)
                val = payload[6]
                cls._check_write_address_and_standalone_value(addr, val)
                return

            raise PolicyViolationException(f"Forbidden vendor subcommand CC 0x{sub:02X}.")

        raise PolicyViolationException(f"Forbidden DDC/CI opcode 0x{op:02X}.")

    @classmethod
    def _check_write_address_and_standalone_value(cls, addr: int, val: int) -> None:
        if not cls.is_allowed_write_address(addr):
            raise PolicyViolationException(
                f"Forbidden CC A7 write address 0x{addr:08X}."
            )
        if val < 0 or val > 0xFF:
            raise PolicyViolationException(f"Out-of-range byte value {val} for 0x{addr:08X}.")

        if addr == cls.REG_STRENGTH:
            if val not in (0x00, 0xFF):
                raise PolicyViolationException(f"Forbidden value 0x{val:02X} for SC2E_4A.")
            return

        if addr == cls.REG_GLOBAL_STRENGTH:
            if val < 0x10:
                raise PolicyViolationException(
                    f"Forbidden value 0x{val:02X} for SC2E_4B (minimum safe brightness is 0x10)."
                )
            return

        if addr in (cls.REG_FLOOR1, cls.REG_FLOOR2):
            if val not in (0x00, 0xF5):
                raise PolicyViolationException(
                    f"Forbidden floor value 0x{val:02X} for 0x{addr:08X}."
                )
            return

        if addr == cls.REG_GAIN_LO:
            hi = val & 0xF0
            if hi not in (0x00, 0x80, 0xB0, 0xF0):
                raise PolicyViolationException(
                    f"Forbidden gain nibble 0x{hi:02X} for SC2E_78."
                )
            return

        if addr == cls.REG_GAIN_HI:
            if (val & 0x01) != 0:
                raise PolicyViolationException(
                    f"Forbidden bit 0 = 1 (0x{val:02X}) for SC2E_79."
                )
            return

        if addr == cls.REG_PARAM2:
            lo = val & 0x0F
            if lo not in (0x00, 0x01, 0x06, 0x08):
                raise PolicyViolationException(
                    f"Forbidden param2 nibble 0x{lo:02X} for SC2E_3E."
                )
            return

    @classmethod
    def check_write(cls, addr: int, new_val: int, pre_read_val: int) -> None:
        """Full pre-write validation including masked read-modify-write preservation checks."""
        cls._check_write_address_and_standalone_value(addr, new_val)

        if addr == cls.REG_ENABLE:
            if (new_val & 0xBF) != (pre_read_val & 0xBF):
                raise PolicyViolationException(
                    f"SC2E_8C write 0x{new_val:02X} modifies masked bits outside bit 6 (pre=0x{pre_read_val:02X})."
                )
        elif addr == cls.REG_GAIN_LO:
            if (new_val & 0x0F) != (pre_read_val & 0x0F):
                raise PolicyViolationException(
                    f"SC2E_78 write 0x{new_val:02X} modifies preserved low nibble (pre=0x{pre_read_val:02X})."
                )
        elif addr == cls.REG_GAIN_HI:
            if (new_val & 0xFE) != (pre_read_val & 0xFE):
                raise PolicyViolationException(
                    f"SC2E_79 write 0x{new_val:02X} modifies preserved upper bits (pre=0x{pre_read_val:02X})."
                )
        elif addr == cls.REG_PARAM2:
            if (new_val & 0xF0) != (pre_read_val & 0xF0):
                raise PolicyViolationException(
                    f"SC2E_3E write 0x{new_val:02X} modifies preserved high nibble (pre=0x{pre_read_val:02X})."
                )
        elif addr == cls.REG_BL_MODE_GPIO:
            if (new_val & 0xFB) != (pre_read_val & 0xFB):
                raise PolicyViolationException(
                    f"RIU 0x042C write 0x{new_val:02X} modifies masked GPIO bits outside bit 2 (pre=0x{pre_read_val:02X})."
                )


# =========================================================================
# Pluggable Buffer Priming (Request-Bound Register Reads)
# =========================================================================

SleepFn = Callable[[int], None]


class IBufferPrimer(Protocol):
    @property
    def name(self) -> str: ...
    def reset_session_state(self) -> None: ...
    def notify_transport_fault(self) -> None: ...
    def notify_vcp_primed(self) -> None: ...
    def ensure_ready_for_reg_read(
        self, session: IDdcSession, deadline: Deadline, stats: OpStats, sleep_ms: SleepFn
    ) -> bool: ...


class VcpBufferPrimer:
    """Strict VCP 0x10 primer: overwrites monitor TX buffer with a VCP 0x10 reply
    (length byte 0x88, echoing 0x10) before every register read.
    """

    VCP_REPLY_DELAY_MS = 25
    POST_REPLY_GAP_MS = 5
    RETRY_BACKOFF_MS = 10

    @property
    def name(self) -> str:
        return "AlwaysVcp0x10"

    def reset_session_state(self) -> None:
        pass

    def notify_transport_fault(self) -> None:
        pass

    def notify_vcp_primed(self) -> None:
        pass

    def ensure_ready_for_reg_read(
        self, session: IDdcSession, deadline: Deadline, stats: OpStats, sleep_ms: SleepFn
    ) -> bool:
        return self.prime_with_vcp10(session, deadline, stats, sleep_ms)

    @classmethod
    def prime_with_vcp10(
        cls, session: IDdcSession, deadline: Deadline, stats: OpStats, sleep_ms: SleepFn
    ) -> bool:
        req = DdcFrames.build_vcp_get_payload(0x10)
        while not deadline.expired:
            DdcCommandPolicy.check_payload(req)
            if session.write_ddc_payload(req):
                sleep_ms(cls.VCP_REPLY_DELAY_MS)
                reply = session.read_ddc_raw(11)
                if reply is not None and DdcFrames.is_valid_vcp_reply(reply, 0x10):
                    stats.prime_calls += 1
                    sleep_ms(cls.POST_REPLY_GAP_MS)
                    return True
            stats.prime_retries += 1
            sleep_ms(cls.RETRY_BACKOFF_MS)
        return False


class AdaptiveProbeOrPrimeBufferPrimer:
    """Adaptive Probe-or-Prime strategy matching v1.2.3 src/Protocol.cs."""

    MAX_FAST_READS_BETWEEN_HARD_PRIMES = 64

    def __init__(self) -> None:
        self._need_hard_prime = True
        self._replay_mode_detected = False
        self._reads_since_hard_prime = 0

    @property
    def name(self) -> str:
        return "Adaptive(LatchedVcp0x10)" if self._replay_mode_detected else "AdaptiveProbeOrPrime"

    def reset_session_state(self) -> None:
        self._need_hard_prime = True
        self._replay_mode_detected = False
        self._reads_since_hard_prime = 0

    def notify_transport_fault(self) -> None:
        self._need_hard_prime = True

    def notify_vcp_primed(self) -> None:
        self._need_hard_prime = False
        self._reads_since_hard_prime = 0

    def ensure_ready_for_reg_read(
        self, session: IDdcSession, deadline: Deadline, stats: OpStats, sleep_ms: SleepFn
    ) -> bool:
        if (
            self._need_hard_prime
            or self._replay_mode_detected
            or self._reads_since_hard_prime >= self.MAX_FAST_READS_BETWEEN_HARD_PRIMES
        ):
            if not VcpBufferPrimer.prime_with_vcp10(session, deadline, stats, sleep_ms):
                return False
            self._need_hard_prime = False
            self._reads_since_hard_prime = 0
            return True

        stats.fast_probes += 1
        probe = session.read_ddc_raw(8)
        if probe is None:
            self._need_hard_prime = True
            if not VcpBufferPrimer.prime_with_vcp10(session, deadline, stats, sleep_ms):
                return False
            self._need_hard_prime = False
            self._reads_since_hard_prime = 0
            return True

        if DdcFrames.is_valid_reg_reply(probe):
            # Monitor replayed offset 0 or had an unconsumed 6E 81 reply -> latch hard prime.
            self._replay_mode_detected = True
            self._need_hard_prime = True
            if not VcpBufferPrimer.prime_with_vcp10(session, deadline, stats, sleep_ms):
                return False
            self._need_hard_prime = False
            self._reads_since_hard_prime = 0
            return True

        self._reads_since_hard_prime += 1
        return True


# =========================================================================
# Multi-Factor Firmware Gate
# =========================================================================

@dataclass(frozen=True)
class FirmwareFingerprint:
    name: str
    edid_model: str
    panel_id_substring: str
    expected_vcp_c9: int
    expected_vcp_c8: int
    expected_vcp_c6: int
    expected_vcp_fd: int


class KnownFirmware:
    EXPECTED_PANEL_SUBSTRING = "MST9U5_PanelCMIM236HGJ_L21"

    VERIFIED_PROFILES: Tuple[FirmwareFingerprint, ...] = (
        FirmwareFingerprint(
            name="Xiaomi G Pro 27i 1.0.0.7",
            edid_model="XMI27B2",
            panel_id_substring=EXPECTED_PANEL_SUBSTRING,
            expected_vcp_c9=0x0000,
            expected_vcp_c8=0x5605,
            expected_vcp_c6=0x45CC,
            expected_vcp_fd=0x0074,
        ),
        FirmwareFingerprint(
            name="Redmi G Pro 27 1.0.12 / 1.0.19",
            edid_model="XMIB015",
            panel_id_substring=EXPECTED_PANEL_SUBSTRING,
            expected_vcp_c9=0x0000,
            expected_vcp_c8=0x5605,
            expected_vcp_c6=0x45CC,
            expected_vcp_fd=0x0074,
        ),
    )


@dataclass(frozen=True)
class FirmwareGateResult:
    passed: bool
    timed_out: bool
    used_unverified_override: bool
    edid_model: str
    matched_profile_name: str
    reason: str
    panel_id: str
    raw_panel_hex: str
    has_c9: bool
    vcp_c9: int
    raw_c9_hex: str
    has_c8: bool
    vcp_c8: int
    has_c6: bool
    vcp_c6: int
    has_fd: bool
    vcp_fd: int
    has_regs: bool
    sig_48: int
    sig_b0: int
    reg_79: int


# =========================================================================
# Typed Operation Result
# =========================================================================

class OperationErrorKind(Enum):
    NONE = "None"
    MONITOR_NOT_FOUND = "MonitorNotFound"
    FIRMWARE_NOT_VERIFIED = "FirmwareNotVerified"
    POLICY_VIOLATION = "PolicyViolation"
    TIMEOUT = "Timeout"
    PROTOCOL_ERROR = "ProtocolError"
    PARTIAL_STATE = "PartialState"
    UNKNOWN_ERROR = "UnknownError"


@dataclass(frozen=True)
class OperationResult:
    success: bool
    state: DimmingState
    snapshot: Optional[DimmingSnapshot]
    gate_result: Optional[FirmwareGateResult]
    error_kind: OperationErrorKind
    short_reason: str
    message: str
    gpu_vendor: str
    connector: str
    stats: OpStats

    @property
    def is_safety_abort(self) -> bool:
        return self.error_kind in (
            OperationErrorKind.FIRMWARE_NOT_VERIFIED,
            OperationErrorKind.POLICY_VIOLATION,
            OperationErrorKind.PARTIAL_STATE,
        )

    @staticmethod
    def ok(
        snap: Optional[DimmingSnapshot],
        gate: Optional[FirmwareGateResult],
        stats: OpStats,
    ) -> "OperationResult":
        return OperationResult(
            success=True,
            state=snap.state if snap is not None else DimmingState.UNKNOWN,
            snapshot=snap,
            gate_result=gate,
            error_kind=OperationErrorKind.NONE,
            short_reason="",
            message="",
            gpu_vendor=snap.gpu_vendor if snap is not None else "",
            connector=snap.connector if snap is not None else "",
            stats=stats,
        )

    @staticmethod
    def from_exception(
        ex: Exception,
        gpu_vendor: str,
        connector: str,
        gate: Optional[FirmwareGateResult],
        stats: OpStats,
    ) -> "OperationResult":
        if isinstance(ex, MonitorNotFoundException):
            return OperationResult(
                False, DimmingState.UNKNOWN, None, gate,
                OperationErrorKind.MONITOR_NOT_FOUND, "Monitor not found", str(ex),
                gpu_vendor, connector, stats,
            )
        if isinstance(ex, FirmwareNotVerifiedException):
            return OperationResult(
                False, DimmingState.UNKNOWN, None, ex.gate_result or gate,
                OperationErrorKind.FIRMWARE_NOT_VERIFIED, "Firmware not verified (read-only)", str(ex),
                gpu_vendor, connector, stats,
            )
        if isinstance(ex, PolicyViolationException):
            return OperationResult(
                False, DimmingState.UNKNOWN, None, gate,
                OperationErrorKind.POLICY_VIOLATION, "Blocked by safety policy", str(ex),
                gpu_vendor, connector, stats,
            )
        if isinstance(ex, PartialStateException):
            snap = ex.measured_snapshot
            return OperationResult(
                False, snap.state if snap is not None else DimmingState.UNKNOWN, snap, gate,
                OperationErrorKind.PARTIAL_STATE, "Partial state (rollback incomplete)", str(ex),
                gpu_vendor, connector, stats,
            )
        if isinstance(ex, DdcTimeoutException):
            return OperationResult(
                False, DimmingState.UNKNOWN, None, gate,
                OperationErrorKind.TIMEOUT, "Monitor DDC timeout", str(ex),
                gpu_vendor, connector, stats,
            )
        if isinstance(ex, DdcProtocolException):
            return OperationResult(
                False, DimmingState.UNKNOWN, None, gate,
                OperationErrorKind.PROTOCOL_ERROR, "Monitor protocol error", str(ex),
                gpu_vendor, connector, stats,
            )
        return OperationResult(
            False, DimmingState.UNKNOWN, None, gate,
            OperationErrorKind.UNKNOWN_ERROR, "Unexpected error", str(ex) or "Unknown error",
            gpu_vendor, connector, stats,
        )
