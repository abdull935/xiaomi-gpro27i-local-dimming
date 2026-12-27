"""Lightweight silent Linux system-tray GUI for Xiaomi G Pro 27i / Redmi G Pro 27.

Backend auto-detection order (zero pip dependencies):
  0. Native Gio D-Bus StatusNotifierItem (zero GTK3 loaded at idle, ~20 MB PSS)
  1. AyatanaAppIndicator3 (when StatusNotifierWatcher is available)
  2. AppIndicator3        (when StatusNotifierWatcher is available)
  3. Gtk.StatusIcon       (X11 / XFCE classic system tray)
  4. PyQt6 / PySide6 / PyQt5 QSystemTrayIcon (KDE / Qt tray fallback)
  5. Compact popup window fallback (GTK3 -> Qt -> Tkinter) when no tray host exists

Reuses protocol.py and backend.py directly with zero duplicated protocol logic.
"""

from __future__ import annotations

import os
import signal
import socket
import sys
import threading
from pathlib import Path
from typing import Callable, Dict, List, Optional, Sequence, Tuple

from . import __version__
from .backend import create_linux_session_manager
from .cli import CliSettings, run_cli
from .gui_core import (
    AutostartManager,
    SingleInstanceLock,
    TrayController,
    TrayUiState,
    copy_to_clipboard_async,
    format_hotkey_guide,
    set_process_name,
)
from .icons import ICON_NAMES, ensure_icon_theme_dir
from .protocol import DimmingState

_CLI_COMMANDS = frozenset(("status", "probe", "toggle", "high", "on", "medium", "med", "low", "off"))


def _print_gui_usage() -> None:
    sys.stdout.write(
        f"Xiaomi G Pro 27i Local Dimming Tray GUI v{__version__} (Linux)\n"
        "Usage:\n"
        "  xiaomi-dimming-linux-gui [--backend auto|sni-dbus|ayatana|appindicator|gtk-statusicon|qt|window] [--bus /dev/i2c-N]\n"
        "  xiaomi-dimming-linux-gui <probe|status|toggle|high|medium|low|off> [--json] [--bus /dev/i2c-N]\n"
    )


def has_status_notifier_watcher() -> bool:
    """Checks whether org.kde.StatusNotifierWatcher is owned on the session D-Bus."""
    try:
        import gi
        from gi.repository import Gio, GLib

        bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
        res = bus.call_sync(
            "org.freedesktop.DBus",
            "/org/freedesktop/DBus",
            "org.freedesktop.DBus",
            "NameHasOwner",
            GLib.Variant("(s)", ("org.kde.StatusNotifierWatcher",)),
            GLib.VariantType("(b)"),
            Gio.DBusCallFlags.NONE,
            1000,
            None,
        )
        return bool(res.unpack()[0])
    except Exception:
        pass

    try:
        import shutil
        import subprocess

        if shutil.which("gdbus"):
            out = subprocess.check_output(
                [
                    "gdbus", "call", "--session",
                    "--dest", "org.freedesktop.DBus",
                    "--object-path", "/org/freedesktop/DBus",
                    "--method", "org.freedesktop.DBus.NameHasOwner",
                    "org.kde.StatusNotifierWatcher",
                ],
                stderr=subprocess.DEVNULL,
                timeout=1.5,
                text=True,
            )
            return "true" in out.lower()
    except Exception:
        pass
    return False


def _is_x11_session() -> bool:
    sess = os.environ.get("XDG_SESSION_TYPE", "").lower()
    if sess == "x11":
        return True
    if sess == "wayland":
        return False
    return bool(os.environ.get("DISPLAY")) and not bool(os.environ.get("WAYLAND_DISPLAY"))


def _detect_cli_hint() -> str:
    """Returns the friendliest CLI command hint for the Global Hotkey guide."""
    local_bin = Path.home() / ".local" / "bin" / "xiaomi-dimming"
    if local_bin.is_file() and os.access(local_bin, os.X_OK):
        return f"{local_bin} toggle"
    argv0 = sys.argv[0] if sys.argv else ""
    if argv0:
        p = Path(argv0).resolve()
        sibling_cli = p.parent / "xiaomi-dimming-linux"
        if sibling_cli.is_file():
            return f"{sibling_cli} toggle"
        if p.is_file():
            return f"{p} toggle"
    return "xiaomi-dimming-linux toggle"


# =========================================================================
# GTK3 Shared Menu + Dialogs + AppIndicator / StatusIcon / Window Backends
# =========================================================================

def _try_import_gtk():
    import gi

    gi.require_version("Gtk", "3.0")
    gi.require_version("Gdk", "3.0")
    gi.require_version("GdkPixbuf", "2.0")
    from gi.repository import Gdk, GdkPixbuf, GLib, Gtk

    return (gi, Gtk, GLib, Gdk, GdkPixbuf)


def _try_import_indicator(namespace: str):
    gi, Gtk, GLib, Gdk, GdkPixbuf = _try_import_gtk()
    gi.require_version(namespace, "0.1")
    if namespace == "AyatanaAppIndicator3":
        from gi.repository import AyatanaAppIndicator3 as IndicatorMod
    else:
        from gi.repository import AppIndicator3 as IndicatorMod
    return (IndicatorMod, Gtk, GLib, Gdk, GdkPixbuf)


