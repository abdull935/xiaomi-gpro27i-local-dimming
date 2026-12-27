"""Ultra-lightweight native Gio D-Bus StatusNotifierItem + com.canonical.dbusmenu tray backend.

Avoids loading GTK3/Gdk/Cairo/Pango/HarfBuzz/Wayland (~18 MB RAM saved!) while giving:
  - Native desktop dark/light menu theming on KDE Plasma, GNOME (AppIndicator), Waybar, XFCE, Cinnamon
  - Native left-click Toggle (400 ms debounced) + right-click context menu
  - Zero polling, 0% idle CPU, safe in-flight DDC/CI shutdown
"""

from __future__ import annotations

import shutil
import signal
import subprocess
import threading
from pathlib import Path
from typing import Callable, Dict, List, Optional, Tuple

from .gui_core import (
    TrayController,
    TrayUiState,
    copy_to_clipboard,
    copy_to_clipboard_async,
    format_hotkey_guide,
    trim_memory,
)
from .icons import ICON_NAMES
from .protocol import DimmingState

_SNI_XML = """
<node>
  <interface name="org.kde.StatusNotifierItem">
    <method name="ContextMenu">
      <arg name="x" type="i" direction="in"/>
      <arg name="y" type="i" direction="in"/>
    </method>
    <method name="Activate">
      <arg name="x" type="i" direction="in"/>
      <arg name="y" type="i" direction="in"/>
    </method>
    <method name="SecondaryActivate">
      <arg name="x" type="i" direction="in"/>
      <arg name="y" type="i" direction="in"/>
    </method>
    <method name="Scroll">
      <arg name="delta" type="i" direction="in"/>
      <arg name="orientation" type="s" direction="in"/>
    </method>
    <signal name="NewTitle"/>
    <signal name="NewIcon"/>
    <signal name="NewAttentionIcon"/>
    <signal name="NewOverlayIcon"/>
    <signal name="NewToolTip"/>
    <signal name="NewStatus">
      <arg name="status" type="s"/>
    </signal>
    <property name="Category" type="s" access="read"/>
    <property name="Id" type="s" access="read"/>
    <property name="Title" type="s" access="read"/>
    <property name="Status" type="s" access="read"/>
    <property name="WindowId" type="i" access="read"/>
    <property name="IconName" type="s" access="read"/>
    <property name="IconThemePath" type="s" access="read"/>
    <property name="Menu" type="o" access="read"/>
    <property name="ItemIsMenu" type="b" access="read"/>
    <property name="ToolTip" type="(sa(iiay)ss)" access="read"/>
  </interface>
</node>
"""

_DBUSMENU_XML = """
<node>
  <interface name="com.canonical.dbusmenu">
    <method name="GetLayout">
      <arg name="parentId" type="i" direction="in"/>
      <arg name="recursionDepth" type="i" direction="in"/>
      <arg name="propertyNames" type="as" direction="in"/>
      <arg name="revision" type="u" direction="out"/>
      <arg name="layout" type="(ia{sv}av)" direction="out"/>
    </method>
    <method name="GetGroupProperties">
      <arg name="ids" type="ai" direction="in"/>
      <arg name="propertyNames" type="as" direction="in"/>
      <arg name="properties" type="a(ia{sv})" direction="out"/>
    </method>
    <method name="GetProperty">
      <arg name="id" type="i" direction="in"/>
      <arg name="name" type="s" direction="in"/>
      <arg name="value" type="v" direction="out"/>
    </method>
    <method name="Event">
      <arg name="id" type="i" direction="in"/>
      <arg name="eventId" type="s" direction="in"/>
      <arg name="data" type="v" direction="in"/>
      <arg name="timestamp" type="u" direction="in"/>
    </method>
    <method name="EventGroup">
      <arg name="events" type="a(isvu)" direction="in"/>
      <arg name="idErrors" type="ai" direction="out"/>
    </method>
    <method name="AboutToShow">
      <arg name="id" type="i" direction="in"/>
      <arg name="needUpdate" type="b" direction="out"/>
    </method>
    <method name="AboutToShowGroup">
      <arg name="ids" type="ai" direction="in"/>
      <arg name="updatesNeeded" type="ai" direction="out"/>
      <arg name="idErrors" type="ai" direction="out"/>
    </method>
    <signal name="ItemsPropertiesUpdated">
      <arg name="updatedProps" type="a(ia{sv})"/>
      <arg name="removedProps" type="a(ias)"/>
    </signal>
    <signal name="LayoutUpdated">
      <arg name="revision" type="u"/>
      <arg name="parent" type="i"/>
    </signal>
    <property name="Version" type="u" access="read"/>
    <property name="TextDirection" type="s" access="read"/>
    <property name="Status" type="s" access="read"/>
    <property name="IconThemePath" type="as" access="read"/>
  </interface>
</node>
"""

