"""Headless unit tests for pure-stdlib Wayland HDR wire parser, SDR/HDR Enforce memory,
HDR SC2E_4B = 0xFF peak-brightness protection, and Enforce-OFF HDR->SDR PWM restore.
"""

from __future__ import annotations

import base64
import os
import struct
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from typing import List, Tuple

_LINUX_DIR = os.path.dirname(os.path.dirname(os.path.realpath(__file__)))
if _LINUX_DIR not in sys.path:
    sys.path.insert(0, _LINUX_DIR)

from tests.fake_monitor import FakeMonitor
from xiaomi_dimming.backend import DimmingEngine, PwmHandoffStateStore, SessionManager
from xiaomi_dimming.cli import CliSettings
from xiaomi_dimming.gui_core import AutostartManager, TrayController, save_cli_settings
from xiaomi_dimming.protocol import (
    AdaptiveProbeOrPrimeBufferPrimer,
    DdcCommandPolicy,
    Deadline,
    DimmingState,
    KnownFirmware,
    OpStats,
)
from xiaomi_dimming.wayland_hdr import (
    KDE_OUT_EVT_DONE,
    KDE_OUT_EVT_EDID,
    KDE_OUT_EVT_HIGH_DYNAMIC_RANGE,
    KDE_OUT_EVT_NAME,
    WL_DISPLAY_EVT_DELETE_ID,
    WL_DISPLAY_ID,
    WL_OUTPUT_EVT_DONE,
    WL_OUTPUT_EVT_GEOMETRY,
    WL_OUTPUT_EVT_NAME,
    WL_REGISTRY_EVT_GLOBAL,
    WL_REGISTRY_ID,
    WP_CM_OUT_EVT_IMAGE_DESCRIPTION_CHANGED,
    WP_IMG_DESC_EVT_READY,
    WP_IMG_INFO_EVT_DONE,
    WP_IMG_INFO_EVT_LUMINANCES,
    WP_IMG_INFO_EVT_TF_NAMED,
    WaylandWireParser,
    build_wl_message,
    pack_wl_string,
)


def _no_sleep(_ms: int) -> None:
    pass


def _parse_client_messages(raw: bytes) -> List[Tuple[int, int, bytes]]:
    out = []
    off = 0
    while off + 8 <= len(raw):
        obj_id, size_op = struct.unpack_from("<II", raw, off)
        size = size_op >> 16
        op = size_op & 0xFFFF
        out.append((obj_id, op, raw[off + 8 : off + size]))
        off += size
    return out