class _GtkMenuBundle:
    def __init__(
        self,
        Gtk,
        GLib,
        Gdk,
        controller: TrayController,
        on_quit_request: Callable[[], None],
    ) -> None:
        self._Gtk = Gtk
        self._GLib = GLib
        self._Gdk = Gdk
        self._controller = controller
        self._on_quit_request = on_quit_request
        self._syncing = False

        self.menu = Gtk.Menu()

        # Status header (non-clickable)
        self.header_item = Gtk.MenuItem(label="Initializing...")
        self.header_item.set_sensitive(False)
        self.menu.append(self.header_item)
        self.menu.append(Gtk.SeparatorMenuItem())

        # Toggle item
        self.toggle_item = Gtk.MenuItem(label="Toggle (Off <-> High)")
        self.toggle_item.connect("activate", lambda _w: controller.request_toggle())
        self.menu.append(self.toggle_item)
        self.menu.append(Gtk.SeparatorMenuItem())

        # 4 hardware modes
        self.mode_items: Dict[DimmingState, object] = {}
        for mode, label in (
            (DimmingState.HIGH, "High"),
            (DimmingState.MEDIUM, "Medium"),
            (DimmingState.LOW, "Low"),
            (DimmingState.OFF, "Off"),
        ):
            item = Gtk.CheckMenuItem(label=label)
            item.set_draw_as_radio(True)
            item.connect("toggled", self._make_mode_handler(mode))
            self.mode_items[mode] = item
            self.menu.append(item)

        self.menu.append(Gtk.SeparatorMenuItem())

        # Settings submenu
        settings_root = Gtk.MenuItem(label="Settings")
        settings_sub = Gtk.Menu()
        settings_root.set_submenu(settings_sub)

        self.target_high_item = Gtk.CheckMenuItem(label="Toggle Target: High")
        self.target_high_item.set_draw_as_radio(True)
        self.target_high_item.connect("toggled", self._make_target_handler(DimmingState.HIGH))
        settings_sub.append(self.target_high_item)

        self.target_med_item = Gtk.CheckMenuItem(label="Toggle Target: Medium")
        self.target_med_item.set_draw_as_radio(True)
        self.target_med_item.connect("toggled", self._make_target_handler(DimmingState.MEDIUM))
        settings_sub.append(self.target_med_item)

        self.target_low_item = Gtk.CheckMenuItem(label="Toggle Target: Low")
        self.target_low_item.set_draw_as_radio(True)
        self.target_low_item.connect("toggled", self._make_target_handler(DimmingState.LOW))
        settings_sub.append(self.target_low_item)

        settings_sub.append(Gtk.SeparatorMenuItem())

        self.enforce_item = Gtk.CheckMenuItem(label="Enforce Chosen Mode")
        self.enforce_item.connect("toggled", self._on_enforce_toggled)
        settings_sub.append(self.enforce_item)

        self.autostart_item = Gtk.CheckMenuItem(label="Start on Login")
        self.autostart_item.connect("toggled", self._on_autostart_toggled)
        settings_sub.append(self.autostart_item)

        settings_sub.append(Gtk.SeparatorMenuItem())

        self.copy_diag_item = Gtk.MenuItem(label="Copy Diagnostics")
        self.copy_diag_item.connect("activate", lambda _w: self._on_copy_diagnostics())
        settings_sub.append(self.copy_diag_item)

        self.hotkey_item = Gtk.MenuItem(label="How to Bind Global Hotkey...")
        self.hotkey_item.connect("activate", lambda _w: self._show_hotkey_dialog())
        settings_sub.append(self.hotkey_item)

        self.menu.append(settings_root)
        self.menu.append(Gtk.SeparatorMenuItem())

        # Exit
        self.exit_item = Gtk.MenuItem(label="Exit")
        self.exit_item.connect("activate", lambda _w: self._on_quit_request())
        self.menu.append(self.exit_item)

        self.menu.show_all()

    def _make_mode_handler(self, mode: DimmingState):
        def _handler(widget) -> None:
            if self._syncing:
                return
            if widget.get_active():
                self._controller.request_set_mode(mode)
            else:
                # Prevent clicking the already-active radio CheckMenuItem from unchecking itself (#35).
                self._syncing = True
                try:
                    widget.set_active(True)
                finally:
                    self._syncing = False
        return _handler

    def _make_target_handler(self, target: DimmingState):
        def _handler(widget) -> None:
            if self._syncing:
                return
            if widget.get_active():
                self._controller.set_toggle_target(target)
            else:
                self._syncing = True
                try:
                    widget.set_active(True)
                finally:
                    self._syncing = False
        return _handler

    def _on_enforce_toggled(self, widget) -> None:
        if self._syncing:
            return
        self._controller.set_enforce_mode(bool(widget.get_active()))

    def _on_autostart_toggled(self, widget) -> None:
        if self._syncing:
            return
        self._controller.set_autostart(bool(widget.get_active()))

    def _copy_text(self, text: str) -> None:
        def _fallback(ok: bool) -> None:
            if ok:
                return
            def _ui() -> bool:
                try:
                    cb = self._Gtk.Clipboard.get(self._Gdk.SELECTION_CLIPBOARD)
                    cb.set_text(text, -1)
                    cb.store()
                except Exception:
                    pass
                return False
            self._GLib.idle_add(_ui)

        copy_to_clipboard_async(text, _fallback)

    def _on_copy_diagnostics(self) -> None:
        def _done(diag_text: str) -> None:
            def _ui() -> bool:
                self._copy_text(diag_text)
                dlg = self._Gtk.MessageDialog(
                    flags=0,
                    message_type=self._Gtk.MessageType.INFO,
                    buttons=self._Gtk.ButtonsType.OK,
                    text="Diagnostics copied to clipboard",
                )
                dlg.format_secondary_text(diag_text)
                dlg.set_title("Xiaomi G Pro 27i Diagnostics")
                dlg.run()
                dlg.destroy()
                return False

            self._GLib.idle_add(_ui)

        self._controller.request_diagnostics(_done)

    def _show_hotkey_dialog(self) -> None:
        cmd = _detect_cli_hint()
        guide = format_hotkey_guide(cmd)
        dlg = self._Gtk.MessageDialog(
            flags=0,
            message_type=self._Gtk.MessageType.INFO,
            buttons=self._Gtk.ButtonsType.NONE,
            text="Global Hotkey Setup",
        )
        dlg.format_secondary_text(guide)
        dlg.set_title("Xiaomi G Pro 27i — Global Hotkey")
        dlg.add_button("Copy Command", 1)
        dlg.add_button("Close", self._Gtk.ResponseType.CLOSE)
        resp = dlg.run()
        if resp == 1:
            self._copy_text(cmd)
        dlg.destroy()

    def apply_state(self, state: TrayUiState) -> None:
        self._syncing = True
        try:
            self.header_item.set_label(state.status_label)
            tgt_name = state.toggle_target.value
            self.toggle_item.set_label(f"Toggle (Off <-> {tgt_name})")
            self.toggle_item.set_sensitive(not state.busy)

            for mode, item in self.mode_items.items():
                item.set_active(state.current_mode == mode)
                item.set_sensitive(not state.busy)

            self.target_high_item.set_active(state.toggle_target == DimmingState.HIGH)
            self.target_med_item.set_active(state.toggle_target == DimmingState.MEDIUM)
            self.target_low_item.set_active(state.toggle_target == DimmingState.LOW)
            self.enforce_item.set_active(state.enforce_mode)
            self.autostart_item.set_active(state.autostart_enabled)
            self.copy_diag_item.set_sensitive(not state.busy)
        finally:
            self._syncing = False


