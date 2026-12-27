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
import shutil
import subprocess
import sys
import tempfile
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

def _atomic_write_text(path: Path, text: str, mode: Optional[int] = None) -> None:
    """Writes text atomically via a unique temporary file in the same directory (#28)."""
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp_path: Optional[str] = None
    try:
        with tempfile.NamedTemporaryFile(
            mode="w",
            encoding="utf-8",
            dir=str(path.parent),
            prefix=f".{path.name}.",
            suffix=".tmp",
            delete=False,
        ) as tf:
            tmp_path = tf.name
            tf.write(text)
        if mode is not None:
            try:
                os.chmod(tmp_path, mode)
            except OSError:
                pass
        os.replace(tmp_path, path)
        tmp_path = None
    finally:
        if tmp_path is not None:
            try:
                os.unlink(tmp_path)
            except OSError:
                pass


def save_cli_settings(settings: CliSettings, path: Optional[Path] = None) -> None:
    cfg_path = path or CliSettings.default_config_path()
    target_str = "medium" if settings.toggle_target == DimmingState.MEDIUM else (
        "low" if settings.toggle_target == DimmingState.LOW else "high"
    )
    desired_str = (
        settings.desired_mode.value.lower()
        if settings.desired_mode in (DimmingState.OFF, DimmingState.LOW, DimmingState.MEDIUM, DimmingState.HIGH)
        else "off"
    )
    desired_sdr_str = (
        settings.desired_mode_sdr.value.lower()
        if settings.desired_mode_sdr in (DimmingState.OFF, DimmingState.LOW, DimmingState.MEDIUM, DimmingState.HIGH)
        else desired_str
    )
    desired_hdr_str = (
        settings.desired_mode_hdr.value.lower()
        if settings.desired_mode_hdr in (DimmingState.OFF, DimmingState.LOW, DimmingState.MEDIUM, DimmingState.HIGH)
        else "unknown"
    )
    lines = [
        f"target={target_str}",
        f"allow_unknown_firmware={'true' if settings.allow_unknown_firmware else 'false'}",
        f"enforce_mode={'true' if settings.enforce_mode else 'false'}",
        f"desired_mode={desired_str}",
        f"desired_mode_sdr={desired_sdr_str}",
        f"desired_mode_hdr={desired_hdr_str}",
    ]
    _atomic_write_text(cfg_path, "\n".join(lines) + "\n")


_DESKTOP_RESERVED_CHARS = set(" \t\n\"'\\><~|&;$*?#()`")


