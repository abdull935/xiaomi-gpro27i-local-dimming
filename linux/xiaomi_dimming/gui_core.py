"""Headless-safe GUI controller, autostart .desktop manager, single-instance lock, and helpers.

Zero GUI toolkit imports — safe to run and unit-test in headless CI without a display server.
Reuses SessionManager / DimmingEngine / DdcCommandPolicy from backend.py and protocol.py directly.
"""

from __future__ import annotations

import ctypes
import errno
import fcntl
import gc
import os
import queue
import shlex
import shutil
import subprocess
import sys
import threading
import time
from dataclasses import dataclass
from pathlib import Path
from typing import Callable, Dict, Optional, Tuple

from . import __version__
from .backend import SessionManager, get_runtime_dir
from .cli import CliSettings
from .protocol import DimmingSnapshot, DimmingState, FirmwareGateResult, OperationResult


# =========================================================================
# Config Persistence (Shared with CLI ~/.config/xiaomi-dimming/config.txt)
# =========================================================================

def save_cli_settings(settings: CliSettings, path: Optional[Path] = None) -> None:
    cfg_path = path or CliSettings.default_config_path()
    cfg_path.parent.mkdir(parents=True, exist_ok=True)
    target_str = "medium" if settings.toggle_target == DimmingState.MEDIUM else (
        "low" if settings.toggle_target == DimmingState.LOW else "high"
    )
    lines = [
        f"target={target_str}",
        f"allow_unknown_firmware={'true' if settings.allow_unknown_firmware else 'false'}",
    ]
    tmp = cfg_path.with_suffix(".tmp")
    tmp.write_text("\n".join(lines) + "\n", encoding="utf-8")
    os.replace(tmp, cfg_path)


# =========================================================================
# XDG Autostart (.desktop) Manager
# =========================================================================

class AutostartManager:
    """Manages `~/.config/autostart/xiaomi-dimming.desktop` cleanly."""

    DESKTOP_FILENAME = "xiaomi-dimming.desktop"

    def __init__(self, autostart_dir: Optional[Path] = None) -> None:
        if autostart_dir is not None:
            self._dir = autostart_dir
        else:
            xdg = os.environ.get("XDG_CONFIG_HOME")
            base = Path(xdg) if xdg else (Path.home() / ".config")
            self._dir = base / "autostart"

    @property
    def desktop_path(self) -> Path:
        return self._dir / self.DESKTOP_FILENAME

    def is_enabled(self) -> bool:
        if not self.desktop_path.is_file():
            return False
        try:
            text = self.desktop_path.read_text(encoding="utf-8", errors="ignore")
            for raw_line in text.splitlines():
                line = raw_line.strip().lower()
                if line in ("hidden=true", "x-gnome-autostart-enabled=false"):
                    return False
            return True
        except OSError:
            return False

    @staticmethod
    def format_desktop_entry(exec_command: str) -> str:
        cmd = exec_command.strip()
        return (
            "[Desktop Entry]\n"
            "Type=Application\n"
            "Version=1.0\n"
            "Name=Xiaomi G Pro 27i Local Dimming\n"
            "Comment=Silent Mini LED Local Dimming tray controller\n"
            f"Exec={cmd}\n"
            "Terminal=false\n"
            "StartupNotify=false\n"
            "X-GNOME-Autostart-enabled=true\n"
            "Categories=Utility;Settings;\n"
        )

    @staticmethod
    def detect_self_exec_command() -> str:
        """Determines the cleanest command to relaunch this GUI on login."""
        argv0 = sys.argv[0] if sys.argv else ""
        if argv0:
            resolved = Path(argv0).resolve()
            if resolved.is_file():
                if os.access(resolved, os.X_OK):
                    return shlex.quote(str(resolved))
                return f"{shlex.quote(sys.executable)} {shlex.quote(str(resolved))}"
        return f"{shlex.quote(sys.executable)} -m xiaomi_dimming.gui"

    def enable(self, exec_command: Optional[str] = None) -> Path:
        cmd = exec_command if exec_command is not None else self.detect_self_exec_command()
        self._dir.mkdir(parents=True, exist_ok=True)
        content = self.format_desktop_entry(cmd)
        tmp = self.desktop_path.with_suffix(".desktop.tmp")
        tmp.write_text(content, encoding="utf-8")
        os.replace(tmp, self.desktop_path)
        return self.desktop_path

    def disable(self) -> None:
        try:
            if self.desktop_path.exists():
                self.desktop_path.unlink()
        except OSError:
            pass

    def set_enabled(self, enabled: bool, exec_command: Optional[str] = None) -> bool:
        if enabled:
            self.enable(exec_command)
        else:
            self.disable()
        return self.is_enabled()