# Stable menu item IDs
_ID_ROOT = 0
_ID_HEADER = 1
_ID_SEP1 = 2
_ID_TOGGLE = 3
_ID_SEP2 = 4
_ID_HIGH = 5
_ID_MEDIUM = 6
_ID_LOW = 7
_ID_OFF = 8
_ID_SEP3 = 9
_ID_SETTINGS = 10
_ID_TGT_HIGH = 11
_ID_TGT_MED = 12
_ID_TGT_LOW = 21
_ID_SEP_S1 = 13
_ID_ENFORCE = 20
_ID_AUTOSTART = 14
_ID_SEP_S2 = 15
_ID_DIAG = 16
_ID_HOTKEY = 17
_ID_SEP4 = 18
_ID_EXIT = 19


def attach_dbus_wake_monitor(controller: TrayController) -> Callable[[], None]:
    """Subscribes to standard Linux D-Bus sleep/resume/unlock/DPMS/display-wake signals
    (0% idle CPU, zero polling). Returns a cleanup callback to unsubscribe cleanly.
    """
    subs: List[Tuple[object, int]] = []
    try:
        from gi.repository import Gio
    except Exception:
        return lambda: None

    def _on_bool_false_signal(reason: str, delay_sec: float):
        def _cb(_conn, _sender, _path, _iface, _sig, params) -> None:
            try:
                vals = params.unpack()
                if vals and vals[0] is False:
                    controller.request_enforce_refresh(reason, delay_sec)
            except Exception:
                pass
        return _cb

    def _on_any_wake_signal(reason: str, delay_sec: float):
        def _cb(_conn, _sender, _path, _iface, _sig, _params) -> None:
            try:
                controller.request_enforce_refresh(reason, delay_sec)
            except Exception:
                pass
        return _cb

    def _on_mutter_props(_conn, _sender, _path, _iface, _sig, params) -> None:
        try:
            iface_name, changed, _invalidated = params.unpack()
            if iface_name == "org.gnome.Mutter.DisplayConfig" and changed.get("PowerSaveMode") == 0:
                controller.request_enforce_refresh("GnomeDpmsWake", 2.0)
        except Exception:
            pass

    # System bus: systemd-logind PrepareForSleep(false) & Session.Unlock
    try:
        sys_bus = Gio.bus_get_sync(Gio.BusType.SYSTEM, None)
        sid = sys_bus.signal_subscribe(
            "org.freedesktop.login1",
            "org.freedesktop.login1.Manager",
            "PrepareForSleep",
            "/org/freedesktop/login1",
            None,
            Gio.DBusSignalFlags.NONE,
            _on_bool_false_signal("PrepareForSleep", 2.5),
        )
        subs.append((sys_bus, sid))
        sid2 = sys_bus.signal_subscribe(
            "org.freedesktop.login1",
            "org.freedesktop.login1.Session",
            "Unlock",
            None,
            None,
            Gio.DBusSignalFlags.NONE,
            _on_any_wake_signal("Login1Unlock", 2.0),
        )
        subs.append((sys_bus, sid2))
    except Exception:
        pass

    # Session bus: ScreenSaver ActiveChanged(false), GNOME Mutter DPMS/MonitorsChanged, KDE KScreen/Solid
    try:
        sess_bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
        for iface, reason in (
            ("org.freedesktop.ScreenSaver", "ScreenSaverWake"),
            ("org.gnome.ScreenSaver", "GnomeScreenSaverWake"),
        ):
            sid = sess_bus.signal_subscribe(
                None, iface, "ActiveChanged", None, None,
                Gio.DBusSignalFlags.NONE, _on_bool_false_signal(reason, 2.0),
            )
            subs.append((sess_bus, sid))

        subs.append((sess_bus, sess_bus.signal_subscribe(
            None, "org.freedesktop.DBus.Properties", "PropertiesChanged",
            "/org/gnome/Mutter/DisplayConfig", None,
            Gio.DBusSignalFlags.NONE, _on_mutter_props,
        )))
        subs.append((sess_bus, sess_bus.signal_subscribe(
            None, "org.gnome.Mutter.DisplayConfig", "MonitorsChanged",
            None, None, Gio.DBusSignalFlags.NONE, _on_any_wake_signal("MonitorsChanged", 2.5),
        )))
        subs.append((sess_bus, sess_bus.signal_subscribe(
            None, "org.kde.KScreen", "configChanged",
            None, None, Gio.DBusSignalFlags.NONE, _on_any_wake_signal("KScreenConfigChanged", 2.5),
        )))
        subs.append((sess_bus, sess_bus.signal_subscribe(
            None, "org.kde.Solid.PowerManagement", "resumingFromSuspend",
            None, None, Gio.DBusSignalFlags.NONE, _on_any_wake_signal("KdeResume", 2.5),
        )))
    except Exception:
        pass

    def _cleanup() -> None:
        for b, sid in subs:
            try:
                b.signal_unsubscribe(sid)
            except Exception:
                pass
        subs.clear()

    return _cleanup


