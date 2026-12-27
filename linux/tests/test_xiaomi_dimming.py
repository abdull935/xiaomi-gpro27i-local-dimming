"""Comprehensive simulated-monitor unit tests for the Linux CLI port (v1.2.3).

Covers all 22 safety scenarios from tests/SelfTests.cs plus Linux I2C wire framing,
cross-invocation OSD-Off PWM handoff persistence, and CLI settings/exit codes.
"""

from __future__ import annotations

import io
import json
import os
import random
import sys
import tempfile
import time
import unittest
from pathlib import Path

# Allow running from repository root or linux/ directly
_LINUX_DIR = os.path.dirname(os.path.dirname(os.path.realpath(__file__)))
if _LINUX_DIR not in sys.path:
    sys.path.insert(0, _LINUX_DIR)

from tests.fake_monitor import FakeMonitor, FakeStaleMode
from xiaomi_dimming.backend import (
    DimmingEngine,
    EdidVerifier,
    LinuxI2cSession,
    PwmHandoffStateStore,
    SessionManager,
)
from xiaomi_dimming.cli import CliSettings, exit_code_for_error, run_cli
from xiaomi_dimming.protocol import (
    AdaptiveProbeOrPrimeBufferPrimer,
    DdcCommandPolicy,
    DdcFrames,
    DdcProtocolException,
    DdcTimeoutException,
    Deadline,
    DimmingSnapshot,
    DimmingState,
    FirmwareNotVerifiedException,
    KnownFirmware,
    MonitorNotFoundException,
    OperationErrorKind,
    OperationResult,
    OpStats,
    PartialStateException,
    PolicyViolationException,
    VcpBufferPrimer,
)


def _no_sleep(_ms: int) -> None:
    pass


class _FaultingSession:
    def __init__(self, inner: FakeMonitor) -> None:
        self._inner = inner
        self.throw_protocol_error = False

    @property
    def gpu_vendor(self) -> str:
        return self._inner.gpu_vendor

    @property
    def connector(self) -> str:
        return self._inner.connector

    @property
    def edid_model(self) -> str:
        return self._inner.edid_model

    def write_ddc_payload(self, payload: bytes) -> bool:
        if self.throw_protocol_error:
            raise DdcProtocolException("Simulated bus fault")
        return self._inner.write_ddc_payload(payload)

    def read_ddc_raw(self, length: int):
        if self.throw_protocol_error:
            raise DdcProtocolException("Simulated bus fault")
        return self._inner.read_ddc_raw(length)

    def close(self) -> None:
        self._inner.close()