def _run_appindicator_backend(
    namespace: str,
    controller: TrayController,
    icon_dir: Path,
) -> int:
    IndicatorMod, Gtk, GLib, Gdk, _ = _try_import_indicator(namespace)
    controller.backend_name = namespace

    exiting = [False]

    def _quit_safely() -> None:
        if exiting[0]:
            return
        exiting[0] = True
        bundle.header_item.set_label("Exiting safely...")
        bundle.exit_item.set_sensitive(False)

        def _finish() -> None:
            controller.shutdown()
            GLib.idle_add(Gtk.main_quit)

        threading.Thread(target=_finish, daemon=True).start()

    bundle = _GtkMenuBundle(Gtk, GLib, Gdk, controller, _quit_safely)

    ind = IndicatorMod.Indicator.new(
        "xiaomi-gpro27i-local-dimming",
        ICON_NAMES["busy"],
        IndicatorMod.IndicatorCategory.HARDWARE,
    )
    ind.set_icon_theme_path(str(icon_dir))
    ind.set_status(IndicatorMod.IndicatorStatus.ACTIVE)
    ind.set_title("Xiaomi G Pro 27i Local Dimming")
    ind.set_menu(bundle.menu)
    ind.set_secondary_activate_target(bundle.toggle_item)

    def _on_state(state: TrayUiState) -> None:
        def _apply() -> bool:
            if exiting[0]:
                return False
            icon_name = ICON_NAMES.get(state.icon_kind, ICON_NAMES["off"])
            ind.set_icon_full(icon_name, state.tooltip)
            ind.set_title(state.tooltip)
            bundle.apply_state(state)
            return False

        GLib.idle_add(_apply)

    controller.set_state_listener(_on_state)
    controller.request_warm_status()

    # Handle SIGINT / SIGTERM cleanly via GLib Unix signal source
    try:
        GLib.unix_signal_add(GLib.PRIORITY_DEFAULT, signal.SIGINT, lambda: (_quit_safely(), False)[1])
        GLib.unix_signal_add(GLib.PRIORITY_DEFAULT, signal.SIGTERM, lambda: (_quit_safely(), False)[1])
    except Exception:
        pass

    from .sni_dbus import attach_dbus_wake_monitor
    cleanup_wake = attach_dbus_wake_monitor(controller)
    try:
        Gtk.main()
    finally:
        cleanup_wake()
    return 0


def _run_gtk_statusicon_backend(
    controller: TrayController,
    icon_paths: Dict[str, Path],
) -> int:
    _, Gtk, GLib, Gdk, GdkPixbuf = _try_import_gtk()
    controller.backend_name = "Gtk.StatusIcon"

    exiting = [False]

    def _quit_safely() -> None:
        if exiting[0]:
            return
        exiting[0] = True
        bundle.header_item.set_label("Exiting safely...")
        bundle.exit_item.set_sensitive(False)

        def _finish() -> None:
            controller.shutdown()
            GLib.idle_add(Gtk.main_quit)

        threading.Thread(target=_finish, daemon=True).start()

    bundle = _GtkMenuBundle(Gtk, GLib, Gdk, controller, _quit_safely)
    pixbufs = {k: GdkPixbuf.Pixbuf.new_from_file(str(p)) for k, p in icon_paths.items()}

    status_icon = Gtk.StatusIcon()
    status_icon.set_from_pixbuf(pixbufs["busy"])
    status_icon.set_tooltip_text("Xiaomi G Pro 27i Local Dimming")
    status_icon.set_visible(True)

    # Left click toggles (with 400ms debounce); right click opens menu
    status_icon.connect("activate", lambda _si: controller.request_toggle_debounced())
    status_icon.connect(
        "popup-menu",
        lambda _si, btn, t: bundle.menu.popup(None, None, None, None, btn, t),
    )

    def _on_state(state: TrayUiState) -> None:
        def _apply() -> bool:
            if exiting[0]:
                return False
            pb = pixbufs.get(state.icon_kind, pixbufs["off"])
            status_icon.set_from_pixbuf(pb)
            status_icon.set_tooltip_text(state.tooltip)
            bundle.apply_state(state)
            return False

        GLib.idle_add(_apply)

    controller.set_state_listener(_on_state)
    controller.request_warm_status()

    try:
        GLib.unix_signal_add(GLib.PRIORITY_DEFAULT, signal.SIGINT, lambda: (_quit_safely(), False)[1])
        GLib.unix_signal_add(GLib.PRIORITY_DEFAULT, signal.SIGTERM, lambda: (_quit_safely(), False)[1])
    except Exception:
        pass

    from .sni_dbus import attach_dbus_wake_monitor
    cleanup_wake = attach_dbus_wake_monitor(controller)
    try:
        Gtk.main()
    finally:
        cleanup_wake()
    return 0


# =========================================================================
# Qt (PyQt6 / PySide6 / PyQt5) QSystemTrayIcon Backend
# =========================================================================

