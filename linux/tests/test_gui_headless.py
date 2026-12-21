"""Headless-safe unit tests for Linux Tray GUI controller, autostart .desktop, icons, and zipapp builds.

Runs cleanly in headless CI without X11 or Wayland (zero GUI toolkit imports).
"""

from __future__ import annotations

import hashlib
import io
import os
import struct
import sys
import tempfile
import threading
import unittest
import zipfile
from pathlib import Path
from typing import List

_LINUX_DIR = os.path.dirname(os.path.dirname(os.path.realpath(__file__)))
if _LINUX_DIR not in sys.path:
    sys.path.insert(0, _LINUX_DIR)

import build_linux
from tests.fake_monitor import FakeMonitor
from xiaomi_dimming.backend import DimmingEngine, SessionManager
from xiaomi_dimming.cli import CliSettings
from xiaomi_dimming.gui_core import (
    AutostartManager,
    SingleInstanceLock,
    TrayController,
    TrayUiState,
    format_hotkey_guide,
    format_status_header,
    short_connector_name,
)
from xiaomi_dimming.icons import ICON_NAMES, ensure_icon_theme_dir, generate_icon_pngs
from xiaomi_dimming.protocol import (
    AdaptiveProbeOrPrimeBufferPrimer,
    DimmingSnapshot,
    DimmingState,
    KnownFirmware,
)


def _no_sleep(_ms: int) -> None:
    pass