def start_background_dbus_wake_monitor(controller: TrayController) -> Callable[[], None]:
    """Runs attach_dbus_wake_monitor() inside a dedicated daemon GLib.MainLoop thread
    so non-GLib frontends (Qt, Tkinter) receive D-Bus sleep/wake/unlock signals at 0.0% idle CPU (#27).
    """
    try:
        from gi.repository import GLib
    except Exception:
        return lambda: None

    ctx = GLib.MainContext.new()
    loop = GLib.MainLoop.new(ctx, False)
    cleanup_box: List[Callable[[], None]] = []
    ready = threading.Event()

    def _run() -> None:
        ctx.push_thread_default()
        try:
            cleanup_box.append(attach_dbus_wake_monitor(controller))
            ready.set()
            loop.run()
        except Exception:
            ready.set()
        finally:
            for fn in cleanup_box:
                try:
                    fn()
                except Exception:
                    pass
            cleanup_box.clear()
            try:
                ctx.pop_thread_default()
            except Exception:
                pass

    thread = threading.Thread(target=_run, name="xiaomi-dbus-wake", daemon=True)
    thread.start()
    ready.wait(timeout=1.0)

    def _stop() -> None:
        try:
            ctx.invoke_full(GLib.PRIORITY_DEFAULT, lambda: (loop.quit(), False)[1])
        except Exception:
            try:
                loop.quit()
            except Exception:
                pass
        thread.join(timeout=1.0)

    return _stop


_CTRL_BUS_NAME = "org.xiaomi.Dimming"
_CTRL_OBJ_PATH = "/org/xiaomi/Dimming"
_CTRL_XML = """
<node>
  <interface name="org.xiaomi.Dimming">
    <method name="Trigger">
      <arg name="command" type="s" direction="in"/>
      <arg name="target" type="s" direction="in"/>
      <arg name="accepted" type="b" direction="out"/>
    </method>
  </interface>
</node>
"""


def _spawn_and_reap(cmd: List[str]) -> None:
    """Launches a fire-and-forget dialog helper and reaps it on a daemon thread (0 zombies, #29)."""
    try:
        proc = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        threading.Thread(target=proc.wait, name="xiaomi-reap", daemon=True).start()
    except OSError:
        pass


def _show_native_info_dialog(title: str, body: str) -> None:
    """Shows an info popup via kdialog / zenity / notify-send without loading GTK3 in-process."""
    if shutil.which("kdialog"):
        _spawn_and_reap(["kdialog", "--title", title, "--msgbox", body])
        return
    if shutil.which("zenity"):
        _spawn_and_reap(["zenity", "--info", "--title", title, "--text", body, "--no-markup"])
        return
    if shutil.which("notify-send"):
        _spawn_and_reap(["notify-send", title, body[:240]])