def _try_import_qt():
    for pkg in ("PyQt6", "PySide6", "PyQt5"):
        try:
            if pkg == "PyQt6":
                from PyQt6 import QtCore, QtGui, QtWidgets
                sig = QtCore.pyqtSignal
            elif pkg == "PySide6":
                from PySide6 import QtCore, QtGui, QtWidgets
                sig = QtCore.Signal
            else:
                from PyQt5 import QtCore, QtGui, QtWidgets
                sig = QtCore.pyqtSignal
            return (pkg, QtCore, QtGui, QtWidgets, sig)
        except Exception:
            continue
    raise ImportError("No Qt Python bindings (PyQt6/PySide6/PyQt5) available.")


def _run_qt_tray_backend(
    controller: TrayController,
    icon_paths: Dict[str, Path],
) -> int:
    pkg, QtCore, QtGui, QtWidgets, SignalCls = _try_import_qt()
    app = QtWidgets.QApplication.instance() or QtWidgets.QApplication(sys.argv[:1])
    app.setQuitOnLastWindowClosed(False)

    if not QtWidgets.QSystemTrayIcon.isSystemTrayAvailable():
        raise RuntimeError(f"{pkg} QSystemTrayIcon reports no system tray available.")

    controller.backend_name = f"{pkg}.QSystemTrayIcon"

    class _Bridge(QtCore.QObject):
        state_sig = SignalCls(object)
        diag_sig = SignalCls(str)
        clip_fallback_sig = SignalCls(str)
        quit_sig = SignalCls()

    bridge = _Bridge()
    icons = {k: QtGui.QIcon(str(p)) for k, p in icon_paths.items()}
    tray = QtWidgets.QSystemTrayIcon(icons["busy"])
    tray.setToolTip("Xiaomi G Pro 27i Local Dimming")

    menu = QtWidgets.QMenu()
    header_act = menu.addAction("Initializing...")
    header_act.setEnabled(False)
    menu.addSeparator()

    toggle_act = menu.addAction("Toggle (Off <-> High)")
    toggle_act.triggered.connect(lambda: controller.request_toggle())
    menu.addSeparator()

    ActionGroupCls = getattr(QtGui, "QActionGroup", None) or getattr(QtWidgets, "QActionGroup", None)
    mode_group = ActionGroupCls(menu) if ActionGroupCls is not None else None
    if mode_group is not None:
        mode_group.setExclusive(True)

    mode_actions: Dict[DimmingState, object] = {}
    syncing = [False]
    current_mode_box = [DimmingState.UNKNOWN]
    for mode, label in (
        (DimmingState.HIGH, "High"),
        (DimmingState.MEDIUM, "Medium"),
        (DimmingState.LOW, "Low"),
        (DimmingState.OFF, "Off"),
    ):
        act = menu.addAction(label)
        act.setCheckable(True)
        if mode_group is not None:
            mode_group.addAction(act)
        act.triggered.connect(
            lambda _checked=False, m=mode: (not syncing[0]) and (current_mode_box[0] != m) and controller.request_set_mode(m)
        )
        mode_actions[mode] = act

    menu.addSeparator()
    settings_menu = menu.addMenu("Settings")

    target_group = ActionGroupCls(settings_menu) if ActionGroupCls is not None else None
    if target_group is not None:
        target_group.setExclusive(True)

    tgt_high_act = settings_menu.addAction("Toggle Target: High")
    tgt_high_act.setCheckable(True)
    if target_group is not None:
        target_group.addAction(tgt_high_act)
    tgt_high_act.triggered.connect(
        lambda _checked=False: (not syncing[0]) and controller.set_toggle_target(DimmingState.HIGH)
    )

    tgt_med_act = settings_menu.addAction("Toggle Target: Medium")
    tgt_med_act.setCheckable(True)
    if target_group is not None:
        target_group.addAction(tgt_med_act)
    tgt_med_act.triggered.connect(
        lambda _checked=False: (not syncing[0]) and controller.set_toggle_target(DimmingState.MEDIUM)
    )

    tgt_low_act = settings_menu.addAction("Toggle Target: Low")
    tgt_low_act.setCheckable(True)
    if target_group is not None:
        target_group.addAction(tgt_low_act)
    tgt_low_act.triggered.connect(
        lambda _checked=False: (not syncing[0]) and controller.set_toggle_target(DimmingState.LOW)
    )

    settings_menu.addSeparator()
    enforce_act = settings_menu.addAction("Enforce Chosen Mode")
    enforce_act.setCheckable(True)
    enforce_act.triggered.connect(
        lambda checked=False: (not syncing[0]) and controller.set_enforce_mode(bool(checked))
    )

    autostart_act = settings_menu.addAction("Start on Login")
    autostart_act.setCheckable(True)
    autostart_act.triggered.connect(
        lambda checked=False: (not syncing[0]) and controller.set_autostart(bool(checked))
    )

    settings_menu.addSeparator()
    copy_diag_act = settings_menu.addAction("Copy Diagnostics")
    copy_diag_act.triggered.connect(lambda: controller.request_diagnostics(lambda txt: bridge.diag_sig.emit(txt)))

    hotkey_act = settings_menu.addAction("How to Bind Global Hotkey...")

    def _set_qt_clipboard(text: str) -> None:
        try:
            app.clipboard().setText(text)
        except Exception:
            pass

    bridge.clip_fallback_sig.connect(_set_qt_clipboard)

    def _copy_qt(text: str) -> None:
        copy_to_clipboard_async(
            text,
            lambda ok: (not ok) and bridge.clip_fallback_sig.emit(text),
        )

    def _show_hotkey() -> None:
        cmd = _detect_cli_hint()
        msg = QtWidgets.QMessageBox()
        msg.setWindowTitle("Xiaomi G Pro 27i — Global Hotkey")
        msg.setText("Global Hotkey Setup")
        msg.setInformativeText(format_hotkey_guide(cmd))
        copy_btn = msg.addButton("Copy Command", QtWidgets.QMessageBox.ButtonRole.ActionRole)
        msg.addButton(QtWidgets.QMessageBox.StandardButton.Close)
        msg.exec() if hasattr(msg, "exec") else msg.exec_()
        if msg.clickedButton() == copy_btn:
            _copy_qt(cmd)

    hotkey_act.triggered.connect(_show_hotkey)

    def _on_diag(diag_text: str) -> None:
        _copy_qt(diag_text)
        msg = QtWidgets.QMessageBox()
        msg.setWindowTitle("Xiaomi G Pro 27i Diagnostics")
        msg.setText("Diagnostics copied to clipboard")
        msg.setInformativeText(diag_text)
        msg.exec() if hasattr(msg, "exec") else msg.exec_()

    bridge.diag_sig.connect(_on_diag)

    menu.addSeparator()
    exiting = [False]
    exit_act = menu.addAction("Exit")

    def _quit_safely() -> None:
        if exiting[0]:
            return
        exiting[0] = True
        header_act.setText("Exiting safely...")
        exit_act.setEnabled(False)

        def _finish() -> None:
            controller.shutdown()
            bridge.quit_sig.emit()

        threading.Thread(target=_finish, daemon=True).start()

    exit_act.triggered.connect(_quit_safely)
    bridge.quit_sig.connect(app.quit)

    def _on_activated(reason) -> None:
        trigger_val = getattr(QtWidgets.QSystemTrayIcon, "Trigger", None)
        if trigger_val is None:
            trigger_val = QtWidgets.QSystemTrayIcon.ActivationReason.Trigger
        if reason == trigger_val:
            controller.request_toggle_debounced()

    tray.activated.connect(_on_activated)
    tray.setContextMenu(menu)

    def _apply_state(state: TrayUiState) -> None:
        if exiting[0]:
            return
        syncing[0] = True
        try:
            current_mode_box[0] = state.current_mode
            tray.setIcon(icons.get(state.icon_kind, icons["off"]))
            tray.setToolTip(state.tooltip)
            header_act.setText(state.status_label)
            toggle_act.setText(f"Toggle (Off <-> {state.toggle_target.value})")
            toggle_act.setEnabled(not state.busy)
            for m, act in mode_actions.items():
                act.setChecked(state.current_mode == m)
                act.setEnabled(not state.busy)
            tgt_high_act.setChecked(state.toggle_target == DimmingState.HIGH)
            tgt_med_act.setChecked(state.toggle_target == DimmingState.MEDIUM)
            tgt_low_act.setChecked(state.toggle_target == DimmingState.LOW)
            enforce_act.setChecked(state.enforce_mode)
            autostart_act.setChecked(state.autostart_enabled)
            copy_diag_act.setEnabled(not state.busy)
        finally:
            syncing[0] = False

    bridge.state_sig.connect(_apply_state)
    controller.set_state_listener(lambda st: bridge.state_sig.emit(st))
    tray.show()
    controller.request_warm_status()

    # Attach background D-Bus wake monitor so Enforce Chosen Mode survives sleep/unlock on Qt (#27).
    from .sni_dbus import start_background_dbus_wake_monitor
    cleanup_wake = start_background_dbus_wake_monitor(controller)

    # Zero-polling SIGINT/SIGTERM wakeup via socketpair + QSocketNotifier so Qt exits cleanly (#27).
    sig_r, sig_w = socket.socketpair()
    sig_r.setblocking(False)
    sig_w.setblocking(False)
    old_wakeup_fd = signal.set_wakeup_fd(sig_w.fileno(), warn_on_full_buffer=False)
    notifier_type = getattr(QtCore.QSocketNotifier, "Read", None)
    if notifier_type is None:
        notifier_type = QtCore.QSocketNotifier.Type.Read
    sig_notifier = QtCore.QSocketNotifier(sig_r.fileno(), notifier_type)

    def _on_sig_ready(_fd=None) -> None:
        try:
            sig_r.recv(64)
        except OSError:
            pass
        _quit_safely()

    sig_notifier.activated.connect(_on_sig_ready)
    signal.signal(signal.SIGINT, lambda *_: None)
    signal.signal(signal.SIGTERM, lambda *_: None)

    try:
        return int(app.exec() if hasattr(app, "exec") else app.exec_())
    finally:
        sig_notifier.setEnabled(False)
        try:
            signal.set_wakeup_fd(old_wakeup_fd)
        except Exception:
            pass
        for s in (sig_r, sig_w):
            try:
                s.close()
            except OSError:
                pass
        cleanup_wake()