class WaylandHdrAndEnforceTests(unittest.TestCase):
    def test_01_wayland_wp_color_manager_v1_wire_parser(self) -> None:
        events: List[Tuple[bool, str]] = []
        parser = WaylandWireParser(
            target_connector="HDMI-A-1",
            on_hdr_changed=lambda is_hdr, name: events.append((is_hdr, name)),
        )
        tx0 = parser.start_handshake()
        msgs0 = _parse_client_messages(tx0)
        # Should send get_registry(2) + sync(3)
        self.assertEqual(msgs0[0][0], WL_DISPLAY_ID)
        self.assertEqual(msgs0[1][0], WL_DISPLAY_ID)
        sync_id = struct.unpack("<I", msgs0[1][2])[0]

        # Server advertises wp_color_manager_v1 (global 47), eDP-1 wl_output (global 80), HDMI-A-1 wl_output (global 82)
        srv = b"".join((
            build_wl_message(WL_REGISTRY_ID, WL_REGISTRY_EVT_GLOBAL, struct.pack("<I", 47) + pack_wl_string("wp_color_manager_v1") + struct.pack("<I", 3)),
            build_wl_message(WL_REGISTRY_ID, WL_REGISTRY_EVT_GLOBAL, struct.pack("<I", 80) + pack_wl_string("wl_output") + struct.pack("<I", 4)),
            build_wl_message(WL_REGISTRY_ID, WL_REGISTRY_EVT_GLOBAL, struct.pack("<I", 82) + pack_wl_string("wl_output") + struct.pack("<I", 4)),
            build_wl_message(sync_id, 0, struct.pack("<I", 1)),
        ))
        tx1 = parser.feed(srv)
        self.assertEqual(parser.active_protocol, "wp_color_manager_v1")

        # Identify bound wl_output IDs & cm_output / img_desc IDs from client's bind & get_output messages
        bound_outputs = []
        img_descs = []
        cm_outs = []
        for obj_id, op, payload in _parse_client_messages(tx1):
            if obj_id == WL_REGISTRY_ID and op == 0:
                gname = struct.unpack_from("<I", payload, 0)[0]
                if gname in (80, 82):
                    # Last 4 bytes are new_id
                    bound_outputs.append((gname, struct.unpack_from("<I", payload, len(payload) - 4)[0]))
            elif op == 1 and len(payload) == 8:
                cm_out_id, out_id = struct.unpack("<II", payload)
                cm_outs.append((cm_out_id, out_id))
            elif op == 1 and len(payload) == 4:
                img_descs.append((obj_id, struct.unpack("<I", payload)[0]))

        out_map = dict(bound_outputs)
        edp_id, hdmi_id = out_map[80], out_map[82]
        cm_for_hdmi = [c for c, o in cm_outs if o == hdmi_id][0]
        img_for_hdmi = [imd for c, imd in img_descs if c == cm_for_hdmi][0]

        # Server sends wl_output names + initial SDR image description (gamma22 = 2) for HDMI-A-1
        tx2 = parser.feed(b"".join((
            build_wl_message(edp_id, WL_OUTPUT_EVT_NAME, pack_wl_string("eDP-1")),
            build_wl_message(edp_id, WL_OUTPUT_EVT_DONE),
            build_wl_message(hdmi_id, WL_OUTPUT_EVT_NAME, pack_wl_string("HDMI-A-1")),
            build_wl_message(hdmi_id, WL_OUTPUT_EVT_GEOMETRY, struct.pack("<iiiii", 0, 0, 600, 340, 0) + pack_wl_string("Xiaomi") + pack_wl_string("G Pro 27i") + struct.pack("<i", 0)),
            build_wl_message(hdmi_id, WL_OUTPUT_EVT_DONE),
            build_wl_message(img_for_hdmi, WP_IMG_DESC_EVT_READY, struct.pack("<I", 10)),
        )))
        # Client requested get_information(info_id)
        info_id = [struct.unpack("<I", pl)[0] for oid, op, pl in _parse_client_messages(tx2) if oid == img_for_hdmi and op == 1][0]

        # Complete SDR info (tf_named=2 gamma22, max_lum==ref_lum==200)
        parser.feed(b"".join((
            build_wl_message(info_id, WP_IMG_INFO_EVT_TF_NAMED, struct.pack("<I", 2)),
            build_wl_message(info_id, WP_IMG_INFO_EVT_LUMINANCES, struct.pack("<III", 100, 200, 200)),
            build_wl_message(info_id, WP_IMG_INFO_EVT_DONE),
            build_wl_message(WL_DISPLAY_ID, WL_DISPLAY_EVT_DELETE_ID, struct.pack("<I", img_for_hdmi)),
        )))
        self.assertEqual(parser.current_is_hdr, False)
        self.assertEqual(events, [(False, "HDMI-A-1")])

        # Now compositor toggles HDR ON -> image_description_changed -> st2084_pq (11)
        tx3 = parser.feed(build_wl_message(cm_for_hdmi, WP_CM_OUT_EVT_IMAGE_DESCRIPTION_CHANGED))
        img2_id = [struct.unpack("<I", pl)[0] for oid, op, pl in _parse_client_messages(tx3) if oid == cm_for_hdmi and op == 1][0]
        # Verify freed object ID was recycled!
        self.assertEqual(img2_id, img_for_hdmi)

        tx4 = parser.feed(build_wl_message(img2_id, WP_IMG_DESC_EVT_READY, struct.pack("<I", 11)))
        info2_id = [struct.unpack("<I", pl)[0] for oid, op, pl in _parse_client_messages(tx4) if oid == img2_id and op == 1][0]
        parser.feed(b"".join((
            build_wl_message(info2_id, WP_IMG_INFO_EVT_TF_NAMED, struct.pack("<I", 11)),  # st2084_pq
            build_wl_message(info2_id, WP_IMG_INFO_EVT_LUMINANCES, struct.pack("<III", 50, 1000, 200)),
            build_wl_message(info2_id, WP_IMG_INFO_EVT_DONE),
        )))
        self.assertEqual(parser.current_is_hdr, True)
        self.assertEqual(events, [(False, "HDMI-A-1"), (True, "HDMI-A-1")])

    def test_02_wayland_kde_output_device_v2_fallback_parser(self) -> None:
        events: List[Tuple[bool, str]] = []
        parser = WaylandWireParser(
            target_connector="",
            on_hdr_changed=lambda is_hdr, name: events.append((is_hdr, name)),
        )
        tx0 = parser.start_handshake()
        sync_id = struct.unpack("<I", _parse_client_messages(tx0)[1][2])[0]

        # Compositor advertises kde_output_device_v2 (no wp_color_manager_v1)
        tx1 = parser.feed(b"".join((
            build_wl_message(WL_REGISTRY_ID, WL_REGISTRY_EVT_GLOBAL, struct.pack("<I", 12) + pack_wl_string("kde_output_device_v2") + struct.pack("<I", 16)),
            build_wl_message(sync_id, 0, struct.pack("<I", 1)),
        )))
        self.assertEqual(parser.active_protocol, "kde_output_device_v2")
        kde_out_id = [struct.unpack_from("<I", pl, len(pl) - 4)[0] for oid, op, pl in _parse_client_messages(tx1) if oid == WL_REGISTRY_ID and op == 0][0]

        # Build valid XMI27B2 EDID base64
        edid = bytearray(128)
        edid[:12] = bytes((0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x61, 0xA9, 0xB2, 0x27))
        b64_edid = base64.b64encode(bytes(edid)).decode("ascii")

        parser.feed(b"".join((
            build_wl_message(kde_out_id, KDE_OUT_EVT_NAME, pack_wl_string("DP-1")),
            build_wl_message(kde_out_id, KDE_OUT_EVT_EDID, pack_wl_string(b64_edid)),
            build_wl_message(kde_out_id, KDE_OUT_EVT_HIGH_DYNAMIC_RANGE, struct.pack("<I", 0)),
            build_wl_message(kde_out_id, KDE_OUT_EVT_DONE),
        )))
        self.assertEqual(events, [(False, "DP-1")])

        parser.feed(b"".join((
            build_wl_message(kde_out_id, KDE_OUT_EVT_HIGH_DYNAMIC_RANGE, struct.pack("<I", 1)),
            build_wl_message(kde_out_id, KDE_OUT_EVT_DONE),
        )))
        self.assertEqual(events, [(False, "DP-1"), (True, "DP-1")])

    def test_03_hdr_sc2e_4b_always_0xff_in_osd_off(self) -> None:
        # Monitor in OSD-Off (RIU 0x042C = 0xF1 bit2=0) at 20% SDR brightness (VCP 0x10 = 20 -> LUT 0x2E)
        fake = FakeMonitor(4101)
        fake.vcp_brightness = 20
        fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1
        fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0xFF

        eng = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
        )
        # 1. In SDR: SC2E_4B must sync to 20% LUT (0x2E)
        eng.set_mode(fake, DimmingState.HIGH, Deadline(5000), OpStats(), is_hdr=False)
        self.assertEqual(fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0x2E)
        self.assertEqual(fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF5)

        # 2. Switching to HDR while already in pwm_handoff: MUST force SC2E_4B = 0xFF (100% HDR peak!)
        eng.set_mode(fake, DimmingState.HIGH, Deadline(5000), OpStats(), is_hdr=True)
        self.assertEqual(fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0xFF)

        # 3. Entering HDR directly from OSD-Off (0x042C=0xF1, stale SC2E_4B=0x2E, VCP 0x10=20):
        #    MUST force SC2E_4B = 0xFF (NEVER dim HDR with SDR's 20% brightness!)
        eng.set_mode(fake, DimmingState.OFF, Deadline(5000), OpStats(), is_hdr=False)
        self.assertEqual(fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF1)
        fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0x2E
        eng.set_mode(fake, DimmingState.HIGH, Deadline(5000), OpStats(), is_hdr=True)
        self.assertEqual(fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0xFF)
        self.assertEqual(fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF5)

    def test_04_separate_sdr_hdr_enforce_memory_and_diagnostics(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            cfg_path = Path(tmp) / "config.txt"
            settings = CliSettings(
                enforce_mode=True,
                desired_mode=DimmingState.LOW,
                desired_mode_sdr=DimmingState.LOW,
                desired_mode_hdr=DimmingState.HIGH,
            )
            save_cli_settings(settings, cfg_path)
            reloaded = CliSettings.load(cfg_path)
            self.assertEqual(reloaded.desired_mode_sdr, DimmingState.LOW)
            self.assertEqual(reloaded.desired_mode_hdr, DimmingState.HIGH)

            fake = FakeMonitor(4201)
            fake.vcp_brightness = 20
            fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1
            mgr = SessionManager(
                lambda: fake,
                lambda allow: DimmingEngine(
                    AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, allow, _no_sleep
                ),
                use_cross_process_lock=False,
            )
            ctrl = TrayController(
                manager=mgr,
                settings=reloaded,
                autostart=AutostartManager(Path(tmp) / "autostart"),
                backend_name="TestWayland",
                settings_path=cfg_path,
            )
            try:
                # Initial SDR notification + startup warm_status enforces SDR=Low
                ctrl.on_hdr_state_changed(False, "HDMI-A-1", "wp_color_manager_v1", delay_sec=0.0)
                ctrl.request_warm_status(allow_enforce=True)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.LOW)
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0x2E)

                # Simulate HDR ON (monitor resets LD to Off, Enforce applies HDR=High + SC2E_4B=0xFF!)
                fake.set_mode_registers_directly(DimmingState.OFF)
                fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1
                ctrl.on_hdr_state_changed(True, "HDMI-A-1", "wp_color_manager_v1", delay_sec=0.0)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.HIGH)
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0xFF)

                # Verify Copy Diagnostics prints Active=HDR
                diag_ev = threading.Event()
                diag_out: List[str] = []
                ctrl.request_diagnostics(lambda t: (diag_out.append(t), diag_ev.set()))
                self.assertTrue(diag_ev.wait(5.0))
                self.assertIn("Active=HDR", diag_out[0])

                # Simulate HDR OFF -> Enforce applies SDR=Low (never overwrote SDR preference!)
                fake.set_mode_registers_directly(DimmingState.OFF)
                fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1
                ctrl.on_hdr_state_changed(False, "HDMI-A-1", "wp_color_manager_v1", delay_sec=0.0)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.LOW)
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0x2E)

                # Verify Copy Diagnostics prints Active=SDR and both SDR/HDR preferences preserved
                diag_ev2 = threading.Event()
                diag_out2: List[str] = []
                ctrl.request_diagnostics(lambda t: (diag_out2.append(t), diag_ev2.set()))
                self.assertTrue(diag_ev2.wait(5.0))
                self.assertIn("Active=SDR", diag_out2[0])
                self.assertIn("SDR=Low, HDR=High", diag_out2[0])
            finally:
                ctrl.shutdown()

    def test_05_enforce_off_hdr_exit_restores_pwm_only_when_handoff_active(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            fake = FakeMonitor(4301)
            fake.vcp_brightness = 20
            fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1  # OSD-Off
            mgr = SessionManager(
                lambda: fake,
                lambda allow: DimmingEngine(
                    AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, allow, _no_sleep
                ),
                use_cross_process_lock=False,
            )
            ctrl = TrayController(
                manager=mgr,
                settings=CliSettings(enforce_mode=False),
                autostart=AutostartManager(Path(tmp) / "autostart"),
                backend_name="TestWayland",
                settings_path=Path(tmp) / "config.txt",
            )
            try:
                # Start in HDR with user manually enabling High (sets pwm_handoff active, 0x042C=0xF5, SC2E_4B=0xFF)
                ctrl.on_hdr_state_changed(True, "HDMI-A-1", "wp_color_manager_v1", delay_sec=0.0)
                ctrl.request_set_mode(DimmingState.HIGH)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF5)
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0xFF)

                # Subcase 1: Monitor keeps SC2E=HIGH on HDR -> SDR -> SC2E_4B MUST sync down to 0x2E (20% SDR)
                ctrl.on_hdr_state_changed(False, "HDMI-A-1", "wp_color_manager_v1", delay_sec=0.0)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0x2E)

                # Subcase 2: Re-enter HDR -> High (0xFF), then monitor resets SC2E->OFF on HDR -> SDR exit ->
                # MUST restore RIU 0x042C bit 2 -> 0 (0xF1) and clear pwm_handoff!
                ctrl.on_hdr_state_changed(True, "HDMI-A-1", "wp_color_manager_v1", delay_sec=0.0)
                ctrl.request_set_mode(DimmingState.HIGH)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0xFF)
                fake.set_mode_registers_directly(DimmingState.OFF)
                ctrl.on_hdr_state_changed(False, "HDMI-A-1", "wp_color_manager_v1", delay_sec=0.0)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF1)

                # Subsequent SDR -> HDR with Enforce OFF must issue ZERO I2C writes!
                writes_before = fake.reg_write_attempts
                ctrl.on_hdr_state_changed(True, "HDMI-A-1", "wp_color_manager_v1", delay_sec=0.0)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.reg_write_attempts, writes_before)
            finally:
                ctrl.shutdown()

    def test_06_osd_off_sdr_off_hdr_high_and_sdr_high_brightness_roundtrip(self) -> None:
        """Reproduces exact live OSD-Off @ 20% brightness bugs:
        Case A: SDR=Off, HDR=High. Monitor resets SC2E->Off on HDR->SDR while leaving
                RIU 0x042C=0xF5 & SC2E_4B=0xFF. Enforce MUST restore 0x042C->0xF1!
        Case B: SDR=High, HDR=High. Monitor keeps SC2E=High on HDR->SDR while leaving
                SC2E_4B=0xFF. Enforce MUST sync SC2E_4B->0x2E (20% SDR LUT)!
        """
        with tempfile.TemporaryDirectory() as tmp:
            cfg_path = Path(tmp) / "config.txt"
            state_store = PwmHandoffStateStore(Path(tmp) / "state.json")
            fake = FakeMonitor(4401)
            fake.vcp_brightness = 20
            fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1
            fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH] = 0xFF

            mgr = SessionManager(
                session_factory=lambda: fake,
                engine_factory=lambda allow: DimmingEngine(
                    AdaptiveProbeOrPrimeBufferPrimer(),
                    KnownFirmware.VERIFIED_PROFILES,
                    allow,
                    _no_sleep,
                    pwm_state_store=state_store,
                ),
                use_cross_process_lock=False,
                pwm_state_store=state_store,
            )
            settings = CliSettings(
                enforce_mode=True,
                desired_mode=DimmingState.OFF,
                desired_mode_sdr=DimmingState.OFF,
                desired_mode_hdr=DimmingState.HIGH,
            )
            ctrl = TrayController(
                manager=mgr,
                settings=settings,
                autostart=AutostartManager(Path(tmp) / "autostart"),
                backend_name="TestWayland",
                settings_path=cfg_path,
            )
            try:
                # Start in SDR (Off, 0x042C=0xF1)
                ctrl.on_hdr_state_changed(False, "HDMI-A-1", "wp_color_manager_v1", delay_sec=0.0)
                ctrl.request_warm_status(allow_enforce=True)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF1)

                # Case A1: Switch to HDR -> Enforce enables High + SC2E_4B=0xFF + 0x042C=0xF5
                ctrl.on_hdr_state_changed(True, "HDMI-A-1", "wp_color_manager_v1", delay_sec=0.0)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.HIGH)
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF5)
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0xFF)

                # Case A2: Switch back to SDR; monitor firmware resets SC2E->Off but leaves 0x042C=0xF5 & 4B=0xFF!
                fake.set_mode_registers_directly(DimmingState.OFF)
                ctrl.on_hdr_state_changed(False, "HDMI-A-1", "wp_color_manager_v1", delay_sec=0.0)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.OFF)
                self.assertEqual(
                    fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO],
                    0xF1,
                    "HDR->SDR with desired_sdr=Off MUST restore RIU 0x042C=0xF1 (Global-PWM at 20%)",
                )

                # Case B1: User switches SDR to High (20% LUT 0x2E, 0x042C=0xF5)
                ctrl.request_set_mode(DimmingState.HIGH)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0x2E)
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO], 0xF5)

                # Case B2: Switch to HDR (monitor keeps SC2E=High) -> MUST sync SC2E_4B -> 0xFF!
                ctrl.on_hdr_state_changed(True, "HDMI-A-1", "wp_color_manager_v1", delay_sec=0.0)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0xFF)

                # Case B3: Switch back to SDR (monitor keeps SC2E=High & 4B=0xFF) -> MUST sync SC2E_4B -> 0x2E!
                ctrl.on_hdr_state_changed(False, "HDMI-A-1", "wp_color_manager_v1", delay_sec=0.0)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(
                    fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH],
                    0x2E,
                    "HDR->SDR with desired_sdr=High MUST sync SC2E_4B back down to 0x2E (20% SDR LUT)",
                )
            finally:
                ctrl.shutdown()

    def test_07_stage3_wayland_hdr_and_lifecycle_fixes(self) -> None:
        from unittest import mock
        from xiaomi_dimming.backend import PwmHandoffStateStore
        from xiaomi_dimming.gui_core import _quote_desktop_exec_arg
        from xiaomi_dimming.protocol import DdcTimeoutException
        from xiaomi_dimming.wayland_hdr import (
            WL_DISPLAY_ID,
            WL_OUTPUT_EVT_DESCRIPTION,
            WL_OUTPUT_EVT_DONE,
            WL_OUTPUT_EVT_NAME,
            WL_REGISTRY_EVT_GLOBAL,
            WL_REGISTRY_ID,
            WP_IMG_DESC_EVT_READY,
            WP_IMG_INFO_EVT_DONE,
            WP_IMG_INFO_EVT_LUMINANCES,
            WP_IMG_INFO_EVT_TF_NAMED,
            _OutputState,
            build_wl_message,
            is_xiaomi_output,
            pack_wl_string,
        )

        # 1. NVIDIA "DisplayPort (~EDID) (/dev/i2c-7)" must match Wayland "DP-1" Xiaomi output (#24)
        xiaomi_dp = _OutputState(global_name=1, name="DP-1", make="Xiaomi", model="G Pro 27i")
        laptop_edp = _OutputState(global_name=2, name="eDP-1", make="BOE", model="Laptop Panel")
        self.assertTrue(is_xiaomi_output(xiaomi_dp, "DisplayPort (~EDID) (/dev/i2c-7)"))
        self.assertFalse(is_xiaomi_output(laptop_edp, "DisplayPort (~EDID) (/dev/i2c-7)"))
        self.assertTrue(is_xiaomi_output(xiaomi_dp, "DP-1 (/dev/i2c-7)"))
        self.assertFalse(is_xiaomi_output(xiaomi_dp, "HDMI-A-1 (/dev/i2c-7)"))

        # 2. Explicit SDR tf_named (gamma22=1 / srgb=9) with high luminance must NOT false-trigger HDR,
        #    AND kde_output_device_v2 announced BEFORE wp_color_manager_v1 must NOT dual-bind (#24)
        events: List[tuple] = []
        parser = WaylandWireParser(
            target_connector="DP-1",
            on_hdr_changed=lambda is_hdr, out_name: events.append((is_hdr, out_name)),
        )
        parser.start_handshake()
        sync_id = parser._init_sync_id
        assert sync_id is not None

        def _reg(gname: int, iface: str, ver: int) -> bytes:
            return build_wl_message(
                WL_REGISTRY_ID, WL_REGISTRY_EVT_GLOBAL,
                struct.pack("<I", gname) + pack_wl_string(iface) + struct.pack("<I", ver),
            )

        # Announce kde_output_device_v2 FIRST, then wl_output, then wp_color_manager_v1, then sync done
        wire = (
            _reg(10, "kde_output_device_v2", 26)
            + _reg(11, "wl_output", 4)
            + _reg(12, "wp_color_manager_v1", 1)
            + build_wl_message(sync_id, 0, struct.pack("<I", 0))
        )
        parser.feed(wire)
        self.assertEqual(parser.active_protocol, "wp_color_manager_v1")
        self.assertEqual(len(parser._kde_outputs), 0, "Must not dual-bind kde_output_device_v2")

        out_id = next(iter(parser._wl_outputs.keys()))
        img_id = next(iter(parser._img_descs.keys()))
        parser.feed(
            build_wl_message(out_id, WL_OUTPUT_EVT_NAME, pack_wl_string("DP-1"))
            + build_wl_message(out_id, WL_OUTPUT_EVT_DESCRIPTION, pack_wl_string("Xiaomi G Pro 27i"))
            + build_wl_message(out_id, WL_OUTPUT_EVT_DONE)
            + build_wl_message(img_id, WP_IMG_DESC_EVT_READY)
        )
        info_id = next(iter(parser._img_infos.keys()))
        # SDR output: tf_named=2 (gamma22) with max_lum == ref_lum (203/203) -> MUST be SDR (False).
        parser.feed(
            build_wl_message(info_id, WP_IMG_INFO_EVT_TF_NAMED, struct.pack("<I", 2))
            + build_wl_message(info_id, WP_IMG_INFO_EVT_LUMINANCES, struct.pack("<III", 0, 203, 203))
            + build_wl_message(info_id, WP_IMG_INFO_EVT_DONE)
        )
        self.assertEqual(parser.current_is_hdr, False)
        self.assertEqual(events[-1], (False, "DP-1"))

        # KDE Plasma 6.3+ HDR output: tf_named=2 (gamma22) with extended HDR headroom (1000/203) -> MUST be HDR (True)!
        cm_out_id = next(iter(parser._cm_outs.keys()))
        parser.feed(build_wl_message(cm_out_id, 0))  # image_description_changed
        img_id2 = next(iter(parser._img_descs.keys()))
        parser.feed(build_wl_message(img_id2, WP_IMG_DESC_EVT_READY))
        info_id2 = next(iter(parser._img_infos.keys()))
        parser.feed(
            build_wl_message(info_id2, WP_IMG_INFO_EVT_TF_NAMED, struct.pack("<I", 2))
            + build_wl_message(info_id2, WP_IMG_INFO_EVT_LUMINANCES, struct.pack("<III", 0, 1000, 203))
            + build_wl_message(info_id2, WP_IMG_INFO_EVT_DONE)
        )
        self.assertEqual(parser.current_is_hdr, True)
        self.assertEqual(events[-1], (True, "DP-1"))

        # 3. Default desired_mode_hdr is UNKNOWN; entering HDR with enforce_mode=True + pwm_handoff
        #    resyncs SC2E_4B=0xFF without mutating desired_mode_hdr (#26) + X11 defaults is_hdr=False
        self.assertEqual(CliSettings().desired_mode_hdr, DimmingState.UNKNOWN)
        with tempfile.TemporaryDirectory() as tmp:
            cfg_path = Path(tmp) / "config.txt"
            state_path = Path(tmp) / "state.json"
            store = PwmHandoffStateStore(state_path)
            fake = FakeMonitor(4701)
            fake.vcp_brightness = 20
            fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1  # OSD-Off

            def _make_eng(allow: bool) -> DimmingEngine:
                return DimmingEngine(
                    AdaptiveProbeOrPrimeBufferPrimer(),
                    KnownFirmware.VERIFIED_PROFILES,
                    allow,
                    _no_sleep,
                    pwm_state_store=store,
                )

            mgr = SessionManager(
                lambda: fake, _make_eng, use_cross_process_lock=False, pwm_state_store=store
            )
            env_x11 = {k: v for k, v in os.environ.items() if k != "WAYLAND_DISPLAY"}
            with mock.patch.dict(os.environ, env_x11, clear=True):
                ctrl = TrayController(
                    manager=mgr,
                    settings=CliSettings(enforce_mode=True, desired_mode_sdr=DimmingState.HIGH),
                    autostart=AutostartManager(Path(tmp) / "autostart"),
                    backend_name="TestStage3",
                    settings_path=cfg_path,
                )
            try:
                self.assertIs(ctrl.is_hdr, False, "X11 (no WAYLAND_DISPLAY) must default is_hdr=False")
                # Enable High in SDR -> arms pwm_handoff (0x042C=0xF5, SC2E_4B=0x2E)
                ctrl.request_set_mode(DimmingState.HIGH)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0x2E)
                self.assertTrue(mgr.is_pwm_handoff_active())

                # Enter HDR while desired_mode_hdr == UNKNOWN -> resyncs SC2E_4B=0xFF, preserves UNKNOWN!
                ctrl.on_hdr_state_changed(True, "DP-1", "wp_color_manager_v1", delay_sec=0.0)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.regs[DdcCommandPolicy.REG_GLOBAL_STRENGTH], 0xFF)
                self.assertEqual(ctrl._settings.desired_mode_hdr, DimmingState.UNKNOWN)

                # Safe state.json clearing (#12/#28): warm_status with 0x042C=0xF5 keeps state.json,
                # warm_status with 0x042C=0xF1 (bit2==0) clears state.json automatically!
                mgr.invalidate("test-keep")
                mgr.warm_status()
                self.assertTrue(mgr.is_pwm_handoff_active())

                fake.regs[DdcCommandPolicy.REG_BL_MODE_GPIO] = 0xF1
                mgr.invalidate("test-clear")
                mgr.warm_status()
                self.assertFalse(mgr.is_pwm_handoff_active())

                # One-shot toggle target_override must NOT mutate saved toggle_target (#25/#35)
                ctrl.set_toggle_target(DimmingState.HIGH)
                fake.set_mode_registers_directly(DimmingState.OFF)
                ctrl.request_toggle(target_override=DimmingState.LOW)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.LOW)
                self.assertEqual(ctrl.get_ui_state().toggle_target, DimmingState.HIGH)
            finally:
                ctrl.shutdown()

        # 4. Freedesktop .desktop Exec= double-quote + %% escaping (#28)
        self.assertEqual(_quote_desktop_exec_arg("/usr/bin/xiaomi-dimming-gui"), "/usr/bin/xiaomi-dimming-gui")
        self.assertEqual(
            _quote_desktop_exec_arg("/home/my user/100% bin/app$1"),
            '"/home/my user/100%% bin/app\\$1"',
        )

        # 5. restore_pwm_if_needed must raise on UNKNOWN state (#11)
        fake_unk = FakeMonitor(4702)
        fake_unk.regs[DdcCommandPolicy.REG_STRENGTH] = 0xAA  # Invalid hybrid -> UNKNOWN
        eng_unk = DimmingEngine(
            AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, False, _no_sleep
        )
        eng_unk._set_entered_ld_from_pwm(fake_unk, True)
        with self.assertRaises(DdcTimeoutException):
            eng_unk.restore_pwm_if_needed(fake_unk, Deadline(3000), OpStats())


if __name__ == "__main__":
    unittest.main(verbosity=2)