def _quote_desktop_exec_arg(arg: str) -> str:
    """Quotes a single argument per the Freedesktop Desktop Entry Exec= specification (#28):
    uses double quotes (never POSIX single quotes), escapes \\, \", `, $, and doubles %.
    """
    escaped = arg.replace("%", "%%")
    needs_quotes = (not escaped) or any(ch in _DESKTOP_RESERVED_CHARS for ch in escaped)
    if not needs_quotes:
        return escaped
    inner = (
        escaped
        .replace("\\", "\\\\")
        .replace('"', '\\"')
        .replace("`", "\\`")
        .replace("$", "\\$")
    )
    return f'"{inner}"'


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
        """Determines the cleanest Freedesktop-compliant Exec= command to relaunch this GUI on login."""
        argv0 = sys.argv[0] if sys.argv else ""
        if argv0:
            resolved = Path(argv0).resolve()
            if resolved.is_file():
                if os.access(resolved, os.X_OK):
                    return _quote_desktop_exec_arg(str(resolved))
                return f"{_quote_desktop_exec_arg(sys.executable)} {_quote_desktop_exec_arg(str(resolved))}"
        return f"{_quote_desktop_exec_arg(sys.executable)} -m xiaomi_dimming.gui"

    def enable(self, exec_command: Optional[str] = None) -> Path:
        cmd = exec_command if exec_command is not None else self.detect_self_exec_command()
        content = self.format_desktop_entry(cmd)
        _atomic_write_text(self.desktop_path, content)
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
    enforce_mode: bool = False,
    desired_mode: DimmingState = DimmingState.OFF,
    desired_mode_sdr: Optional[DimmingState] = None,
    desired_mode_hdr: Optional[DimmingState] = None,
    is_hdr: Optional[bool] = None,
    hdr_source: str = "none",
) -> str:
    sdr_m = desired_mode_sdr if desired_mode_sdr is not None else desired_mode
    hdr_m = desired_mode_hdr if desired_mode_hdr is not None else desired_mode
    active_str = "Active=HDR" if is_hdr is True else "Active=SDR"
    lines = [
        "=== Xiaomi G Pro 27i Linux Tray Diagnostics ===",
        f"App Version : {__version__}.0 (Linux GUI)",
        f"Tray Backend: {backend_name}",
        f"Desktop     : {os.environ.get('XDG_CURRENT_DESKTOP', 'unknown')} ({os.environ.get('XDG_SESSION_TYPE', 'unknown')})",
        f"HDR State   : {active_str} (source={hdr_source})",
        f"Enforce Mode: {enforce_mode} (SDR={sdr_m.value}, HDR={hdr_m.value})",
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


def copy_to_clipboard_async(
    text: str,
    on_done: Optional[Callable[[bool], None]] = None,
) -> None:
    """Runs external clipboard copy off the GUI main thread so slow tools never freeze the UI (#35)."""
    def _run() -> None:
        ok = copy_to_clipboard(text)
        if on_done is not None:
            try:
                on_done(ok)
            except Exception:
                pass

    threading.Thread(target=_run, name="xiaomi-clipboard", daemon=True).start()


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
    enforce_mode: bool = False
    desired_mode: DimmingState = DimmingState.OFF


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
        self._toggle_pending = False
        self._last_snapshot: Optional[DimmingSnapshot] = None
        self._last_result: Optional[OperationResult] = None
        self._last_probe: Optional[OperationResult] = None
        self._error_short = ""
        self._error_detail = ""
        self._autostart_enabled = autostart.is_enabled()
        self._enforce_gen = 0
        self._enforce_timer: Optional[threading.Timer] = None
        # Keep X11 working: when WAYLAND_DISPLAY is unset, treat HDR as confirmed SDR (False), NOT None.
        if os.environ.get("WAYLAND_DISPLAY"):
            self._is_hdr: Optional[bool] = None
            self._hdr_source: str = "none"
        else:
            self._is_hdr = False
            self._hdr_source = "x11"
        self._on_connector_detected: Optional[Callable[[str], None]] = None

        self._worker = threading.Thread(target=self._worker_loop, name="xiaomi-ddc-worker", daemon=False)
        self._worker.start()

    def set_connector_listener(self, cb: Optional[Callable[[str], None]]) -> None:
        with self._lock:
            self._on_connector_detected = cb

    @property
    def is_hdr(self) -> Optional[bool]:
        with self._lock:
            return self._is_hdr

    def _get_desired_for_active_locked(self) -> DimmingState:
        return self._settings.desired_mode_hdr if self._is_hdr is True else self._settings.desired_mode_sdr

    def _set_desired_for_active_locked(self, mode: DimmingState) -> None:
        if self._is_hdr is True:
            self._settings.desired_mode_hdr = mode
        else:
            self._settings.desired_mode_sdr = mode
        self._settings.desired_mode = mode

    def on_hdr_state_changed(
        self,
        new_is_hdr: bool,
        output_name: str = "",
        hdr_source: str = "",
        delay_sec: float = 2.5,
    ) -> bool:
        """Event-driven callback from WaylandHdrWatcher (zero polling).

        - When Enforce Chosen Mode is ON: waits ~1.5s for monitor settle, then re-applies
          desired_mode_hdr or desired_mode_sdr once (never overwrites user preferences).
        - When Enforce Chosen Mode is OFF: zero I2C traffic, EXCEPT on HDR -> SDR exit
          while OSD-Off pwm_handoff is active (restores RIU 0x042C bit 2 -> 0 once).
        """
        with self._lock:
            if self._shutting_down:
                return False
            prev_hdr = self._is_hdr
            self._is_hdr = bool(new_is_hdr)
            if hdr_source:
                self._hdr_source = hdr_source

            # Initial startup reading: just record current HDR state without extra I2C traffic
            if prev_hdr is None or prev_hdr == self._is_hdr:
                return False

            enforce_on = self._settings.enforce_mode
            exiting_hdr = (prev_hdr is True and self._is_hdr is False)

        # Enforce OFF: do NOT touch I2C unless exiting HDR -> SDR with OSD-Off pwm_handoff active
        if not enforce_on:
            if not (exiting_hdr and self._manager.is_pwm_handoff_active()):
                return False
            return self._schedule_debounced_op("restore_pwm_hdr_exit", output_name or "HDR->SDR", delay_sec)

        return self._schedule_debounced_op("enforce_hdr", (self._is_hdr, output_name or "HDR"), delay_sec)

    def _schedule_debounced_op(self, op: str, arg: object, delay_sec: float) -> bool:
        with self._lock:
            if self._shutting_down:
                return False
            self._enforce_gen += 1
            gen = self._enforce_gen
            if self._enforce_timer is not None:
                try:
                    self._enforce_timer.cancel()
                except Exception:
                    pass
                self._enforce_timer = None

            def _fire() -> None:
                with self._lock:
                    if self._shutting_down or self._enforce_gen != gen:
                        return
                    self._enforce_timer = None
                self._enqueue(op, arg)

            if delay_sec <= 0:
                self._queue.put((op, arg))
            else:
                t = threading.Timer(delay_sec, _fire)
                t.daemon = True
                self._enforce_timer = t
                t.start()
            return True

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
            enforce_mode=self._settings.enforce_mode,
            desired_mode=self._get_desired_for_active_locked(),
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

    def request_warm_status(self, allow_enforce: bool = True) -> bool:
        return self._enqueue("warm_status", bool(allow_enforce))

    def request_enforce_refresh(self, reason: str = "wake", delay_sec: float = 2.0) -> bool:
        """Debounced wake/unlock/resume refresh: if Enforce Chosen Mode is enabled,
        invalidates the stale I2C session, waits for the monitor MCU to wake, checks
        current state, and re-applies desired_mode once if it drifted (e.g. reverted to OSD).
        No-op (0 ms I2C) when enforce_mode is disabled.
        """
        with self._lock:
            if self._shutting_down or not self._settings.enforce_mode:
                return False
            self._enforce_gen += 1
            gen = self._enforce_gen
            if self._enforce_timer is not None:
                try:
                    self._enforce_timer.cancel()
                except Exception:
                    pass
                self._enforce_timer = None

            def _fire() -> None:
                with self._lock:
                    if self._shutting_down or self._enforce_gen != gen or not self._settings.enforce_mode:
                        return
                    self._enforce_timer = None
                self._enqueue("enforce_wake", reason)

            if delay_sec <= 0:
                self._queue.put(("enforce_wake", reason))
            else:
                t = threading.Timer(delay_sec, _fire)
                t.daemon = True
                self._enforce_timer = t
                t.start()
            return True

    def set_enforce_mode(self, enabled: bool) -> bool:
        with self._lock:
            self._settings.enforce_mode = bool(enabled)
            if enabled and self._last_snapshot is not None and self._last_snapshot.state != DimmingState.UNKNOWN:
                self._set_desired_for_active_locked(self._last_snapshot.state)
            try:
                save_cli_settings(self._settings, self._settings_path)
            except OSError:
                pass
            actual = self._settings.enforce_mode
        self._emit_state()
        return actual

    def request_status(self) -> bool:
        return self._enqueue("status")

    def request_set_mode(self, mode: DimmingState) -> bool:
        return self._enqueue("set_mode", mode)

    def request_toggle(self, target_override: Optional[DimmingState] = None) -> bool:
        """Queues a toggle ONLY if idle and no toggle is already pending.
        Optional target_override applies to this single toggle without mutating config.txt (#25/#35).
        """
        with self._lock:
            if self._shutting_down or self._busy or self._toggle_pending:
                return False
            self._toggle_pending = True
            self._queue.put(("toggle", target_override))
            return True

    def request_toggle_debounced(self, target_override: Optional[DimmingState] = None) -> bool:
        now = time.monotonic()
        with self._lock:
            if (
                self._shutting_down
                or self._busy
                or self._toggle_pending
                or (now - self._last_click_ts < self.LEFT_CLICK_DEBOUNCE_SEC)
            ):
                return False
            self._last_click_ts = now
            self._toggle_pending = True
            self._queue.put(("toggle", target_override))
            return True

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
        conn_cb = None
        conn_name = ""
        with self._lock:
            self._last_result = res
            if is_probe:
                self._last_probe = res
            if res.success:
                if res.snapshot is not None:
                    self._last_snapshot = res.snapshot
                    if res.snapshot.connector and self._on_connector_detected is not None:
                        conn_cb = self._on_connector_detected
                        conn_name = short_connector_name(res.snapshot.connector)
                self._error_short = ""
                self._error_detail = ""
            else:
                if res.snapshot is not None:
                    self._last_snapshot = res.snapshot
                self._error_short = res.short_reason or res.error_kind.value
                self._error_detail = res.message or self._error_short
        if conn_cb is not None and conn_name:
            try:
                conn_cb(conn_name)
            except Exception:
                pass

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

                if op in ("warm_status", "enforce_wake", "enforce_hdr"):
                    if op in ("enforce_wake", "enforce_hdr"):
                        try:
                            self._manager.invalidate(str(arg or "wake"))
                        except Exception:
                            pass
                    res = self._manager.warm_status()
                    self._apply_result(res)
                    allow_enforce = True if op in ("enforce_wake", "enforce_hdr") else bool(arg)
                    if allow_enforce and res.success:
                        pwm_active = self._manager.is_pwm_handoff_active()
                        with self._lock:
                            active_hdr = (self._is_hdr is True)
                            desired = self._get_desired_for_active_locked()
                            enforce_on = self._settings.enforce_mode
                            needs_mode_fix = (
                                res.snapshot is not None
                                and res.snapshot.state != desired
                            )
                            # In OSD-Off pwm_handoff, switching SDR <-> HDR requires syncing SC2E_4B
                            # (0xFF in HDR, LUT(VCP 0x10) in SDR) even if LD state already matches!
                            needs_backlight_sync = (
                                op in ("enforce_hdr", "enforce_wake")
                                and desired != DimmingState.OFF
                                and pwm_active
                            )
                            # On HDR -> SDR when desired is OFF (and monitor reset SC2E to OFF),
                            # RIU 0x042C bit 2 can still be 1 (LD-SPI @ 0xFF = blinding 100%!) —
                            # restore bit 2 -> 0 (Global-PWM at OSD brightness) cleanly!
                            needs_pwm_restore = (
                                op in ("enforce_hdr", "enforce_wake")
                                and (not active_hdr)
                                and desired == DimmingState.OFF
                                and (not needs_mode_fix)
                                and pwm_active
                            )
                            should_enforce = (
                                enforce_on
                                and desired != DimmingState.UNKNOWN
                                and (needs_mode_fix or needs_backlight_sync)
                            )
                            # When entering HDR with enforce_mode=True and desired_mode_hdr=UNKNOWN
                            # while pwm_handoff is active and monitor is LD-On, resync HDR peak
                            # (SC2E_4B=0xFF) without mutating desired_mode_hdr (#26).
                            needs_hdr_unknown_peak_sync = (
                                enforce_on
                                and op in ("enforce_hdr", "enforce_wake")
                                and active_hdr
                                and desired == DimmingState.UNKNOWN
                                and pwm_active
                                and res.snapshot is not None
                                and res.snapshot.state not in (DimmingState.OFF, DimmingState.UNKNOWN)
                            )
                            hdr_sync_mode = (
                                res.snapshot.state if res.snapshot is not None else DimmingState.UNKNOWN
                            )
                        if should_enforce:
                            res2 = self._manager.set_mode(desired, is_hdr=active_hdr)
                            self._apply_result(res2)
                        elif needs_hdr_unknown_peak_sync and hdr_sync_mode != DimmingState.UNKNOWN:
                            res2 = self._manager.set_mode(hdr_sync_mode, is_hdr=True)
                            self._apply_result(res2)
                        elif enforce_on and needs_pwm_restore:
                            res2 = self._manager.restore_pwm_if_needed()
                            self._apply_result(res2)
                elif op == "restore_pwm_hdr_exit":
                    if self._manager.is_pwm_handoff_active():
                        res = self._manager.restore_pwm_if_needed()
                        self._apply_result(res)
                elif op == "status":
                    res = self._manager.get_status()
                    self._apply_result(res)
                elif op == "set_mode" and isinstance(arg, DimmingState):
                    with self._lock:
                        active_hdr = (self._is_hdr is True)
                    res = self._manager.set_mode(arg, is_hdr=active_hdr)
                    self._apply_result(res)
                    if res.success and res.snapshot is not None and res.snapshot.state != DimmingState.UNKNOWN:
                        with self._lock:
                            self._set_desired_for_active_locked(res.snapshot.state)
                            try:
                                save_cli_settings(self._settings, self._settings_path)
                            except OSError:
                                pass
                elif op == "toggle":
                    with self._lock:
                        active_hdr = (self._is_hdr is True)
                    eff_target = arg if isinstance(arg, DimmingState) else toggle_target
                    res = self._manager.toggle(eff_target, is_hdr=active_hdr)
                    self._apply_result(res)
                    if res.success and res.snapshot is not None and res.snapshot.state != DimmingState.UNKNOWN:
                        with self._lock:
                            self._set_desired_for_active_locked(res.snapshot.state)
                            try:
                                save_cli_settings(self._settings, self._settings_path)
                            except OSError:
                                pass
                elif op == "diagnostics":
                    res = self._manager.probe_read_only()
                    self._apply_result(res, is_probe=True)
                    with self._lock:
                        diag_text = format_diagnostics(
                            self._last_result,
                            self._last_probe,
                            self._backend_name,
                            self._settings.enforce_mode,
                            self._get_desired_for_active_locked(),
                            desired_mode_sdr=self._settings.desired_mode_sdr,
                            desired_mode_hdr=self._settings.desired_mode_hdr,
                            is_hdr=self._is_hdr,
                            hdr_source=self._hdr_source,
                        )
                    if callable(arg):
                        try:
                            arg(diag_text)
                        except Exception:
                            pass
            finally:
                with self._lock:
                    self._busy = False
                    if op == "toggle":
                        self._toggle_pending = False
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
            if self._enforce_timer is not None:
                try:
                    self._enforce_timer.cancel()
                except Exception:
                    pass
                self._enforce_timer = None
            self._queue.put(None)
        self._worker.join(timeout=timeout_sec)
        self._manager.close()