# =========================================================================
# Compact Popup Window Fallback (No Tray Host — e.g., Stock GNOME Wayland)
# =========================================================================

_NO_TRAY_TIP = (
    "Tip: No system tray host detected. On GNOME, install the "
    "'AppIndicator and KStatusNotifierItem Support' extension to dock in the top bar."
)


def _run_gtk_window_fallback(controller: TrayController, icon_paths: Dict[str, Path]) -> int:
    _, Gtk, GLib, Gdk, _ = _try_import_gtk()
    controller.backend_name = "Gtk.Window(fallback)"

    exiting = [False]
    syncing = [False]

    win = Gtk.Window(title="Xiaomi G Pro 27i Local Dimming")
    win.set_default_size(340, 260)
    win.set_border_width(12)
    win.set_resizable(False)
    try:
        win.set_icon_from_file(str(icon_paths["on"]))
    except Exception:
        pass

    vbox = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=8)
    win.add(vbox)

    header_lbl = Gtk.Label(label="Initializing...")
    header_lbl.set_xalign(0.0)
    vbox.pack_start(header_lbl, False, False, 0)

    toggle_btn = Gtk.Button(label="Toggle (Off <-> High)")
    toggle_btn.connect("clicked", lambda _b: controller.request_toggle())
    vbox.pack_start(toggle_btn, False, False, 2)

    mode_row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
    mode_btns: Dict[DimmingState, object] = {}
    for mode, label in (
        (DimmingState.HIGH, "High"),
        (DimmingState.MEDIUM, "Medium"),
        (DimmingState.LOW, "Low"),
        (DimmingState.OFF, "Off"),
    ):
        btn = Gtk.Button(label=label)
        btn.connect("clicked", lambda _b, m=mode: controller.request_set_mode(m))
        mode_row.pack_start(btn, True, True, 0)
        mode_btns[mode] = btn
    vbox.pack_start(mode_row, False, False, 2)

    vbox.pack_start(Gtk.Separator(orientation=Gtk.Orientation.HORIZONTAL), False, False, 4)

    target_row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
    target_row.pack_start(Gtk.Label(label="Toggle Target:"), False, False, 0)
    rb_high = Gtk.RadioButton.new_with_label_from_widget(None, "High")
    rb_med = Gtk.RadioButton.new_with_label_from_widget(rb_high, "Medium")
    rb_low = Gtk.RadioButton.new_with_label_from_widget(rb_high, "Low")
    rb_high.connect("toggled", lambda w: (not syncing[0]) and w.get_active() and controller.set_toggle_target(DimmingState.HIGH))
    rb_med.connect("toggled", lambda w: (not syncing[0]) and w.get_active() and controller.set_toggle_target(DimmingState.MEDIUM))
    rb_low.connect("toggled", lambda w: (not syncing[0]) and w.get_active() and controller.set_toggle_target(DimmingState.LOW))
    target_row.pack_start(rb_high, False, False, 0)
    target_row.pack_start(rb_med, False, False, 0)
    target_row.pack_start(rb_low, False, False, 0)
    vbox.pack_start(target_row, False, False, 0)

    enforce_chk = Gtk.CheckButton(label="Enforce Chosen Mode (re-apply after wake/resume)")
    enforce_chk.connect("toggled", lambda w: (not syncing[0]) and controller.set_enforce_mode(bool(w.get_active())))
    vbox.pack_start(enforce_chk, False, False, 0)

    autostart_chk = Gtk.CheckButton(label="Start on Login (~/.config/autostart)")
    autostart_chk.connect("toggled", lambda w: (not syncing[0]) and controller.set_autostart(bool(w.get_active())))
    vbox.pack_start(autostart_chk, False, False, 0)

    util_row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
    diag_btn = Gtk.Button(label="Copy Diagnostics")
    hotkey_btn = Gtk.Button(label="Hotkey Guide")
    util_row.pack_start(diag_btn, True, True, 0)
    util_row.pack_start(hotkey_btn, True, True, 0)
    vbox.pack_start(util_row, False, False, 2)

    tip_lbl = Gtk.Label(label=_NO_TRAY_TIP)
    tip_lbl.set_line_wrap(True)
    tip_lbl.set_max_width_chars(44)
    tip_lbl.set_xalign(0.0)
    vbox.pack_start(tip_lbl, False, False, 4)

    def _copy_text(text: str) -> None:
        def _fallback(ok: bool) -> None:
            if ok:
                return
            def _ui() -> bool:
                try:
                    cb = Gtk.Clipboard.get(Gdk.SELECTION_CLIPBOARD)
                    cb.set_text(text, -1)
                    cb.store()
                except Exception:
                    pass
                return False
            GLib.idle_add(_ui)

        copy_to_clipboard_async(text, _fallback)

    def _on_diag_click(_b) -> None:
        def _done(txt: str) -> None:
            def _ui() -> bool:
                _copy_text(txt)
                header_lbl.set_label("Diagnostics copied to clipboard")
                return False
            GLib.idle_add(_ui)
        controller.request_diagnostics(_done)

    def _on_hotkey_click(_b) -> None:
        cmd = _detect_cli_hint()
        dlg = Gtk.MessageDialog(
            transient_for=win,
            flags=0,
            message_type=Gtk.MessageType.INFO,
            buttons=Gtk.ButtonsType.NONE,
            text="Global Hotkey Setup",
        )
        dlg.format_secondary_text(format_hotkey_guide(cmd))
        dlg.add_button("Copy Command", 1)
        dlg.add_button("Close", Gtk.ResponseType.CLOSE)
        if dlg.run() == 1:
            _copy_text(cmd)
        dlg.destroy()

    diag_btn.connect("clicked", _on_diag_click)
    hotkey_btn.connect("clicked", _on_hotkey_click)

    def _quit_safely(*_args) -> bool:
        if exiting[0]:
            return True
        exiting[0] = True
        header_lbl.set_label("Exiting safely...")
        win.set_sensitive(False)

        def _finish() -> None:
            controller.shutdown()
            GLib.idle_add(Gtk.main_quit)

        threading.Thread(target=_finish, daemon=True).start()
        return True

    win.connect("delete-event", _quit_safely)

    def _on_state(state: TrayUiState) -> None:
        def _apply() -> bool:
            if exiting[0]:
                return False
            syncing[0] = True
            try:
                header_lbl.set_label(state.status_label)
                toggle_btn.set_label(f"Toggle (Off <-> {state.toggle_target.value})")
                toggle_btn.set_sensitive(not state.busy)
                for m, btn in mode_btns.items():
                    btn.set_sensitive(not state.busy)
                    btn.set_label(f"● {m.value}" if state.current_mode == m else m.value)
                rb_high.set_active(state.toggle_target == DimmingState.HIGH)
                rb_med.set_active(state.toggle_target == DimmingState.MEDIUM)
                rb_low.set_active(state.toggle_target == DimmingState.LOW)
                enforce_chk.set_active(state.enforce_mode)
                autostart_chk.set_active(state.autostart_enabled)
                diag_btn.set_sensitive(not state.busy)
            finally:
                syncing[0] = False
            return False

        GLib.idle_add(_apply)

    controller.set_state_listener(_on_state)
    win.show_all()
    controller.request_warm_status()
    from .sni_dbus import attach_dbus_wake_monitor
    cleanup_wake = attach_dbus_wake_monitor(controller)
    try:
        Gtk.main()
    finally:
        cleanup_wake()
    return 0