# =========================================================================
# Single-Instance Lock (Prevent Duplicate Tray Processes)
# =========================================================================

class SingleInstanceLock:
    """Non-blocking flock lock preventing duplicate tray instances."""

    def __init__(self, lock_path: Optional[Path] = None) -> None:
        self._path = lock_path if lock_path is not None else (get_runtime_dir() / "gui.lock")
        self._fd: Optional[int] = None

    def try_acquire(self) -> bool:
        if self._fd is not None:
            return True
        self._path.parent.mkdir(parents=True, exist_ok=True)
        fd = os.open(str(self._path), os.O_CREAT | os.O_RDWR, 0o600)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError as e:
            os.close(fd)
            if e.errno in (errno.EACCES, errno.EAGAIN):
                return False
            raise
        try:
            os.ftruncate(fd, 0)
            os.write(fd, f"{os.getpid()}\n".encode("ascii"))
        except OSError:
            pass
        self._fd = fd
        return True

    def release(self) -> None:
        if self._fd is not None:
            try:
                fcntl.flock(self._fd, fcntl.LOCK_UN)
            except OSError:
                pass
            try:
                os.close(self._fd)
            except OSError:
                pass
            self._fd = None


# =========================================================================
# Display / Clipboard / Formatting Helpers
# =========================================================================

def short_connector_name(connector: str) -> str:
    if not connector:
        return ""
    # "HDMI-A-1 (/dev/i2c-7)" -> "HDMI-A-1"
    idx = connector.find(" (")
    return connector[:idx] if idx > 0 else connector


def format_status_header(
    snapshot: Optional[DimmingSnapshot],
    busy: bool,
    error_short: str = "",
) -> str:
    if busy:
        return "Communicating with monitor..."
    if error_short:
        return f"ERROR · {error_short}"
    if snapshot is None:
        return "UNKNOWN · Not connected"
    state_str = snapshot.state.value.upper()
    conn = short_connector_name(snapshot.connector)
    vendor = snapshot.gpu_vendor
    parts = [state_str]
    if conn:
        parts.append(conn)
    if vendor:
        parts.append(vendor)
    return " · ".join(parts)


def format_hotkey_guide(cli_command: str = "xiaomi-dimming-linux toggle") -> str:
    desktop = os.environ.get("XDG_CURRENT_DESKTOP", "").upper()
    session = os.environ.get("XDG_SESSION_TYPE", "wayland")
    lines = [
        "Global Hotkey Setup (Linux / Wayland & X11)",
        "",
        "Linux desktop environments manage global shortcuts natively (zero background polling).",
        "Bind your preferred key combo (e.g. Ctrl+Alt+F11) to this command:",
        "",
        f"  {cli_command}",
        "",
        "Quick Steps:",
        "  • KDE Plasma: System Settings -> Keyboard -> Shortcuts -> + Add New -> Command or Script",
        "  • GNOME: Settings -> Keyboard -> Keyboard Shortcuts -> Custom Shortcuts -> +",
        "  • Hyprland: bind = CTRL ALT, F11, exec, " + cli_command,
        "  • XFCE: Settings -> Keyboard -> Application Shortcuts -> Add",
        "",
        f"Detected session: {desktop or 'Linux'} ({session})",
        "Tip: Append '--target medium' for Off <-> Medium, or use 'high'/'medium'/'low'/'off'.",
    ]
    return "\n".join(lines)