def run_sni_dbus_backend(
    controller: TrayController,
    icon_dir: Path,
    cli_hint_fn: Callable[[], str],
) -> int:
    from gi.repository import Gio, GLib

    bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
    controller.backend_name = "StatusNotifierItem(D-Bus)"

    state_box: List[TrayUiState] = [controller.get_ui_state()]
    revision = [1]
    exiting = [False]
    loop = GLib.MainLoop()

    def _v_str(s: str):
        return GLib.Variant("s", s)

    def _v_bool(b: bool):
        return GLib.Variant("b", b)

    def _v_int(n: int):
        return GLib.Variant("i", n)

    def _build_menu_map() -> Tuple[Dict[int, Dict[str, object]], Dict[int, List[int]]]:
        st = state_box[0]
        enabled = (not st.busy) and (not exiting[0])
        header = "Exiting safely..." if exiting[0] else st.status_label
        tgt_name = st.toggle_target.value

        props: Dict[int, Dict[str, object]] = {
            _ID_ROOT: {"children-display": _v_str("submenu")},
            _ID_HEADER: {"label": _v_str(header), "enabled": _v_bool(False)},
            _ID_SEP1: {"type": _v_str("separator")},
            _ID_TOGGLE: {"label": _v_str(f"Toggle (Off <-> {tgt_name})"), "enabled": _v_bool(enabled)},
            _ID_SEP2: {"type": _v_str("separator")},
            _ID_HIGH: {
                "label": _v_str("High"),
                "toggle-type": _v_str("radio"),
                "toggle-state": _v_int(1 if st.current_mode == DimmingState.HIGH else 0),
                "enabled": _v_bool(enabled),
            },
            _ID_MEDIUM: {
                "label": _v_str("Medium"),
                "toggle-type": _v_str("radio"),
                "toggle-state": _v_int(1 if st.current_mode == DimmingState.MEDIUM else 0),
                "enabled": _v_bool(enabled),
            },
            _ID_LOW: {
                "label": _v_str("Low"),
                "toggle-type": _v_str("radio"),
                "toggle-state": _v_int(1 if st.current_mode == DimmingState.LOW else 0),
                "enabled": _v_bool(enabled),
            },
            _ID_OFF: {
                "label": _v_str("Off"),
                "toggle-type": _v_str("radio"),
                "toggle-state": _v_int(1 if st.current_mode == DimmingState.OFF else 0),
                "enabled": _v_bool(enabled),
            },
            _ID_SEP3: {"type": _v_str("separator")},
            _ID_SETTINGS: {
                "label": _v_str("Settings"),
                "children-display": _v_str("submenu"),
                "enabled": _v_bool(not exiting[0]),
            },
            _ID_TGT_HIGH: {
                "label": _v_str("Toggle Target: High"),
                "toggle-type": _v_str("radio"),
                "toggle-state": _v_int(1 if st.toggle_target == DimmingState.HIGH else 0),
                "enabled": _v_bool(not exiting[0]),
            },
            _ID_TGT_MED: {
                "label": _v_str("Toggle Target: Medium"),
                "toggle-type": _v_str("radio"),
                "toggle-state": _v_int(1 if st.toggle_target == DimmingState.MEDIUM else 0),
                "enabled": _v_bool(not exiting[0]),
            },
            _ID_TGT_LOW: {
                "label": _v_str("Toggle Target: Low"),
                "toggle-type": _v_str("radio"),
                "toggle-state": _v_int(1 if st.toggle_target == DimmingState.LOW else 0),
                "enabled": _v_bool(not exiting[0]),
            },
            _ID_SEP_S1: {"type": _v_str("separator")},
            _ID_ENFORCE: {
                "label": _v_str("Enforce Chosen Mode"),
                "toggle-type": _v_str("checkmark"),
                "toggle-state": _v_int(1 if st.enforce_mode else 0),
                "enabled": _v_bool(not exiting[0]),
            },
            _ID_AUTOSTART: {
                "label": _v_str("Start on Login"),
                "toggle-type": _v_str("checkmark"),
                "toggle-state": _v_int(1 if st.autostart_enabled else 0),
                "enabled": _v_bool(not exiting[0]),
            },
            _ID_SEP_S2: {"type": _v_str("separator")},
            _ID_DIAG: {"label": _v_str("Copy Diagnostics"), "enabled": _v_bool(enabled)},
            _ID_HOTKEY: {"label": _v_str("How to Bind Global Hotkey..."), "enabled": _v_bool(not exiting[0])},
            _ID_SEP4: {"type": _v_str("separator")},
            _ID_EXIT: {"label": _v_str("Exit"), "enabled": _v_bool(not exiting[0])},
        }
        children: Dict[int, List[int]] = {
            _ID_ROOT: [
                _ID_HEADER, _ID_SEP1, _ID_TOGGLE, _ID_SEP2,
                _ID_HIGH, _ID_MEDIUM, _ID_LOW, _ID_OFF,
                _ID_SEP3, _ID_SETTINGS, _ID_SEP4, _ID_EXIT,
            ],
            _ID_SETTINGS: [
                _ID_TGT_HIGH, _ID_TGT_MED, _ID_TGT_LOW, _ID_SEP_S1,
                _ID_ENFORCE, _ID_AUTOSTART, _ID_SEP_S2, _ID_DIAG, _ID_HOTKEY,
            ],
        }
        return (props, children)

    def _build_layout_node(
        item_id: int,
        depth: int,
        props: Dict[int, Dict[str, object]],
        children: Dict[int, List[int]],
    ):
        item_props = props.get(item_id, {})
        child_variants = []
        if depth != 0 and item_id in children:
            next_depth = depth - 1 if depth > 0 else -1
            for cid in children[item_id]:
                child_variants.append(
                    GLib.Variant("(ia{sv}av)", _build_layout_node(cid, next_depth, props, children))
                )
        return (item_id, item_props, child_variants)

    def _emit_layout_updated() -> None:
        revision[0] += 1
        try:
            props, _ = _build_menu_map()
            dynamic_ids = (
                _ID_HEADER, _ID_TOGGLE,
                _ID_HIGH, _ID_MEDIUM, _ID_LOW, _ID_OFF,
                _ID_TGT_HIGH, _ID_TGT_MED, _ID_TGT_LOW,
                _ID_ENFORCE, _ID_AUTOSTART, _ID_DIAG,
            )
            updated = [(iid, props[iid]) for iid in dynamic_ids if iid in props]
            # Emit explicit ItemsPropertiesUpdated + submenu LayoutUpdated so KDE's libdbusmenu-qt
            # clears deselected radio toggle-state inside Settings instead of leaving two checked.
            bus.emit_signal(
                None, "/MenuBar", "com.canonical.dbusmenu", "ItemsPropertiesUpdated",
                GLib.Variant("(a(ia{sv})a(ias))", (updated, [])),
            )
            bus.emit_signal(
                None, "/MenuBar", "com.canonical.dbusmenu", "LayoutUpdated",
                GLib.Variant("(ui)", (revision[0], _ID_SETTINGS)),
            )
            bus.emit_signal(
                None, "/MenuBar", "com.canonical.dbusmenu", "LayoutUpdated",
                GLib.Variant("(ui)", (revision[0], 0)),
            )
        except Exception:
            pass

    def _quit_safely() -> None:
        if exiting[0]:
            return
        exiting[0] = True
        _emit_layout_updated()

        def _finish() -> None:
            controller.shutdown()
            GLib.idle_add(loop.quit)

        threading.Thread(target=_finish, daemon=True).start()

    def _handle_menu_click(item_id: int) -> None:
        if exiting[0]:
            return
        if item_id == _ID_TOGGLE:
            controller.request_toggle()
        elif item_id == _ID_HIGH:
            controller.request_set_mode(DimmingState.HIGH)
        elif item_id == _ID_MEDIUM:
            controller.request_set_mode(DimmingState.MEDIUM)
        elif item_id == _ID_LOW:
            controller.request_set_mode(DimmingState.LOW)
        elif item_id == _ID_OFF:
            controller.request_set_mode(DimmingState.OFF)
        elif item_id == _ID_TGT_HIGH:
            controller.set_toggle_target(DimmingState.HIGH)
        elif item_id == _ID_TGT_MED:
            controller.set_toggle_target(DimmingState.MEDIUM)
        elif item_id == _ID_TGT_LOW:
            controller.set_toggle_target(DimmingState.LOW)
        elif item_id == _ID_ENFORCE:
            controller.set_enforce_mode(not state_box[0].enforce_mode)
        elif item_id == _ID_AUTOSTART:
            controller.set_autostart(not state_box[0].autostart_enabled)
        elif item_id == _ID_DIAG:
            def _done(diag_text: str) -> None:
                copy_to_clipboard(diag_text)
                _show_native_info_dialog("Xiaomi G Pro 27i Diagnostics (Copied)", diag_text)
            controller.request_diagnostics(_done)
        elif item_id == _ID_HOTKEY:
            cmd = cli_hint_fn()
            copy_to_clipboard_async(cmd)
            _show_native_info_dialog(
                "Xiaomi G Pro 27i — Global Hotkey (Command Copied)",
                format_hotkey_guide(cmd) + "\n\n(The toggle command has been copied to your clipboard.)",
            )
        elif item_id == _ID_EXIT:
            _quit_safely()

    def _sni_method_call(_conn, _sender, _path, _iface, method, _params, invocation) -> None:
        if method in ("Activate", "SecondaryActivate"):
            controller.request_toggle_debounced()
        invocation.return_value(None)

    def _sni_get_prop(_conn, _sender, _path, _iface, prop_name):
        st = state_box[0]
        icon_name = ICON_NAMES.get(st.icon_kind, ICON_NAMES["off"])
        if prop_name == "Category":
            return GLib.Variant("s", "Hardware")
        if prop_name == "Id":
            return GLib.Variant("s", "xiaomi-gpro27i-local-dimming")
        if prop_name == "Title":
            return GLib.Variant("s", "Xiaomi G Pro 27i Local Dimming")
        if prop_name == "Status":
            return GLib.Variant("s", "Active")
        if prop_name == "WindowId":
            return GLib.Variant("i", 0)
        if prop_name == "IconName":
            return GLib.Variant("s", icon_name)
        if prop_name == "IconThemePath":
            return GLib.Variant("s", str(icon_dir))
        if prop_name == "Menu":
            return GLib.Variant("o", "/MenuBar")
        if prop_name == "ItemIsMenu":
            return GLib.Variant("b", False)
        if prop_name == "ToolTip":
            return GLib.Variant("(sa(iiay)ss)", (icon_name, [], "Xiaomi G Pro 27i Local Dimming", st.status_label))
        return None

    def _menu_method_call(_conn, _sender, _path, _iface, method, params, invocation) -> None:
        props, children = _build_menu_map()
        if method == "GetLayout":
            parent_id, depth, _prop_names = params.unpack()
            node = _build_layout_node(parent_id, depth, props, children)
            invocation.return_value(GLib.Variant("(u(ia{sv}av))", (revision[0], node)))
            return
        if method == "GetGroupProperties":
            ids, _prop_names = params.unpack()
            out = [(i, props.get(i, {})) for i in ids if i in props]
            invocation.return_value(GLib.Variant("(a(ia{sv}))", (out,)))
            return
        if method == "GetProperty":
            item_id, name = params.unpack()
            val = props.get(item_id, {}).get(name, GLib.Variant("s", ""))
            invocation.return_value(GLib.Variant("(v)", (val,)))
            return
        if method == "Event":
            item_id, event_id, _data, _ts = params.unpack()
            if event_id == "clicked":
                _handle_menu_click(item_id)
            invocation.return_value(None)
            return
        if method == "EventGroup":
            events = params.unpack()[0]
            for item_id, event_id, _data, _ts in events:
                if event_id == "clicked":
                    _handle_menu_click(item_id)
            invocation.return_value(GLib.Variant("(ai)", ([],)))
            return
        if method == "AboutToShow":
            item_id = params.unpack()[0]
            need_update = item_id in (_ID_ROOT, _ID_SETTINGS)
            invocation.return_value(GLib.Variant("(b)", (need_update,)))
            return
        if method == "AboutToShowGroup":
            ids = params.unpack()[0]
            updates = [int(i) for i in ids if int(i) in (_ID_ROOT, _ID_SETTINGS)]
            invocation.return_value(GLib.Variant("(aiai)", (updates, [])))
            return
        invocation.return_value(None)

    def _menu_get_prop(_conn, _sender, _path, _iface, prop_name):
        if prop_name == "Version":
            return GLib.Variant("u", 3)
        if prop_name == "TextDirection":
            return GLib.Variant("s", "ltr")
        if prop_name == "Status":
            return GLib.Variant("s", "normal")
        if prop_name == "IconThemePath":
            return GLib.Variant("as", [str(icon_dir)])
        return None

    def _ctrl_method_call(_conn, _sender, _path, _iface, method, params, invocation) -> None:
        if method == "Trigger":
            cmd, tgt = params.unpack()
            cmd_l = (cmd or "").strip().lower()
            tgt_l = (tgt or "").strip().lower()
            accepted = False
            if not exiting[0]:
                if cmd_l == "toggle":
                    override_target: Optional[DimmingState] = None
                    if tgt_l in ("high", "medium", "med", "low"):
                        override_target = (
                            DimmingState.MEDIUM if tgt_l in ("medium", "med") else (
                                DimmingState.LOW if tgt_l == "low" else DimmingState.HIGH
                            )
                        )
                    # Pass one-shot target override without overwriting user's saved config.txt (#25/#35).
                    controller.request_toggle_debounced(target_override=override_target)
                    # Always report handled=True so CLI does not fall back to direct I2C when spam is dropped
                    accepted = True
                elif cmd_l in ("high", "on"):
                    accepted = controller.request_set_mode(DimmingState.HIGH)
                elif cmd_l in ("medium", "med"):
                    accepted = controller.request_set_mode(DimmingState.MEDIUM)
                elif cmd_l == "low":
                    accepted = controller.request_set_mode(DimmingState.LOW)
                elif cmd_l == "off":
                    accepted = controller.request_set_mode(DimmingState.OFF)
            invocation.return_value(GLib.Variant("(b)", (accepted,)))
            return
        invocation.return_value(None)

    sni_info = Gio.DBusNodeInfo.new_for_xml(_SNI_XML)
    menu_info = Gio.DBusNodeInfo.new_for_xml(_DBUSMENU_XML)
    ctrl_info = Gio.DBusNodeInfo.new_for_xml(_CTRL_XML)

    sni_reg = bus.register_object(
        "/StatusNotifierItem", sni_info.interfaces[0], _sni_method_call, _sni_get_prop, None
    )
    menu_reg = bus.register_object(
        "/MenuBar", menu_info.interfaces[0], _menu_method_call, _menu_get_prop, None
    )
    ctrl_reg = bus.register_object(
        _CTRL_OBJ_PATH, ctrl_info.interfaces[0], _ctrl_method_call, None, None
    )
    ctrl_name_id = Gio.bus_own_name_on_connection(
        bus, _CTRL_BUS_NAME, Gio.BusNameOwnerFlags.NONE, None, None
    )

    def _register_with_watcher() -> None:
        bus.call_sync(
            "org.kde.StatusNotifierWatcher",
            "/StatusNotifierWatcher",
            "org.kde.StatusNotifierWatcher",
            "RegisterStatusNotifierItem",
            GLib.Variant("(s)", ("/StatusNotifierItem",)),
            None,
            Gio.DBusCallFlags.NONE,
            2000,
            None,
        )

    _register_with_watcher()

    def _on_watcher_owner_changed(_c, _s, _p, _i, _sig, params) -> None:
        if params.unpack()[2]:
            try:
                _register_with_watcher()
            except Exception:
                pass

    # Re-register automatically if KDE Plasma / tray host restarts
    watcher_sub = bus.signal_subscribe(
        "org.freedesktop.DBus",
        "org.freedesktop.DBus",
        "NameOwnerChanged",
        "/org/freedesktop/DBus",
        "org.kde.StatusNotifierWatcher",
        Gio.DBusSignalFlags.NONE,
        _on_watcher_owner_changed,
    )

    warmed_once = [False]

    def _on_state(st: TrayUiState) -> None:
        def _apply() -> bool:
            if exiting[0]:
                return False
            state_box[0] = st
            try:
                bus.emit_signal(None, "/StatusNotifierItem", "org.kde.StatusNotifierItem", "NewIcon", None)
                bus.emit_signal(None, "/StatusNotifierItem", "org.kde.StatusNotifierItem", "NewToolTip", None)
                _emit_layout_updated()
            except Exception:
                pass
            if not st.busy and not warmed_once[0]:
                warmed_once[0] = True
                trim_memory()
            return False

        GLib.idle_add(_apply)

    controller.set_state_listener(_on_state)
    cleanup_wake = attach_dbus_wake_monitor(controller)
    controller.request_warm_status()

    try:
        GLib.unix_signal_add(GLib.PRIORITY_DEFAULT, signal.SIGINT, lambda: (_quit_safely(), False)[1])
        GLib.unix_signal_add(GLib.PRIORITY_DEFAULT, signal.SIGTERM, lambda: (_quit_safely(), False)[1])
    except Exception:
        pass

    try:
        loop.run()
    finally:
        cleanup_wake()
        try:
            Gio.bus_unown_name(ctrl_name_id)
            bus.signal_unsubscribe(watcher_sub)
            bus.unregister_object(ctrl_reg)
            bus.unregister_object(sni_reg)
            bus.unregister_object(menu_reg)
        except Exception:
            pass
    return 0