class GuiHeadlessTests(unittest.TestCase):
    def test_01_autostart_desktop_helper(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            autostart_dir = Path(tmp) / "autostart"
            mgr = AutostartManager(autostart_dir=autostart_dir)
            self.assertFalse(mgr.is_enabled())

            desktop_path = mgr.enable("'/home/user/my tools/xiaomi-dimming-linux-gui'")
            self.assertTrue(desktop_path.is_file())
            self.assertTrue(mgr.is_enabled())

            text = desktop_path.read_text(encoding="utf-8")
            self.assertIn("[Desktop Entry]", text)
            self.assertIn("Type=Application", text)
            self.assertIn("Exec='/home/user/my tools/xiaomi-dimming-linux-gui'", text)
            self.assertIn("X-GNOME-Autostart-enabled=true", text)
            self.assertIn("StartupNotify=false", text)

            # Respects Hidden=true
            desktop_path.write_text(text + "Hidden=true\n", encoding="utf-8")
            self.assertFalse(mgr.is_enabled())

            # Re-enable clears Hidden=true, disable removes file
            self.assertTrue(mgr.set_enabled(True, "/usr/local/bin/xiaomi-dimming-linux-gui"))
            self.assertTrue(mgr.is_enabled())
            self.assertFalse(mgr.set_enabled(False))
            self.assertFalse(desktop_path.exists())

    def test_02_single_instance_lock(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            lock_path = Path(tmp) / "gui.lock"
            lock1 = SingleInstanceLock(lock_path)
            lock2 = SingleInstanceLock(lock_path)
            self.assertTrue(lock1.try_acquire())
            self.assertFalse(lock2.try_acquire())
            lock1.release()
            self.assertTrue(lock2.try_acquire())
            lock2.release()

    def test_03_pure_python_tray_icons_valid_png(self) -> None:
        pngs = generate_icon_pngs(size=64)
        self.assertEqual(set(pngs.keys()), {"on", "off", "busy", "error"})
        # All 4 icons are valid 64x64 RGBA PNGs and distinct
        digests = set()
        for kind, raw in pngs.items():
            self.assertTrue(raw.startswith(b"\x89PNG\r\n\x1a\n"), f"{kind} missing PNG magic")
            w, h, bit_depth, color_type = struct.unpack(">IIBB", raw[16:26])
            self.assertEqual((w, h, bit_depth, color_type), (64, 64, 8, 6))
            digests.add(hashlib.sha256(raw).hexdigest())
        self.assertEqual(len(digests), 4)

        with tempfile.TemporaryDirectory() as tmp:
            icon_dir, paths = ensure_icon_theme_dir(Path(tmp) / "icons")
            self.assertTrue(icon_dir.is_dir())
            for kind, name in ICON_NAMES.items():
                self.assertEqual(paths[kind].name, f"{name}.png")
                self.assertTrue(paths[kind].is_file())

    def test_04_formatting_helpers(self) -> None:
        self.assertEqual(short_connector_name("HDMI-A-1 (/dev/i2c-7)"), "HDMI-A-1")
        self.assertEqual(short_connector_name("DisplayPort"), "DisplayPort")

        snap = DimmingSnapshot(DimmingState.OFF, "Intel", "HDMI-A-1 (/dev/i2c-7)", 0, 0, 3, 0x24, 0x80, 0xF5, 0xF5)
        self.assertEqual(format_status_header(snap, False), "OFF · HDMI-A-1 · Intel")
        self.assertEqual(format_status_header(snap, True), "Communicating with monitor...")
        self.assertEqual(format_status_header(snap, False, "Monitor not found"), "ERROR · Monitor not found")

        guide = format_hotkey_guide("xiaomi-dimming-linux toggle")
        self.assertIn("xiaomi-dimming-linux toggle", guide)
        self.assertIn("KDE Plasma", guide)
        self.assertIn("GNOME", guide)

    def test_05_tray_controller_worker_lifecycle_and_debounce(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            cfg_path = Path(tmp) / "config.txt"
            autostart = AutostartManager(Path(tmp) / "autostart")
            fake = FakeMonitor(3101)
            mgr = SessionManager(
                lambda: fake,
                lambda allow: DimmingEngine(
                    AdaptiveProbeOrPrimeBufferPrimer(), KnownFirmware.VERIFIED_PROFILES, allow, _no_sleep
                ),
                use_cross_process_lock=False,
            )
            seen_states: List[TrayUiState] = []
            ctrl = TrayController(
                manager=mgr,
                settings=CliSettings(),
                autostart=autostart,
                backend_name="TestHeadless",
                settings_path=cfg_path,
                on_state_changed=lambda st: seen_states.append(st),
            )
            try:
                # 1. Startup warm_status is strictly read-only (0 writes)
                ctrl.request_warm_status()
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.reg_write_attempts, 0)
                st = ctrl.get_ui_state()
                self.assertEqual(st.icon_kind, "off")
                self.assertEqual(st.current_mode, DimmingState.OFF)
                self.assertEqual(st.status_label, "OFF · FakeDP · FakeGPU")

                # 2. Switch to High -> amber 'on' icon
                ctrl.request_set_mode(DimmingState.HIGH)
                self.assertTrue(ctrl.wait_idle(5.0))
                st = ctrl.get_ui_state()
                self.assertEqual(st.icon_kind, "on")
                self.assertEqual(st.current_mode, DimmingState.HIGH)
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.HIGH)

                # 3. Left-click debounce: immediate second call within 400ms is dropped
                self.assertTrue(ctrl.request_toggle_debounced())
                self.assertFalse(ctrl.request_toggle_debounced())
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.OFF)

                # 4. Change toggle target to Medium (persists to config.txt) and toggle -> Medium
                ctrl.set_toggle_target(DimmingState.MEDIUM)
                reloaded = CliSettings.load(cfg_path)
                self.assertEqual(reloaded.toggle_target, DimmingState.MEDIUM)
                ctrl.request_toggle()
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.MEDIUM)

                # 5. Autostart toggle creates & removes .desktop file
                self.assertTrue(ctrl.set_autostart(True, "/opt/xiaomi-dimming-linux-gui"))
                self.assertTrue(ctrl.get_ui_state().autostart_enabled)
                self.assertFalse(ctrl.set_autostart(False))
                self.assertFalse(ctrl.get_ui_state().autostart_enabled)

                # 6. Diagnostics probe works and includes panel ID & registers
                diag_ev = threading.Event()
                diag_out: List[str] = []
                writes_before = fake.reg_write_attempts
                ctrl.request_diagnostics(lambda txt: (diag_out.append(txt), diag_ev.set()))
                self.assertTrue(diag_ev.wait(5.0))
                self.assertEqual(fake.reg_write_attempts, writes_before)
                self.assertIn("MST9U5_PanelCMIM236HGJ_L21", diag_out[0])
                self.assertIn("RIU_042C=0xF5", diag_out[0])
            finally:
                ctrl.shutdown()

    def test_06_deterministic_cli_and_gui_zipapp_builds(self) -> None:
        pkg_dir = Path(_LINUX_DIR) / "xiaomi_dimming"
        cli_a = build_linux.build_zipapp_bytes(pkg_dir, variant="cli")
        cli_b = build_linux.build_zipapp_bytes(pkg_dir, variant="cli")
        self.assertEqual(cli_a, cli_b)

        gui_a = build_linux.build_zipapp_bytes(pkg_dir, variant="gui")
        gui_b = build_linux.build_zipapp_bytes(pkg_dir, variant="gui")
        self.assertEqual(gui_a, gui_b)

        # CLI bundle must NOT include GUI modules; GUI bundle MUST include them
        with zipfile.ZipFile(io.BytesIO(cli_a)) as zcli:
            cli_names = set(zcli.namelist())
            self.assertNotIn("xiaomi_dimming/gui.py", cli_names)
            self.assertNotIn("xiaomi_dimming/icons.py", cli_names)
            self.assertIn("xiaomi_dimming/protocol.py", cli_names)

        with zipfile.ZipFile(io.BytesIO(gui_a)) as zgui:
            gui_names = set(zgui.namelist())
            self.assertIn("xiaomi_dimming/gui.py", gui_names)
            self.assertIn("xiaomi_dimming/gui_core.py", gui_names)
            self.assertIn("xiaomi_dimming/icons.py", gui_names)
            self.assertIn("xiaomi_dimming/protocol.py", gui_names)

    def test_07_enforce_chosen_mode_wake_recovery(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            cfg_path = Path(tmp) / "config.txt"
            autostart = AutostartManager(Path(tmp) / "autostart")
            fake = FakeMonitor(seed=777)
            fake.set_mode_registers_directly(DimmingState.HIGH)
            mgr = SessionManager(
                session_factory=lambda: fake,
                engine_factory=lambda allow: DimmingEngine(
                    primer=AdaptiveProbeOrPrimeBufferPrimer(),
                    allowed_fingerprints=KnownFirmware.VERIFIED_PROFILES,
                    allow_unknown_firmware=allow,
                    sleep_override=_no_sleep,
                ),
                use_cross_process_lock=False,
            )
            ctrl = TrayController(
                manager=mgr,
                settings=CliSettings(),
                autostart=autostart,
                backend_name="headless-enforce-test",
                settings_path=cfg_path,
            )
            try:
                # 1. Turn LD Off and enable Enforce Chosen Mode (persisted to config.txt)
                ctrl.request_set_mode(DimmingState.OFF)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.OFF)
                self.assertTrue(ctrl.set_enforce_mode(True))

                reloaded = CliSettings.load(cfg_path)
                self.assertTrue(reloaded.enforce_mode)
                self.assertEqual(reloaded.desired_mode, DimmingState.OFF)

                # 2. Simulate monitor waking from DPMS/sleep and reverting back to OSD High
                fake.set_mode_registers_directly(DimmingState.HIGH)
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.HIGH)

                self.assertTrue(ctrl.request_enforce_refresh("ScreenSaverWake", delay_sec=0.0))
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.OFF)
                self.assertEqual(ctrl.get_ui_state().current_mode, DimmingState.OFF)

                # 3. With Enforce Mode OFF, wake refresh is a complete no-op (0 writes)
                self.assertFalse(ctrl.set_enforce_mode(False))
                fake.set_mode_registers_directly(DimmingState.HIGH)
                writes_before = fake.reg_write_attempts
                self.assertFalse(ctrl.request_enforce_refresh("ScreenSaverWake", delay_sec=0.0))
                self.assertEqual(fake.reg_write_attempts, writes_before)
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.HIGH)
            finally:
                ctrl.shutdown()

    def test_08_hotkey_toggle_spam_never_backlogs(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            fake = FakeMonitor(seed=888)
            mgr = SessionManager(
                session_factory=lambda: fake,
                engine_factory=lambda allow: DimmingEngine(
                    primer=AdaptiveProbeOrPrimeBufferPrimer(),
                    allowed_fingerprints=KnownFirmware.VERIFIED_PROFILES,
                    allow_unknown_firmware=allow,
                    sleep_override=_no_sleep,
                ),
                use_cross_process_lock=False,
            )
            ctrl = TrayController(
                manager=mgr,
                settings=CliSettings(),
                autostart=AutostartManager(Path(tmp) / "autostart"),
                backend_name="headless-spam-test",
                settings_path=Path(tmp) / "config.txt",
            )
            try:
                # Spam 30 toggles immediately — only 1 must be accepted, zero backlog!
                accepted = sum(1 for _ in range(30) if ctrl.request_toggle_debounced())
                self.assertEqual(accepted, 1)
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.HIGH)

                # Once idle, another toggle works cleanly
                self.assertTrue(ctrl.request_toggle())
                self.assertTrue(ctrl.wait_idle(5.0))
                self.assertEqual(fake.get_exact_hardware_state(), DimmingState.OFF)
            finally:
                ctrl.shutdown()


if __name__ == "__main__":
    unittest.main(verbosity=2)