def format_diagnostics(
    last_result: Optional[OperationResult],
    probe_result: Optional[OperationResult],
    backend_name: str,
) -> str:
    lines = [
        "=== Xiaomi G Pro 27i Linux Tray Diagnostics ===",
        f"App Version : {__version__}.0 (Linux GUI)",
        f"Tray Backend: {backend_name}",
        f"Desktop     : {os.environ.get('XDG_CURRENT_DESKTOP', 'unknown')} ({os.environ.get('XDG_SESSION_TYPE', 'unknown')})",
    ]
    res = probe_result if probe_result is not None else last_result
    if res is None:
        lines.append("Status      : No probe/operation recorded yet.")
        return "\n".join(lines)

    lines.append(f"GPU / Conn  : {res.gpu_vendor or 'n/a'} / {res.connector or 'n/a'}")
    lines.append(f"Success     : {res.success} (ErrorKind={res.error_kind.value})")
    if res.message:
        lines.append(f"Message     : {res.message}")

    g: Optional[FirmwareGateResult] = res.gate_result
    if g is not None:
        lines.append(f"EDID Model  : {g.edid_model}")
        lines.append(f"Panel ID    : '{g.panel_id}'")
        lines.append(
            f"VCP IDs     : C9=0x{g.vcp_c9:04X} C8=0x{g.vcp_c8:04X} "
            f"C6=0x{g.vcp_c6:04X} FD=0x{g.vcp_fd:04X}"
        )
        lines.append(f"SC2E Sig    : 48=0x{g.sig_48:02X} B0=0x{g.sig_b0:02X} 79=0x{g.reg_79:02X}")
        lines.append(
            f"Gate        : {'PASS' if g.passed else 'FAIL'} "
            f"(Profile='{g.matched_profile_name}', Override={g.used_unverified_override}) - {g.reason}"
        )

    snap = res.snapshot
    if snap is not None:
        lines.append(f"LD State    : {snap.state.value.upper()}")
        lines.append(f"LD Regs     : [{snap.format_registers()}]")
        if snap.has_backlight_info:
            bit2 = 1 if (snap.bl_mode_gpio & 0x04) != 0 else 0
            mode = "LD-SPI" if bit2 == 1 else "Global-PWM"
            lines.append(
                f"BL Mode/Str : RIU_042C=0x{snap.bl_mode_gpio:02X} (bit2={bit2}, {mode}) "
                f"SC2E_4B=0x{snap.global_strength:02X}"
            )

    if res.stats is not None:
        st = res.stats
        lines.append(
            f"Stats       : elapsed={st.elapsed_ms}ms primes={st.prime_calls} "
            f"fastProbes={st.fast_probes} readRetries={st.read_retries} writeRetries={st.write_retries}"
        )
    return "\n".join(lines)


def set_process_name(name: str = "Xiaomi Dimming") -> bool:
    """Sets the Linux kernel thread/process comm name (PR_SET_NAME, max 15 UTF-8 bytes)
    so System Monitor / ps / top display 'Xiaomi Dimming' instead of 'python3'.
    """
    try:
        libc = ctypes.CDLL("libc.so.6", use_errno=True)
        pr_set_name = 15
        raw = name.encode("utf-8")[:15] + b"\x00"
        return libc.prctl(pr_set_name, ctypes.c_char_p(raw), 0, 0, 0) == 0
    except Exception:
        return False


def trim_memory() -> None:
    """Collects Python garbage and returns unused glibc heap pages to the OS."""
    try:
        gc.collect()
        libc = ctypes.CDLL("libc.so.6")
        libc.malloc_trim(0)
    except Exception:
        pass


def copy_to_clipboard(text: str) -> bool:
    """Copies text to clipboard using standard Linux utilities (wl-copy / xclip / xsel)."""
    candidates = []
    if os.environ.get("WAYLAND_DISPLAY") and shutil.which("wl-copy"):
        candidates.append(["wl-copy"])
    if shutil.which("xclip"):
        candidates.append(["xclip", "-selection", "clipboard"])
    if shutil.which("xsel"):
        candidates.append(["xsel", "--clipboard", "--input"])
    if shutil.which("wl-copy") and ["wl-copy"] not in candidates:
        candidates.append(["wl-copy"])

    data = text.encode("utf-8")
    for cmd in candidates:
        try:
            proc = subprocess.run(cmd, input=data, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=3)
            if proc.returncode == 0:
                return True
        except (OSError, subprocess.SubprocessError):
            continue
    return False