class XiaomiDimmingLinuxTests(unittest.TestCase):
    # ------------------------------------------------------------------
    # 1. Verified Wire Frame, Linux I2C Body, & Checksum Vectors
    # ------------------------------------------------------------------
    def test_01_frame_vectors_and_linux_i2c_body(self) -> None:
        # Read SC2E_4A: 6E 51 86 CC A8 2E 80 00 4A 39
        read_payload = DdcFrames.build_reg_read_payload(0x2E80004A)
        read_frame = DdcFrames.build_write_frame(read_payload)
        self.assertEqual(
            read_frame,
            bytes((0x6E, 0x51, 0x86, 0xCC, 0xA8, 0x2E, 0x80, 0x00, 0x4A, 0x39)),
        )
        # Linux /dev/i2c-* omits leading 0x6E (kernel transmits 7-bit 0x37 write byte)
        self.assertEqual(
            LinuxI2cSession.build_i2c_write_bytes(read_payload),
            bytes((0x51, 0x86, 0xCC, 0xA8, 0x2E, 0x80, 0x00, 0x4A, 0x39)),
        )

        # Write SC2E_4A = 0x00: 6E 51 87 CC A7 2E 80 00 4A 00 37
        write_payload = DdcFrames.build_reg_write_payload(0x2E80004A, 0x00)
        write_frame = DdcFrames.build_write_frame(write_payload)
        self.assertEqual(
            write_frame,
            bytes((0x6E, 0x51, 0x87, 0xCC, 0xA7, 0x2E, 0x80, 0x00, 0x4A, 0x00, 0x37)),
        )
        self.assertEqual(
            LinuxI2cSession.build_i2c_write_bytes(write_payload),
            bytes((0x51, 0x87, 0xCC, 0xA7, 0x2E, 0x80, 0x00, 0x4A, 0x00, 0x37)),
        )

        # Reference framing vector (never sent to hardware): 6E 51 84 CC 54 00 00 23
        ref_frame = DdcFrames.build_write_frame(bytes((0xCC, 0x54, 0x00, 0x00)))
        self.assertEqual(ref_frame, bytes((0x6E, 0x51, 0x84, 0xCC, 0x54, 0x00, 0x00, 0x23)))
        # And LinuxI2cSession.build_i2c_write_bytes MUST block CC 54!
        with self.assertRaises(PolicyViolationException):
            LinuxI2cSession.build_i2c_write_bytes(bytes((0xCC, 0x54, 0x00, 0x00)))

        # Register replies
        self.assertTrue(DdcFrames.is_valid_reg_reply(bytes((0x6E, 0x81, 0xFF, 0x40))))
        self.assertFalse(DdcFrames.is_valid_reg_reply(bytes((0x6E, 0x81, 0xFF, 0x41))))
        self.assertFalse(DdcFrames.is_valid_reg_reply(bytes((0x6E, 0x88, 0x02, 0x00))))

        # Live-captured VCP replies
        ok, max_v, cur_v = DdcFrames.parse_vcp_reply(
            bytes((0x6E, 0x88, 0x02, 0x00, 0x10, 0x00, 0x00, 0x64, 0x00, 0x64, 0xA4)), 0x10
        )
        self.assertTrue(ok)
        self.assertEqual((max_v, cur_v), (100, 100))

        for code, frame, expected_cur in (
            (0xC6, bytes((0x6E, 0x88, 0x02, 0x00, 0xC6, 0x01, 0xFF, 0xFF, 0x45, 0xCC, 0xFA)), 0x45CC),
            (0xC8, bytes((0x6E, 0x88, 0x02, 0x00, 0xC8, 0x01, 0x00, 0x00, 0x56, 0x05, 0x2E)), 0x5605),
            (0xC9, bytes((0x6E, 0x88, 0x02, 0x00, 0xC9, 0x01, 0xFF, 0xFF, 0x00, 0x00, 0x7C)), 0x0000),
            (0xFD, bytes((0x6E, 0x88, 0x02, 0x00, 0xFD, 0x01, 0xFF, 0xFF, 0x00, 0x74, 0x3C)), 0x0074),
        ):
            ok, _, cur_v = DdcFrames.parse_vcp_reply(frame, code)
            self.assertTrue(ok)
            self.assertEqual(cur_v, expected_cur)

        # Live-captured CC 36 panel string reply (30 bytes, checksum 0xD7)
        cc36 = bytes((
            0x6E, 0x9B,
            0x4D, 0x53, 0x54, 0x39, 0x55, 0x35, 0x5F, 0x50, 0x61, 0x6E, 0x65, 0x6C, 0x43, 0x4D,
            0x49, 0x4D, 0x32, 0x33, 0x36, 0x48, 0x47, 0x4A, 0x5F, 0x4C, 0x32, 0x31, 0x00, 0xD7,
        ))
        ok, panel_id = DdcFrames.try_parse_panel_id_reply(cc36)
        self.assertTrue(ok)
        self.assertEqual(panel_id, "MST9U5_PanelCMIM236HGJ_L21")

    # ------------------------------------------------------------------
    # 2. Central Non-Bypassable Command & Write Allowlist Policy
    # ------------------------------------------------------------------
    def test_02_command_policy_allow_and_deny(self) -> None:
        # Forbidden I2C addresses (MStar ISP 0x92, SERDB 0xB2, EDID 0xA0)
        for bad_addr in (0x92, 0xB2, 0xA0, 0x37):
            with self.assertRaises(PolicyViolationException):
                DdcCommandPolicy.check_i2c_address(bad_addr)
        DdcCommandPolicy.check_i2c_address(0x6E)
        DdcCommandPolicy.check_i2c_address(0x6F)

        # Forbidden VCP Set (0x03), CC 30, CC 54, 0xFB, non-allowlisted VCP Get
        forbidden_payloads = (
            bytes((0x03, 0xDC, 0x00, 0x01)),
            bytes((0x03, 0xD6, 0x00, 0x04)),
            bytes((0x03, 0x10, 0x00, 0x32)),
            bytes((0xCC, 0x30, 0x01)),
            bytes((0xCC, 0x54, 0x00, 0x00)),
            bytes((0xFB, 0x01, 0x00)),
            bytes((0x01, 0xDC)),
            DdcFrames.build_reg_read_payload(0x2E902F4A),
            DdcFrames.build_reg_write_payload(0x2E902F4A, 0x00),
            DdcFrames.build_reg_write_payload(DdcCommandPolicy.REG_SIG_48, 0xFF),
            DdcFrames.build_reg_write_payload(DdcCommandPolicy.REG_SIG_B0, 0xFF),
            b"",
            b"\x01",
        )
        for p in forbidden_payloads:
            with self.assertRaises(PolicyViolationException):
                DdcCommandPolicy.check_payload(p)

        # Allowed read-only commands
        for vcp in (0x10, 0xC6, 0xC8, 0xC9, 0xDF, 0xFD):
            DdcCommandPolicy.check_payload(DdcFrames.build_vcp_get_payload(vcp))
        DdcCommandPolicy.check_payload(DdcFrames.build_panel_id_payload())
        DdcCommandPolicy.check_payload(DdcFrames.build_reg_read_payload(DdcCommandPolicy.REG_SIG_48))
        DdcCommandPolicy.check_payload(DdcFrames.build_reg_read_payload(DdcCommandPolicy.REG_SIG_B0))
        DdcCommandPolicy.check_payload(DdcFrames.build_reg_read_payload(DdcCommandPolicy.REG_BL_MODE_GPIO))

        # Out-of-allowlist write values & masked-bit violations
        forbidden_writes = (
            (DdcCommandPolicy.REG_STRENGTH, 0x7F, 0x00),
            (DdcCommandPolicy.REG_GLOBAL_STRENGTH, 0x00, 0xFF),
            (DdcCommandPolicy.REG_GLOBAL_STRENGTH, 0x0F, 0xFF),
            (DdcCommandPolicy.REG_FLOOR1, 0x01, 0xF5),
            (DdcCommandPolicy.REG_FLOOR2, 0xFE, 0xF5),
            (DdcCommandPolicy.REG_ENABLE, 0x41, 0x00),
            (DdcCommandPolicy.REG_GAIN_LO, 0xF4, 0x03),
            (DdcCommandPolicy.REG_GAIN_LO, 0xA3, 0x03),
            (DdcCommandPolicy.REG_GAIN_HI, 0x25, 0x24),
            (DdcCommandPolicy.REG_GAIN_HI, 0x04, 0x24),
            (DdcCommandPolicy.REG_PARAM2, 0x98, 0x80),
            (DdcCommandPolicy.REG_PARAM2, 0x87, 0x80),
            (DdcCommandPolicy.REG_BL_MODE_GPIO, 0xF0, 0xF1),
            (DdcCommandPolicy.REG_BL_MODE_GPIO, 0xFD, 0xF1),
        )
        for addr, new_val, pre_val in forbidden_writes:
            with self.assertRaises(PolicyViolationException):
                DdcCommandPolicy.check_write(addr, new_val, pre_val)

        # Valid masked writes pass
        DdcCommandPolicy.check_write(DdcCommandPolicy.REG_GLOBAL_STRENGTH, 0x10, 0xFF)
        DdcCommandPolicy.check_write(DdcCommandPolicy.REG_GLOBAL_STRENGTH, 0x7A, 0xFF)
        DdcCommandPolicy.check_write(DdcCommandPolicy.REG_BL_MODE_GPIO, 0xF5, 0xF1)
        DdcCommandPolicy.check_write(DdcCommandPolicy.REG_BL_MODE_GPIO, 0xF1, 0xF5)

    # ------------------------------------------------------------------
    # 3. Stale-Reply Defense (Old Unbound Fails vs Bound Reads = 0 Stale)
    # ------------------------------------------------------------------
    def test_03_stale_reply_defense(self) -> None:
        # Part A: Old unbound read fails under ReplayLastReply @ 30% drops
        old_fake = FakeMonitor(12345)
        old_fake.stale_mode = FakeStaleMode.REPLAY_LAST_REPLY
        old_fake.write_drop_rate = 0.30
        old_fake.set_mode_registers_directly(DimmingState.HIGH)

        addrs = (
            DdcCommandPolicy.REG_STRENGTH,
            DdcCommandPolicy.REG_ENABLE,
            DdcCommandPolicy.REG_GAIN_LO,
            DdcCommandPolicy.REG_GAIN_HI,
            DdcCommandPolicy.REG_PARAM2,
            DdcCommandPolicy.REG_FLOOR1,
        )
        old_wrong = 0
        for i in range(500):
            addr = addrs[i % len(addrs)]
            expected = old_fake.regs[addr]
            req = DdcFrames.build_reg_read_payload(addr)
            for _ in range(16):
                if old_fake.write_ddc_payload(req):
                    buf = old_fake.read_ddc_raw(8)
                    if buf is not None and DdcFrames.is_valid_reg_reply(buf):
                        if buf[2] != expected:
                            old_wrong += 1
                        break
        self.assertGreater(old_wrong, 50)

        # Part B: Both VcpBufferPrimer and AdaptiveProbeOrPrime get 0 stale reads over 10,000 reads each
        for idx, primer in enumerate((VcpBufferPrimer(), AdaptiveProbeOrPrimeBufferPrimer())):
            fake = FakeMonitor(9900 + idx)
            fake.stale_mode = FakeStaleMode.REPLAY_LAST_REPLY
            fake.write_drop_rate = 0.30
            fake.read_fail_rate = 0.05
            fake.set_mode_registers_directly(DimmingState.HIGH)

            engine = DimmingEngine(primer, KnownFirmware.VERIFIED_PROFILES, False, _no_sleep)
            deadline = Deadline(30000)
            stats = OpStats()
            wrong = 0
            for i in range(10000):
                addr = addrs[i % len(addrs)]
                expected = fake.regs[addr]
                ok, actual = engine.try_read_reg_bound(fake, addr, deadline, stats)
                self.assertTrue(ok)
                if actual != expected:
                    wrong += 1
            self.assertEqual(wrong, 0)

    # ------------------------------------------------------------------
    # 4. Random SetMode/Toggle Fuzz @ 30% Drops in Both Stale Modes
    # ------------------------------------------------------------------
    def test_04_fuzz_transitions_both_stale_modes(self) -> None:
        targets = (DimmingState.OFF, DimmingState.LOW, DimmingState.MEDIUM, DimmingState.HIGH)
        for m, stale_mode in enumerate((FakeStaleMode.POINTER_NOT_RESET, FakeStaleMode.REPLAY_LAST_REPLY)):
            fake = FakeMonitor(4242 + m)
            fake.stale_mode = stale_mode
            fake.write_drop_rate = 0.30
            fake.read_fail_rate = 0.02

            # Seed non-trivial preserved bits
            fake.regs[DdcCommandPolicy.REG_ENABLE] = 0x25
            fake.regs[DdcCommandPolicy.REG_GAIN_LO] = 0x0B
            fake.regs[DdcCommandPolicy.REG_GAIN_HI] = 0xA4
            fake.regs[DdcCommandPolicy.REG_PARAM2] = 0xC0

            engine = DimmingEngine(
                AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
            )
            rng = random.Random(777 + m)
            stats = OpStats()

            for i in range(600):
                dl = Deadline(5000)
                if i % 3 == 0:
                    on_target = DimmingState.HIGH if (i % 2 == 0) else DimmingState.MEDIUM
                    was_on = (
                        fake.regs[DdcCommandPolicy.REG_STRENGTH] != 0
                        and (fake.regs[DdcCommandPolicy.REG_ENABLE] & 0x40) != 0
                    )
                    expected = DimmingState.OFF if was_on else on_target
                    snap = engine.toggle(fake, on_target, dl, stats)
                else:
                    expected = rng.choice(targets)
                    snap = engine.set_mode(fake, expected, dl, stats)

                self.assertEqual(snap.state, expected)
                self.assertEqual(fake.get_exact_hardware_state(), expected)
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_ENABLE] & 0xBF, 0x25)
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_GAIN_LO] & 0x0F, 0x0B)
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_GAIN_HI], 0xA4)
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_PARAM2] & 0xF0, 0xC0)

    # ------------------------------------------------------------------
    # 5. Multi-Factor Firmware Gate Rejects Bad Profiles (0 Writes)
    # ------------------------------------------------------------------
    def test_05_firmware_gate_negative_profiles(self) -> None:
        mutations = (
            ("Different VCP C9", lambda f: setattr(f, "vcp_c9", 0x0108)),
            ("Different VCP C8", lambda f: setattr(f, "vcp_c8", 0x1234)),
            ("Different VCP C6", lambda f: setattr(f, "vcp_c6", 0x9999)),
            ("Different VCP FD", lambda f: setattr(f, "vcp_fd", 0x0075)),
            ("Different Panel", lambda f: setattr(f, "panel_id_string", "MST9U5_OtherPanel_V2")),
            ("SC2E_48 != FF", lambda f: f.regs.__setitem__(DdcCommandPolicy.REG_SIG_48, 0x00)),
            ("SC2E_B0 != FF", lambda f: f.regs.__setitem__(DdcCommandPolicy.REG_SIG_B0, 0xAA)),
            ("SC2E_79 bit0 == 1", lambda f: f.regs.__setitem__(DdcCommandPolicy.REG_GAIN_HI, 0x25)),
        )
        for label, mutate in mutations:
            with self.subTest(label=label):
                fake = FakeMonitor(100)
                mutate(fake)
                engine = DimmingEngine(
                    AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
                )
                with self.assertRaises(FirmwareNotVerifiedException):
                    engine.set_mode(fake, DimmingState.HIGH, Deadline(3000), OpStats())
                self.assertEqual(fake.reg_write_attempts, 0)

        # allow_unknown_firmware skips ONLY VCP fingerprint, NEVER panel string or SC2E_48/B0
        f_ok = FakeMonitor(101)
        f_ok.vcp_fd = 0x0075
        eng_ok = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, True, _no_sleep
        )
        snap = eng_ok.set_mode(f_ok, DimmingState.HIGH, Deadline(3000), OpStats())
        self.assertEqual(snap.state, DimmingState.HIGH)
        self.assertIsNotNone(eng_ok.cached_gate)
        assert eng_ok.cached_gate is not None
        self.assertTrue(eng_ok.cached_gate.used_unverified_override)

        f_bad_panel = FakeMonitor(102)
        f_bad_panel.panel_id_string = "WrongMonitorPanel"
        eng_bad = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, True, _no_sleep
        )
        with self.assertRaises(FirmwareNotVerifiedException):
            eng_bad.set_mode(f_bad_panel, DimmingState.HIGH, Deadline(3000), OpStats())
        self.assertEqual(f_bad_panel.reg_write_attempts, 0)

    # ------------------------------------------------------------------
    # 6. Empty Firmware Allowlist Forces Strict Read-Only Mode
    # ------------------------------------------------------------------
    def test_06_empty_allowlist_read_only(self) -> None:
        fake = FakeMonitor(200)
        engine = DimmingEngine(AdaptiveProbeOrPrimeBufferPrimer(), (), False, _no_sleep)
        snap = engine.read_snapshot(fake, Deadline(3000), OpStats())
        self.assertEqual(snap.state, DimmingState.OFF)
        with self.assertRaises(FirmwareNotVerifiedException):
            engine.set_mode(fake, DimmingState.HIGH, Deadline(3000), OpStats())
        self.assertEqual(fake.reg_write_attempts, 0)

    # ------------------------------------------------------------------
    # 7. Shared Wall-Clock Deadline Enforcement Under Hang
    # ------------------------------------------------------------------
    def test_07_deadline_enforcement(self) -> None:
        fake = FakeMonitor(300)
        fake.hang_after_n_ops = 2
        engine = DimmingEngine(AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, None)
        t0 = time.monotonic()
        with self.assertRaises(DdcTimeoutException):
            engine.read_snapshot(fake, Deadline(250), OpStats())
        elapsed_ms = (time.monotonic() - t0) * 1000.0
        self.assertLessEqual(elapsed_ms, 750.0)

        fake2 = FakeMonitor(301)
        fake2.hang_after_n_ops = 0
        t1 = time.monotonic()
        with self.assertRaises(DdcTimeoutException):
            engine.set_mode(fake2, DimmingState.HIGH, Deadline(250), OpStats())
        elapsed_ms2 = (time.monotonic() - t1) * 1000.0
        self.assertLessEqual(elapsed_ms2, 750.0)

    # ------------------------------------------------------------------
    # 8. Transactional Rollback (Clean Restore + Permanent Hang PartialState)
    # ------------------------------------------------------------------
    def test_08_transactional_rollback(self) -> None:
        changed_in_off_to_high = (
            DdcCommandPolicy.REG_STRENGTH,
            DdcCommandPolicy.REG_ENABLE,
            DdcCommandPolicy.REG_GAIN_LO,
            DdcCommandPolicy.REG_PARAM2,
            DdcCommandPolicy.REG_FLOOR1,
            DdcCommandPolicy.REG_FLOOR2,
        )
        for idx, addr in enumerate(changed_in_off_to_high):
            fake = FakeMonitor(500 + idx)
            fake.force_write_fail_address = addr
            engine = DimmingEngine(
                AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
            )
            with self.assertRaises(DdcTimeoutException):
                engine.set_mode(fake, DimmingState.HIGH, Deadline(40), OpStats())
            self.assertEqual(fake.get_exact_hardware_state(), DimmingState.OFF)

        for n in range(1, 7):
            fake = FakeMonitor(600 + n)
            fake.hang_after_reg_write_count = n
            engine = DimmingEngine(
                AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
            )
            engine.rollback_budget_ms = 40
            engine.post_rollback_measure_budget_ms = 30
            try:
                engine.set_mode(fake, DimmingState.HIGH, Deadline(60), OpStats())
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.HIGH)
            except PartialStateException:
                pass

    # ------------------------------------------------------------------
    # 9. DecodeState Across All 4 Modes, HDR SC2E_79 Variance, & Hybrids
    # ------------------------------------------------------------------
    def test_09_decode_state(self) -> None:
        self.assertEqual(DimmingEngine.decode_state(0x00, 0x00, 0x03, 0x24, 0x80, 0xF5, 0xF5), DimmingState.OFF)
        self.assertEqual(DimmingEngine.decode_state(0xFF, 0x40, 0x83, 0x24, 0x81, 0xF5, 0xF5), DimmingState.LOW)
        self.assertEqual(DimmingEngine.decode_state(0xFF, 0x40, 0xB3, 0x24, 0x86, 0x00, 0x00), DimmingState.MEDIUM)
        self.assertEqual(DimmingEngine.decode_state(0xFF, 0x40, 0xF3, 0x24, 0x88, 0x00, 0x00), DimmingState.HIGH)
        self.assertEqual(DimmingEngine.decode_state(0xFF, 0x40, 0xF3, 0xA0, 0x88, 0x00, 0x00), DimmingState.HIGH)
        self.assertEqual(DimmingEngine.decode_state(0xFF, 0x40, 0xF3, 0x24, 0x88, 0x00, 0xF5), DimmingState.UNKNOWN)
        self.assertEqual(DimmingEngine.decode_state(0xFF, 0x00, 0xF3, 0x24, 0x88, 0x00, 0x00), DimmingState.UNKNOWN)
        self.assertEqual(DimmingEngine.decode_state(0x00, 0x40, 0x03, 0x24, 0x80, 0xF5, 0xF5), DimmingState.UNKNOWN)
        self.assertEqual(DimmingEngine.decode_state(0xFF, 0x40, 0xF3, 0x25, 0x88, 0x00, 0x00), DimmingState.UNKNOWN)
        self.assertEqual(DimmingEngine.decode_state(0xFF, 0x40, 0xF3, 0x24, 0x86, 0x00, 0x00), DimmingState.UNKNOWN)

    # ------------------------------------------------------------------
    # 10. DP AUX 16-Byte Chunked Panel ID Read Regression
    # ------------------------------------------------------------------
    def test_10_dp_aux_16byte_chunked_panel_id(self) -> None:
        fake = FakeMonitor(808)
        fake.simulate_dp_aux_16byte_bug = True
        fake.write_drop_rate = 0.25
        engine = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
        )
        ok, panel_id, _ = engine.try_read_panel_id(fake, Deadline(3000), OpStats())
        self.assertTrue(ok)
        self.assertEqual(panel_id, KnownFirmware.EXPECTED_PANEL_SUBSTRING)

    # ------------------------------------------------------------------
    # 11. OperationResult Error Kinds & Safety Abort Classification
    # ------------------------------------------------------------------
    def test_11_operation_result_error_kinds(self) -> None:
        r_nf = OperationResult.from_exception(MonitorNotFoundException("gone"), "", "", None, OpStats())
        self.assertFalse(r_nf.success)
        self.assertEqual(r_nf.error_kind, OperationErrorKind.MONITOR_NOT_FOUND)
        self.assertFalse(r_nf.is_safety_abort)

        r_fw = OperationResult.from_exception(FirmwareNotVerifiedException("bad fw"), "Intel", "HDMI", None, OpStats())
        self.assertEqual(r_fw.error_kind, OperationErrorKind.FIRMWARE_NOT_VERIFIED)
        self.assertTrue(r_fw.is_safety_abort)

        r_pol = OperationResult.from_exception(PolicyViolationException("bad cmd"), "Intel", "HDMI", None, OpStats())
        self.assertEqual(r_pol.error_kind, OperationErrorKind.POLICY_VIOLATION)
        self.assertTrue(r_pol.is_safety_abort)

        snap = DimmingSnapshot(DimmingState.UNKNOWN, "Intel", "HDMI", 0xFF, 0x00, 0x03, 0x24, 0x80, 0xF5, 0xF5)
        r_part = OperationResult.from_exception(PartialStateException("partial", snap), "Intel", "HDMI", None, OpStats())
        self.assertEqual(r_part.error_kind, OperationErrorKind.PARTIAL_STATE)
        self.assertTrue(r_part.is_safety_abort)
        self.assertIs(r_part.snapshot, snap)

    # ------------------------------------------------------------------
    # 12. SessionManager Reuse, Gate Caching, & Invalidation on 3 Faults
    # ------------------------------------------------------------------
    def test_12_session_manager_reuse_and_invalidation(self) -> None:
        fake = FakeMonitor(910)
        open_calls = [0]

        def _factory():
            open_calls[0] += 1
            return fake

        with SessionManager(
            _factory,
            lambda allow: DimmingEngine(
                AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, allow, _no_sleep
            ),
            use_cross_process_lock=False,
        ) as mgr:
            r1 = mgr.toggle(DimmingState.HIGH)
            self.assertTrue(r1.success and r1.state == DimmingState.HIGH)
            self.assertEqual(open_calls[0], 1)
            ops_first = fake.total_ops

            r2 = mgr.toggle(DimmingState.HIGH)
            self.assertTrue(r2.success and r2.state == DimmingState.OFF)
            self.assertEqual(open_calls[0], 1)
            self.assertLess(fake.total_ops - ops_first, ops_first)

            r_probe = mgr.probe_read_only()
            self.assertTrue(r_probe.success and r_probe.gate_result is not None and r_probe.gate_result.passed)
            self.assertIsNotNone(r_probe.snapshot)
            assert r_probe.snapshot is not None
            self.assertTrue(r_probe.snapshot.has_backlight_info)

        # 3 consecutive transport failures trigger automatic reopen on 4th call
        opens2 = [0]
        active_fault = [None]

        def _fault_factory():
            opens2[0] += 1
            active_fault[0] = _FaultingSession(FakeMonitor(950 + opens2[0]))
            return active_fault[0]

        with SessionManager(
            _fault_factory,
            lambda allow: DimmingEngine(
                AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, allow, _no_sleep
            ),
            use_cross_process_lock=False,
        ) as mgr2:
            self.assertTrue(mgr2.get_status().success)
            self.assertEqual(opens2[0], 1)
            active_fault[0].throw_protocol_error = True
            for _ in range(3):
                fr = mgr2.get_status()
                self.assertEqual(fr.error_kind, OperationErrorKind.PROTOCOL_ERROR)
                self.assertEqual(opens2[0], 1)
            rec = mgr2.get_status()
            self.assertTrue(rec.success)
            self.assertEqual(opens2[0], 2)

    # ------------------------------------------------------------------
    # 13. VSync ISR Bank-Race Consensus Guard
    # ------------------------------------------------------------------
    def test_13_vsync_isr_bank_race_guard(self) -> None:
        # A: One-shot SC2E_4A = 0x2E glitch during ReadSnapshot
        fake_a = FakeMonitor(1801)
        fake_a.one_shot_read_glitch_addr = DdcCommandPolicy.REG_STRENGTH
        fake_a.one_shot_read_glitch_val = 0x2E
        eng_a = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
        )
        snap_a = eng_a.read_snapshot(fake_a, Deadline(3000), OpStats())
        self.assertEqual(snap_a.state, DimmingState.OFF)
        self.assertEqual(snap_a.r4a, 0x00)

        # B: One-shot SC2E_48 = 0x2E glitch during EvaluateFirmwareGate
        fake_b = FakeMonitor(1802)
        fake_b.one_shot_read_glitch_addr = DdcCommandPolicy.REG_SIG_48
        fake_b.one_shot_read_glitch_val = 0x2E
        eng_b = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
        )
        gate_b = eng_b.evaluate_firmware_gate(fake_b, Deadline(3000), OpStats())
        self.assertTrue(gate_b.passed)
        self.assertEqual(gate_b.sig_48, 0xFF)

        # C: One-shot SC2E_78 = 0x0A (corrupted low nibble 0xA vs 0x3) during SetMode(High)
        fake_c = FakeMonitor(1803)
        eng_c = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
        )
        self.assertTrue(eng_c.evaluate_firmware_gate(fake_c, Deadline(3000), OpStats()).passed)
        fake_c.one_shot_read_glitch_addr = DdcCommandPolicy.REG_GAIN_LO
        fake_c.one_shot_read_glitch_val = 0x0A
        snap_c = eng_c.set_mode(fake_c, DimmingState.HIGH, Deadline(3000), OpStats())
        self.assertEqual(snap_c.state, DimmingState.HIGH)
        self.assertEqual(fake_c.regs[DdcCommandPolicy.REG_GAIN_LO], 0xF3)

    # ------------------------------------------------------------------
    # 14. EDID Verification (XMI27B2, XMIB015, Unknown)
    # ------------------------------------------------------------------
    def test_14_edid_verification_and_verified_models(self) -> None:
        edid_27b2 = bytearray(128)
        edid_27b2[:12] = bytes((0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x61, 0xA9, 0xB2, 0x27))
        self.assertEqual(EdidVerifier.format_pnp_id(bytes(edid_27b2)), "XMI27B2")
        self.assertEqual(EdidVerifier.match_supported_model(bytes(edid_27b2)), "XMI27B2")

        edid_b015 = bytearray(edid_27b2)
        edid_b015[10:12] = bytes((0x15, 0xB0))
        self.assertEqual(EdidVerifier.format_pnp_id(bytes(edid_b015)), "XMIB015")
        self.assertEqual(EdidVerifier.match_supported_model(bytes(edid_b015)), "XMIB015")

        edid_other = bytearray(edid_27b2)
        edid_other[10:12] = bytes((0x99, 0x99))
        self.assertEqual(EdidVerifier.format_pnp_id(bytes(edid_other)), "XMI9999")
        self.assertIsNone(EdidVerifier.match_supported_model(bytes(edid_other)))

        # XMIB015 verified profile passes gate
        fake_cn = FakeMonitor(2001)
        fake_cn.edid_model = "XMIB015"
        eng_cn = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
        )
        gate_cn = eng_cn.evaluate_firmware_gate(fake_cn, Deadline(3000), OpStats())
        self.assertTrue(gate_cn.passed)
        self.assertEqual(gate_cn.matched_profile_name, "Redmi G Pro 27 1.0.12 / 1.0.19")
        self.assertEqual(eng_cn.set_mode(fake_cn, DimmingState.HIGH, Deadline(3000), OpStats()).state, DimmingState.HIGH)

        # Unrecognized EDID model blocked with 0 writes
        fake_unk = FakeMonitor(2002)
        fake_unk.edid_model = "XMI9999"
        eng_unk = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
        )
        with self.assertRaises(FirmwareNotVerifiedException):
            eng_unk.set_mode(fake_unk, DimmingState.HIGH, Deadline(3000), OpStats())
        self.assertEqual(fake_unk.reg_write_attempts, 0)

    # ------------------------------------------------------------------
    # 15. OSD-Off Backlight Mode Handoff (In-Process + Cross-Invocation CLI)
    # ------------------------------------------------------------------
    def test_15_osd_off_backlight_mode_handoff(self) -> None:
        # Exact 11-point firmware LUT verification
        expected_lut = (0x10, 0x1F, 0x2E, 0x48, 0x60, 0x7A, 0x94, 0xAE, 0xC8, 0xE2, 0xFF)
        for idx, val in enumerate(expected_lut):
            self.assertEqual(DdcCommandPolicy.compute_ld_global_strength(idx * 10), val)
        self.assertEqual(DdcCommandPolicy.compute_ld_global_strength(-5), 0x10)
        self.assertEqual(DdcCommandPolicy.compute_ld_global_strength(55), 0x87)
        self.assertEqual(DdcCommandPolicy.compute_ld_global_strength(120), 0xFF)

        # OSD-Off monitor (0x042C=0xF1 bit2=0, stale SC2E_4B=0xFF, Brightness=50)
        fake_off = FakeMonitor(2101)
        fake_off.vcp_brightness = 50
        fake_off.write_drop_rate = 0.25
        fake_off.stale_mode = FakeStaleMode.REPLAY_LAST_REPLY
        fake_off.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1
        fake_off.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0xFF

        eng_off = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
        )
        s_high = eng_off.set_mode(fake_off, DimmingState.HIGH, Deadline(5000), OpStats())
        self.assertEqual(s_high.state, DimmingState.HIGH)
        self.assertEqual(fake_off.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0x7A)
        self.assertEqual(fake_off.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF5)

        s_med = eng_off.set_mode(fake_off, DimmingState.MEDIUM, Deadline(5000), OpStats())
        self.assertEqual(s_med.state, DimmingState.MEDIUM)
        self.assertEqual(fake_off.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF5)

        s_off = eng_off.set_mode(fake_off, DimmingState.OFF, Deadline(5000), OpStats())
        self.assertEqual(s_off.state, DimmingState.OFF)
        self.assertEqual(fake_off.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF1)

        # Transactional rollback restores RIU 0x042C & SC2E_4B if a subsequent SC2E write fails
        fake_rb = FakeMonitor(2102)
        fake_rb.vcp_brightness = 50
        fake_rb.force_write_fail_address = DdcCommandPolicy.REG_FLOOR2
        fake_rb.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1
        fake_rb.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0xFF

        eng_rb = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
        )
        eng_rb.rollback_budget_ms = 2000
        with self.assertRaises(DdcTimeoutException):
            eng_rb.set_mode(fake_rb, DimmingState.HIGH, Deadline(300), OpStats())
        self.assertEqual(fake_rb.get_exact_hardware_state(), DimmingState.OFF)
        self.assertEqual(fake_rb.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF1)
        self.assertEqual(fake_rb.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0xFF)

        # OSD-On monitor (0x042C=0xF5 bit2=1 already): Off <-> High MUST NOT touch 0x042C or SC2E_4B
        fake_on = FakeMonitor(2103)
        fake_on.vcp_brightness = 100
        fake_on.set_mode_registers_directly(DimmingState.HIGH)
        fake_on.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF5
        fake_on.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0x7A

        eng_on = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
        )
        eng_on.set_mode(fake_on, DimmingState.OFF, Deadline(3000), OpStats())
        self.assertEqual(fake_on.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF5)
        self.assertEqual(fake_on.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0x7A)
        eng_on.set_mode(fake_on, DimmingState.HIGH, Deadline(3000), OpStats())
        self.assertEqual(fake_on.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF5)
        self.assertEqual(fake_on.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0x7A)

        # Cross-invocation CLI state persistence via PwmHandoffStateStore:
        # Process 1 (`high`) flips bit2 -> 1 and records state; Process 2 (`off`) restores bit2 -> 0!
        with tempfile.TemporaryDirectory() as tmpdir:
            store = PwmHandoffStateStore(Path(tmpdir) / "state.json")
            fake_cli = FakeMonitor(2104)
            fake_cli.vcp_brightness = 50
            fake_cli.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1
            fake_cli.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0xFF

            eng1 = DimmingEngine(
                AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep, store
            )
            eng1.set_mode(fake_cli, DimmingState.HIGH, Deadline(3000), OpStats())
            self.assertEqual(fake_cli.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0x7A)
            self.assertEqual(fake_cli.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF5)

            # Brand-new DimmingEngine (simulating separate CLI invocation)
            eng2 = DimmingEngine(
                AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep, store
            )
            eng2.set_mode(fake_cli, DimmingState.OFF, Deadline(3000), OpStats())
            self.assertEqual(fake_cli.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF1)

    # ------------------------------------------------------------------
    # 16. Glitch-Free Staged Transition Invariant (Zero Dark/Bright Flash)
    # ------------------------------------------------------------------
    def test_16_glitch_free_staged_transitions(self) -> None:
        fake = FakeMonitor(2201)
        fake.write_drop_rate = 0.30
        fake.stale_mode = FakeStaleMode.REPLAY_LAST_REPLY
        checked = [0]

        def _check_invariants(addr: int, val: int) -> None:
            checked[0] += 1
            r4a = fake.regs[DdcCommandPolicy.REG_STRENGTH]
            r8c = fake.regs[DdcCommandPolicy.REG_ENABLE]
            r78 = fake.regs[DdcCommandPolicy.REG_GAIN_LO]
            r3e = fake.regs[DdcCommandPolicy.REG_PARAM2]
            r87 = fake.regs[DdcCommandPolicy.REG_FLOOR1]
            r49 = fake.regs[DdcCommandPolicy.REG_FLOOR2]

            enabled = (r8c & 0x40) != 0
            floor_zero = (r87 == 0x00 or r49 == 0x00)
            gain = (r78 >> 4) & 0x0F
            p2 = r3e & 0x0F

            if enabled:
                self.assertTrue(
                    gain >= 8 and p2 >= 1,
                    f"DARK-FLASH VIOLATION: Enable=ON while Gain={gain} Param2={p2} after 0x{addr:08X}=0x{val:02X}",
                )
            if floor_zero:
                self.assertTrue(
                    r4a == 0xFF and enabled and gain >= 8 and p2 >= 1,
                    f"DARK-FLASH VIOLATION: Floor=00 while 4A={r4a:02X} 8C={r8c:02X} 78={r78:02X} 3E={r3e:02X}",
                )

        fake.on_reg_written = _check_invariants
        eng = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
        )
        rng = random.Random(2202)
        modes = (DimmingState.OFF, DimmingState.LOW, DimmingState.MEDIUM, DimmingState.HIGH)
        for _ in range(300):
            target = rng.choice(modes)
            snap = eng.set_mode(fake, target, Deadline(10000), OpStats())
            self.assertEqual(snap.state, target)
            self.assertEqual(fake.get_exact_hardware_state(), target)
        self.assertGreater(checked[0], 700)

        # Part B: OSD-Off bright-flash + dark-flash invariants
        fake_osd_off = FakeMonitor(2203)
        fake_osd_off.vcp_brightness = 50
        fake_osd_off.write_drop_rate = 0.30
        fake_osd_off.stale_mode = FakeStaleMode.REPLAY_LAST_REPLY
        fake_osd_off.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1
        fake_osd_off.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0xFF

        def _check_osd_off(addr: int, val: int) -> None:
            if (fake_osd_off.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] & 0x04) != 0:
                self.assertEqual(
                    fake_osd_off.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH],
                    0x7A,
                    "BRIGHT-FLASH VIOLATION: 0x042C bit2=1 while SC2E_4B still stale!",
                )
            enabled = (fake_osd_off.regs[DdcCommandPolicy.REG_ENABLE] & 0x40) != 0
            floor_zero = (
                fake_osd_off.regs[DdcCommandPolicy.REG_FLOOR1] == 0x00
                or fake_osd_off.regs[DdcCommandPolicy.REG_FLOOR2] == 0x00
            )
            gain = (fake_osd_off.regs[DdcCommandPolicy.REG_GAIN_LO] >> 4) & 0x0F
            if enabled:
                self.assertGreaterEqual(gain, 8)
                self.assertNotEqual(fake_osd_off.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] & 0x04, 0)
            if floor_zero:
                self.assertTrue(
                    enabled and gain >= 8 and (fake_osd_off.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] & 0x04) != 0
                )

        fake_osd_off.on_reg_written = _check_osd_off
        eng_off = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
        )
        for i in range(30):
            target = DimmingState.HIGH if (i % 2 == 0) else DimmingState.OFF
            snap = eng_off.set_mode(fake_osd_off, target, Deadline(10000), OpStats())
            self.assertEqual(snap.state, target)
        self.assertEqual(fake_osd_off.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF1)

    # ------------------------------------------------------------------
    # 17. CLI Commands, JSON Schema, & Exit Codes (0, 2, 3, 4, 5, 6)
    # ------------------------------------------------------------------
    def test_17_cli_commands_json_and_exit_codes(self) -> None:
        settings = CliSettings()

        # Exit 2: usage / unknown command / unknown option
        self.assertEqual(run_cli(["boguscmd"], settings, None, io.StringIO(), io.StringIO()), 2)
        self.assertEqual(run_cli(["status", "--unknown"], settings, None, io.StringIO(), io.StringIO()), 2)
        self.assertEqual(run_cli([], settings, None, io.StringIO(), io.StringIO()), 2)

        # Exit 0: --help
        self.assertEqual(run_cli(["--help"], settings, None, io.StringIO(), io.StringIO()), 0)

        # Exit 0: probe, probe --json, status, high, medium, low, off, toggle
        fake = FakeMonitor(1601)
        with SessionManager(
            lambda: fake,
            lambda allow: DimmingEngine(
                AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, allow, _no_sleep
            ),
            use_cross_process_lock=False,
        ) as mgr:
            p_out, p_err = io.StringIO(), io.StringIO()
            self.assertEqual(run_cli(["probe"], settings, mgr, p_out, p_err), 0)
            self.assertEqual(fake.reg_write_attempts, 0)
            p_text = p_out.getvalue()
            self.assertIn("MST9U5_PanelCMIM236HGJ_L21", p_text)
            self.assertIn("PASS (writes permitted)", p_text)
            self.assertIn("BL Mode/Str : RIU_042C=0xF5 (bit2=1, LD-SPI) SC2E_4B=0xFF", p_text)

            j_out, j_err = io.StringIO(), io.StringIO()
            self.assertEqual(run_cli(["probe", "--json"], settings, mgr, j_out, j_err), 0)
            self.assertEqual(fake.reg_write_attempts, 0)
            parsed = json.loads(j_out.getvalue())
            self.assertTrue(parsed["success"])
            self.assertEqual(parsed["exitCode"], 0)
            self.assertEqual(parsed["gate"]["panelId"], "MST9U5_PanelCMIM236HGJ_L21")
            self.assertEqual(parsed["gate"]["vcpC8"], "0x5605")
            self.assertEqual(parsed["backlight"]["mode"], "LD-SPI")

            for cmd, expected_state in (
                ("high", DimmingState.HIGH),
                ("medium", DimmingState.MEDIUM),
                ("low", DimmingState.LOW),
                ("off", DimmingState.OFF),
                ("toggle", DimmingState.HIGH),
                ("toggle", DimmingState.OFF),
            ):
                out_buf = io.StringIO()
                self.assertEqual(run_cli([cmd], settings, mgr, out_buf, io.StringIO()), 0)
                self.assertEqual(fake.get_exact_hardware_state(), expected_state)

        # Exit 3: MonitorNotFound
        with SessionManager(
            lambda: (_ for _ in ()).throw(MonitorNotFoundException("Not connected")),
            lambda allow: DimmingEngine(
                AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, allow, _no_sleep
            ),
            use_cross_process_lock=False,
        ) as mgr_nf:
            j_nf = io.StringIO()
            self.assertEqual(run_cli(["status", "--json"], settings, mgr_nf, j_nf, io.StringIO()), 3)
            self.assertEqual(json.loads(j_nf.getvalue())["exitCode"], 3)

        # Exit 4: FirmwareNotVerified (0 writes!)
        fake_bad = FakeMonitor(1602)
        fake_bad.vcp_fd = 0x1234
        with SessionManager(
            lambda: fake_bad,
            lambda allow: DimmingEngine(
                AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, allow, _no_sleep
            ),
            use_cross_process_lock=False,
        ) as mgr_bad:
            self.assertEqual(run_cli(["high"], settings, mgr_bad, io.StringIO(), io.StringIO()), 4)
            self.assertEqual(fake_bad.reg_write_attempts, 0)

        # Exit 5: Protocol / Timeout error
        faulting = _FaultingSession(FakeMonitor(1603))
        faulting.throw_protocol_error = True
        with SessionManager(
            lambda: faulting,
            lambda allow: DimmingEngine(
                AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, allow, _no_sleep
            ),
            use_cross_process_lock=False,
        ) as mgr_proto:
            self.assertEqual(run_cli(["status"], settings, mgr_proto, io.StringIO(), io.StringIO()), 5)

        # Exit 6: PartialState error
        self.assertEqual(exit_code_for_error(OperationErrorKind.PARTIAL_STATE), 6)
        fake_hang = FakeMonitor(1604)
        fake_hang.hang_after_reg_write_count = 2

        def _short_rb_engine(allow: bool) -> DimmingEngine:
            eng = DimmingEngine(
                AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, allow, _no_sleep
            )
            eng.rollback_budget_ms = 30
            eng.post_rollback_measure_budget_ms = 20
            return eng

        with SessionManager(lambda: fake_hang, _short_rb_engine, use_cross_process_lock=False) as mgr_part:
            self.assertEqual(run_cli(["high"], settings, mgr_part, io.StringIO(), io.StringIO()), 6)

    def test_21_security_runtime_dir_and_explicit_bus_guard(self) -> None:
        from unittest import mock
        from xiaomi_dimming import backend as backend_mod
        from xiaomi_dimming.backend import LinuxI2cSession, get_runtime_dir

        # A. Missing XDG_RUNTIME_DIR must NEVER fall back to world-writable /tmp
        with tempfile.TemporaryDirectory() as td:
            cache_home = Path(td) / "cache"
            cache_home.mkdir(mode=0o700)
            env = {k: v for k, v in os.environ.items() if k not in ("XDG_RUNTIME_DIR", "XDG_CACHE_HOME")}
            env["XDG_CACHE_HOME"] = str(cache_home)
            with mock.patch.dict(os.environ, env, clear=True):
                rdir = get_runtime_dir()
                self.assertEqual(rdir, cache_home / "xiaomi-dimming" / "run")
                self.assertFalse(str(rdir).startswith("/tmp/xiaomi-dimming-"))
                self.assertEqual(os.lstat(str(rdir)).st_mode & 0o077, 0)

            # B. Symlinked XDG_RUNTIME_DIR must be rejected in favor of private cache dir
            real_target = Path(td) / "real"
            real_target.mkdir(mode=0o700)
            sym_xdg = Path(td) / "sym_xdg"
            os.symlink(str(real_target), str(sym_xdg))
            env["XDG_RUNTIME_DIR"] = str(sym_xdg)
            with mock.patch.dict(os.environ, env, clear=True):
                rdir_sym = get_runtime_dir()
                self.assertEqual(rdir_sym, cache_home / "xiaomi-dimming" / "run")

        # C. --bus /dev/i2c-99 pointing to a non-display SMBus must refuse WITHOUT probing I2C 0x50
        with mock.patch.object(backend_mod, "_inspect_i2c_sysfs", return_value=(False, "Linux", "")), \
             mock.patch.object(LinuxI2cSession, "read_edid_readonly") as mock_edid:
            sess, diag = LinuxI2cSession.try_open(explicit_bus="/dev/i2c-99")
            self.assertIsNone(sess)
            self.assertIn("Refusing to probe non-display I2C bus", diag)
            mock_edid.assert_not_called()


if __name__ == "__main__":
    unittest.main(verbosity=2)