def _run_tk_window_fallback(controller: TrayController) -> int:
    import tkinter as tk
    from tkinter import messagebox

    controller.backend_name = "tkinter(fallback)"
    root = tk.Tk()
    root.title("Xiaomi G Pro 27i Local Dimming")
    root.resizable(False, False)

    status_var = tk.StringVar(value="Initializing...")
    target_var = tk.StringVar(value="High")
    enforce_var = tk.BooleanVar(value=False)
    autostart_var = tk.BooleanVar(value=False)
    exiting = [False]
    syncing = [False]

    frame = tk.Frame(root, padx=12, pady=12)
    frame.pack(fill="both", expand=True)

    tk.Label(frame, textvariable=status_var, anchor="w", font=("TkDefaultFont", 10, "bold")).pack(fill="x", pady=(0, 8))
    toggle_btn = tk.Button(frame, text="Toggle (Off <-> High)", command=controller.request_toggle)
    toggle_btn.pack(fill="x", pady=(0, 6))

    row = tk.Frame(frame)
    row.pack(fill="x", pady=(0, 8))
    mode_btns: Dict[DimmingState, tk.Button] = {}
    for mode in (DimmingState.HIGH, DimmingState.MEDIUM, DimmingState.LOW, DimmingState.OFF):
        b = tk.Button(row, text=mode.value, command=lambda m=mode: controller.request_set_mode(m))
        b.pack(side="left", expand=True, fill="x", padx=2)
        mode_btns[mode] = b

    t_row = tk.Frame(frame)
    t_row.pack(fill="x", pady=(0, 4))
    tk.Label(t_row, text="Toggle Target:").pack(side="left")
    tk.Radiobutton(
        t_row, text="High", variable=target_var, value="High",
        command=lambda: (not syncing[0]) and controller.set_toggle_target(DimmingState.HIGH),
    ).pack(side="left")
    tk.Radiobutton(
        t_row, text="Medium", variable=target_var, value="Medium",
        command=lambda: (not syncing[0]) and controller.set_toggle_target(DimmingState.MEDIUM),
    ).pack(side="left")
    tk.Radiobutton(
        t_row, text="Low", variable=target_var, value="Low",
        command=lambda: (not syncing[0]) and controller.set_toggle_target(DimmingState.LOW),
    ).pack(side="left")

    tk.Checkbutton(
        frame, text="Enforce Chosen Mode (re-apply after wake/resume)", variable=enforce_var,
        command=lambda: (not syncing[0]) and controller.set_enforce_mode(bool(enforce_var.get())),
    ).pack(anchor="w", pady=(0, 2))

    tk.Checkbutton(
        frame, text="Start on Login (~/.config/autostart)", variable=autostart_var,
        command=lambda: (not syncing[0]) and controller.set_autostart(bool(autostart_var.get())),
    ).pack(anchor="w", pady=(0, 6))

    u_row = tk.Frame(frame)
    u_row.pack(fill="x", pady=(0, 8))

    def _copy_tk(text: str) -> None:
        def _fallback(ok: bool) -> None:
            if ok:
                return
            def _ui() -> None:
                try:
                    root.clipboard_clear()
                    root.clipboard_append(text)
                except Exception:
                    pass
            root.after(0, _ui)

        copy_to_clipboard_async(text, _fallback)

    def _on_diag() -> None:
        def _done(txt: str) -> None:
            def _ui() -> None:
                _copy_tk(txt)
                messagebox.showinfo("Xiaomi G Pro 27i Diagnostics", f"Copied to clipboard:\n\n{txt}")
            root.after(0, _ui)
        controller.request_diagnostics(_done)

    def _on_hotkey() -> None:
        cmd = _detect_cli_hint()
        _copy_tk(cmd)
        messagebox.showinfo("Global Hotkey Setup", format_hotkey_guide(cmd) + "\n\n(Command copied to clipboard)")

    tk.Button(u_row, text="Copy Diagnostics", command=_on_diag).pack(side="left", expand=True, fill="x", padx=2)
    tk.Button(u_row, text="Hotkey Guide", command=_on_hotkey).pack(side="left", expand=True, fill="x", padx=2)

    tk.Label(frame, text=_NO_TRAY_TIP, wraplength=320, justify="left", fg="#666666").pack(fill="x")

    def _quit_safely() -> None:
        if exiting[0]:
            return
        exiting[0] = True
        status_var.set("Exiting safely...")

        def _finish() -> None:
            controller.shutdown()
            root.after(0, root.destroy)

        threading.Thread(target=_finish, daemon=True).start()

    root.protocol("WM_DELETE_WINDOW", _quit_safely)

    def _on_state(state: TrayUiState) -> None:
        def _apply() -> None:
            if exiting[0]:
                return
            syncing[0] = True
            try:
                status_var.set(state.status_label)
                toggle_btn.config(
                    text=f"Toggle (Off <-> {state.toggle_target.value})",
                    state="disabled" if state.busy else "normal",
                )
                for m, b in mode_btns.items():
                    b.config(
                        text=f"● {m.value}" if state.current_mode == m else m.value,
                        state="disabled" if state.busy else "normal",
                    )
                target_var.set(state.toggle_target.value)
                enforce_var.set(state.enforce_mode)
                autostart_var.set(state.autostart_enabled)
            finally:
                syncing[0] = False

        root.after(0, _apply)

    controller.set_state_listener(_on_state)
    controller.request_warm_status()
    from .sni_dbus import start_background_dbus_wake_monitor
    cleanup_wake = start_background_dbus_wake_monitor(controller)
    try:
        root.mainloop()
    finally:
        cleanup_wake()
    return 0