# =========================================================================
# Immutable UI State & Non-Blocking Worker Controller
# =========================================================================

@dataclass(frozen=True)
class TrayUiState:
    icon_kind: str              # "on" | "off" | "busy" | "error"
    status_label: str           # e.g. "OFF · HDMI-A-1 · Intel"
    tooltip: str
    current_mode: DimmingState
    toggle_target: DimmingState
    busy: bool
    error_detail: str
    autostart_enabled: bool


class TrayController:
    """Thread-safe, non-blocking controller driving any tray/window frontend.

    - 0% idle CPU, zero background polling timers.
    - Runs all DDC/CI operations on a single serialized background worker thread.
    - Waits safely for any in-flight DDC/CI operation to finish during shutdown().
    """

    LEFT_CLICK_DEBOUNCE_SEC = 0.40

    def __init__(
        self,
        manager: SessionManager,
        settings: CliSettings,
        autostart: AutostartManager,
        backend_name: str = "headless",
        settings_path: Optional[Path] = None,
        on_state_changed: Optional[Callable[[TrayUiState], None]] = None,
    ) -> None:
        self._manager = manager
        self._settings = settings
        self._autostart = autostart
        self._backend_name = backend_name
        self._settings_path = settings_path
        self._on_state_changed = on_state_changed

        self._lock = threading.Lock()
        self._queue: "queue.Queue[Optional[Tuple[str, object]]]" = queue.Queue()
        self._last_click_ts = 0.0
        self._shutting_down = False
        self._busy = False
        self._last_snapshot: Optional[DimmingSnapshot] = None
        self._last_result: Optional[OperationResult] = None
        self._last_probe: Optional[OperationResult] = None
        self._error_short = ""
        self._error_detail = ""
        self._autostart_enabled = autostart.is_enabled()

        self._worker = threading.Thread(target=self._worker_loop, name="xiaomi-ddc-worker", daemon=False)
        self._worker.start()

    @property
    def backend_name(self) -> str:
        return self._backend_name

    @backend_name.setter
    def backend_name(self, name: str) -> None:
        with self._lock:
            self._backend_name = name

    def set_state_listener(self, cb: Optional[Callable[[TrayUiState], None]]) -> None:
        with self._lock:
            self._on_state_changed = cb
        self._emit_state()

    def get_ui_state(self) -> TrayUiState:
        with self._lock:
            return self._build_ui_state_locked()

    def _build_ui_state_locked(self) -> TrayUiState:
        if self._busy:
            icon_kind = "busy"
        elif self._error_short:
            icon_kind = "error"
        elif self._last_snapshot is not None and self._last_snapshot.state in (
            DimmingState.LOW,
            DimmingState.MEDIUM,
            DimmingState.HIGH,
        ):
            icon_kind = "on"
        else:
            icon_kind = "off"

        status_label = format_status_header(self._last_snapshot, self._busy, self._error_short)
        if self._busy:
            tooltip = "Xiaomi G Pro 27i — Communicating with monitor..."
        elif self._error_detail:
            tooltip = f"Xiaomi G Pro 27i — Error: {self._error_short}"
        elif self._last_snapshot is not None:
            tooltip = f"Xiaomi G Pro 27i — Local Dimming: {self._last_snapshot.state.value.upper()}"
        else:
            tooltip = "Xiaomi G Pro 27i — Local Dimming"

        cur_mode = self._last_snapshot.state if self._last_snapshot is not None else DimmingState.UNKNOWN
        return TrayUiState(
            icon_kind=icon_kind,
            status_label=status_label,
            tooltip=tooltip,
            current_mode=cur_mode,
            toggle_target=self._settings.toggle_target,
            busy=self._busy,
            error_detail=self._error_detail,
            autostart_enabled=self._autostart_enabled,
        )

    def _emit_state(self) -> None:
        with self._lock:
            state = self._build_ui_state_locked()
            cb = self._on_state_changed
        if cb is not None:
            try:
                cb(state)
            except Exception:
                pass

    def _enqueue(self, op: str, arg: object = None) -> bool:
        with self._lock:
            if self._shutting_down:
                return False
            self._queue.put((op, arg))
            return True

    def request_warm_status(self) -> bool:
        return self._enqueue("warm_status")

    def request_status(self) -> bool:
        return self._enqueue("status")

    def request_set_mode(self, mode: DimmingState) -> bool:
        return self._enqueue("set_mode", mode)

    def request_toggle(self) -> bool:
        return self._enqueue("toggle")

    def request_toggle_debounced(self) -> bool:
        now = time.monotonic()
        with self._lock:
            if now - self._last_click_ts < self.LEFT_CLICK_DEBOUNCE_SEC:
                return False
            self._last_click_ts = now
        return self.request_toggle()

    def request_diagnostics(self, on_done: Callable[[str], None]) -> bool:
        return self._enqueue("diagnostics", on_done)

    def set_toggle_target(self, target: DimmingState) -> None:
        if target not in (DimmingState.HIGH, DimmingState.MEDIUM, DimmingState.LOW):
            return
        with self._lock:
            self._settings.toggle_target = target
            try:
                save_cli_settings(self._settings, self._settings_path)
            except OSError:
                pass
        self._emit_state()

    def set_autostart(self, enabled: bool, exec_command: Optional[str] = None) -> bool:
        actual = self._autostart.set_enabled(enabled, exec_command)
        with self._lock:
            self._autostart_enabled = actual
        self._emit_state()
        return actual

    def _apply_result(self, res: OperationResult, is_probe: bool = False) -> None:
        with self._lock:
            self._last_result = res
            if is_probe:
                self._last_probe = res
            if res.success:
                if res.snapshot is not None:
                    self._last_snapshot = res.snapshot
                self._error_short = ""
                self._error_detail = ""
            else:
                if res.snapshot is not None:
                    self._last_snapshot = res.snapshot
                self._error_short = res.short_reason or res.error_kind.value
                self._error_detail = res.message or self._error_short

    def _worker_loop(self) -> None:
        while True:
            item = self._queue.get()
            if item is None:
                self._queue.task_done()
                break

            op, arg = item
            try:
                with self._lock:
                    self._busy = True
                    toggle_target = self._settings.toggle_target
                self._emit_state()

                if op == "warm_status":
                    res = self._manager.warm_status()
                    self._apply_result(res)
                elif op == "status":
                    res = self._manager.get_status()
                    self._apply_result(res)
                elif op == "set_mode" and isinstance(arg, DimmingState):
                    res = self._manager.set_mode(arg)
                    self._apply_result(res)
                elif op == "toggle":
                    res = self._manager.toggle(toggle_target)
                    self._apply_result(res)
                elif op == "diagnostics":
                    res = self._manager.probe_read_only()
                    self._apply_result(res, is_probe=True)
                    with self._lock:
                        diag_text = format_diagnostics(self._last_result, self._last_probe, self._backend_name)
                    if callable(arg):
                        try:
                            arg(diag_text)
                        except Exception:
                            pass
            finally:
                with self._lock:
                    self._busy = False
                self._emit_state()
                self._queue.task_done()

    def wait_idle(self, timeout_sec: float = 10.0) -> bool:
        """Waits until all queued operations have finished (mainly for tests and clean shutdown)."""
        deadline = time.monotonic() + timeout_sec
        while self._queue.unfinished_tasks > 0 and time.monotonic() < deadline:
            time.sleep(0.01)
        return self._queue.unfinished_tasks == 0

    def shutdown(self, timeout_sec: float = 12.0) -> None:
        """Safely stops the worker after any in-flight DDC/CI operation completes."""
        with self._lock:
            if self._shutting_down:
                return
            self._shutting_down = True
            self._queue.put(None)
        self._worker.join(timeout=timeout_sec)
        self._manager.close()