# =========================================================================
# Backend Auto-Detection & Entry Point
# =========================================================================

def select_and_run_backend(
    backend_pref: str,
    controller: TrayController,
    icon_dir: Path,
    icon_paths: Dict[str, Path],
) -> int:
    pref = backend_pref.lower().strip()
    errors: List[str] = []

    if pref == "sni-dbus":
        from .sni_dbus import run_sni_dbus_backend
        return run_sni_dbus_backend(controller, icon_dir, _detect_cli_hint)
    if pref == "ayatana":
        return _run_appindicator_backend("AyatanaAppIndicator3", controller, icon_dir)
    if pref == "appindicator":
        return _run_appindicator_backend("AppIndicator3", controller, icon_dir)
    if pref == "gtk-statusicon":
        return _run_gtk_statusicon_backend(controller, icon_paths)
    if pref == "qt":
        return _run_qt_tray_backend(controller, icon_paths)
    if pref == "window":
        try:
            return _run_gtk_window_fallback(controller, icon_paths)
        except Exception:
            return _run_tk_window_fallback(controller)

    # Auto-detect in strict priority order:
    # 0. Native Gio D-Bus StatusNotifierItem (zero GTK3 loaded, ~half the RAM, native left-click toggle)
    # 1. AyatanaAppIndicator3 -> 2. AppIndicator3 (when StatusNotifierWatcher exists)
    sni_available = has_status_notifier_watcher()
    if sni_available:
        try:
            from .sni_dbus import run_sni_dbus_backend
            return run_sni_dbus_backend(controller, icon_dir, _detect_cli_hint)
        except Exception as ex:
            errors.append(f"sni-dbus: {ex}")
        for ns in ("AyatanaAppIndicator3", "AppIndicator3"):
            try:
                return _run_appindicator_backend(ns, controller, icon_dir)
            except Exception as ex:
                errors.append(f"{ns}: {ex}")

    # 3. Gtk.StatusIcon (X11 / XFCE classic tray)
    if _is_x11_session():
        try:
            return _run_gtk_statusicon_backend(controller, icon_paths)
        except Exception as ex:
            errors.append(f"Gtk.StatusIcon: {ex}")

    # 4. PyQt6 / PySide6 / PyQt5 QSystemTrayIcon (KDE / Qt tray fallback)
    if sni_available or _is_x11_session():
        try:
            return _run_qt_tray_backend(controller, icon_paths)
        except Exception as ex:
            errors.append(f"Qt: {ex}")

    # 5. Clean compact popup window fallback (e.g., stock GNOME Wayland without AppIndicator extension)
    for fallback_name, runner in (
        ("Gtk.Window", lambda: _run_gtk_window_fallback(controller, icon_paths)),
        ("tkinter", lambda: _run_tk_window_fallback(controller)),
    ):
        try:
            return runner()
        except Exception as ex:
            errors.append(f"{fallback_name}: {ex}")

    sys.stderr.write(
        "Could not start any Linux GUI/tray backend.\n"
        + "\n".join(f"  - {e}" for e in errors)
        + "\nUse the pure CLI (`xiaomi-dimming-linux`) or install python3-gobject + gtk3 / PySide6.\n"
    )
    controller.shutdown()
    return 1


def main(argv: Optional[Sequence[str]] = None) -> int:
    args = list(sys.argv[1:] if argv is None else argv)

    # If user passes a CLI subcommand (probe/status/toggle/high/medium/low/off), delegate to CLI!
    for a in args:
        if a.lower() in _CLI_COMMANDS:
            return run_cli(args)

    backend_pref = "auto"
    explicit_bus: Optional[str] = None
    i = 0
    while i < len(args):
        raw = args[i].strip()
        al = raw.lower()
        if al in ("--help", "-h"):
            _print_gui_usage()
            return 0
        if al == "--tray":
            i += 1
            continue
        if al == "--backend":
            if i + 1 >= len(args):
                sys.stderr.write("Missing value for --backend\n")
                return 2
            backend_pref = args[i + 1].strip().lower()
            if backend_pref not in ("auto", "sni-dbus", "ayatana", "appindicator", "gtk-statusicon", "qt", "window"):
                sys.stderr.write(f"Unknown --backend: {backend_pref}\n")
                return 2
            i += 2
            continue
        if al == "--bus":
            if i + 1 >= len(args):
                sys.stderr.write("Missing value for --bus\n")
                return 2
            explicit_bus = args[i + 1].strip()
            i += 2
            continue
        sys.stderr.write(f"Unknown option: {raw}\n")
        _print_gui_usage()
        return 2

    # Set Linux process name so System Monitor shows "Xiaomi Dimming" instead of "python3"
    set_process_name("Xiaomi Dimming")

    # Enforce single-instance tray lock
    inst_lock = SingleInstanceLock()
    if not inst_lock.try_acquire():
        sys.stderr.write("Xiaomi G Pro 27i tray is already running.\n")
        return 0

    try:
        settings = CliSettings.load()
        autostart = AutostartManager()
        icon_dir, icon_paths = ensure_icon_theme_dir()
        mgr = create_linux_session_manager(
            explicit_bus=explicit_bus,
            allow_unknown_firmware=settings.allow_unknown_firmware,
        )
        controller = TrayController(
            manager=mgr,
            settings=settings,
            autostart=autostart,
        )
        hdr_watcher = None
        try:
            from .wayland_hdr import WaylandHdrWatcher

            hdr_watcher = WaylandHdrWatcher(
                on_hdr_changed=lambda is_hdr, out_name: controller.on_hdr_state_changed(
                    is_hdr,
                    output_name=out_name,
                    hdr_source=hdr_watcher.active_protocol if hdr_watcher is not None else "wayland",
                ),
            )
            if hdr_watcher.start():
                controller.set_connector_listener(hdr_watcher.set_target_connector)
            else:
                hdr_watcher = None
        except Exception:
            hdr_watcher = None
        try:
            return select_and_run_backend(backend_pref, controller, icon_dir, icon_paths)
        finally:
            if hdr_watcher is not None:
                try:
                    hdr_watcher.stop()
                except Exception:
                    pass
            controller.shutdown()
    finally:
        inst_lock.release()


if __name__ == "__main__":
    raise SystemExit(main())
