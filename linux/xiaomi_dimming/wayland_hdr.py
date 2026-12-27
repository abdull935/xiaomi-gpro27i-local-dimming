"""Pure Python stdlib event-driven Wayland HDR state listener (0.0% idle CPU, zero pip deps).

Connects directly to `$XDG_RUNTIME_DIR/$WAYLAND_DISPLAY` over AF_UNIX and blocks in
`select.select([sock, wake_r], [], [])` inside a single daemon thread — zero polling,
zero timers, zero subprocesses.

Supported Wayland protocols:
  1. Standard `wp_color_manager_v1` (KDE Plasma 6.3+, GNOME 48+, Hyprland, Sway, Gamescope)
     - Binds `wl_output` + `wp_color_manager_v1` -> `wp_color_management_output_v1`
     - Reacts to `image_description_changed` -> `get_image_description` -> `get_information`
     - Classifies HDR via `tf_named` (`st2084_pq`=11, `hlg`=13, `ext_linear`=5) or luminance headroom
  2. KDE `kde_output_device_v2` (Plasma 6.0–6.4 fallback when `wp_color_manager_v1` is absent)
     - Parses `name` (op=14), base64 `edid` (op=5), `high_dynamic_range` (op=15), `done` (op=3)

On X11 or compositors without these globals, exits silently with zero errors.
"""

from __future__ import annotations

import base64
import os
import select
import socket
import struct
import threading
from dataclasses import dataclass, field
from typing import Callable, Dict, List, Optional, Set, Tuple

from .backend import EdidVerifier

# Wayland core object IDs & opcodes
WL_DISPLAY_ID = 1
WL_REGISTRY_ID = 2

WL_DISPLAY_OP_SYNC = 0
WL_DISPLAY_OP_GET_REGISTRY = 1
WL_DISPLAY_EVT_ERROR = 0
WL_DISPLAY_EVT_DELETE_ID = 1

WL_REGISTRY_OP_BIND = 0
WL_REGISTRY_EVT_GLOBAL = 0
WL_REGISTRY_EVT_GLOBAL_REMOVE = 1

# wl_output events & requests
WL_OUTPUT_OP_RELEASE = 3
WL_OUTPUT_EVT_GEOMETRY = 0
WL_OUTPUT_EVT_DONE = 2
WL_OUTPUT_EVT_NAME = 4
WL_OUTPUT_EVT_DESCRIPTION = 5

# wp_color_manager_v1 (v1)
WP_CM_OP_GET_OUTPUT = 1
WP_CM_OUT_OP_DESTROY = 0
WP_CM_OUT_OP_GET_IMAGE_DESCRIPTION = 1
WP_CM_OUT_EVT_IMAGE_DESCRIPTION_CHANGED = 0
WP_IMG_DESC_OP_DESTROY = 0
WP_IMG_DESC_OP_GET_INFORMATION = 1
WP_IMG_DESC_EVT_FAILED = 0
WP_IMG_DESC_EVT_READY = 1
WP_IMG_INFO_EVT_DONE = 0
WP_IMG_INFO_EVT_TF_NAMED = 5
WP_IMG_INFO_EVT_LUMINANCES = 6

# wp_color_manager_v1 transfer_function enum values indicating HDR
WP_HDR_TRANSFER_FUNCTIONS = frozenset((
    5,   # ext_linear (scRGB / HDR linear)
    10,  # ext_srgb (extended-range scRGB / HDR)
    11,  # st2084_pq (HDR10 PQ)
    13,  # hlg (Hybrid Log-Gamma)
))

# kde_output_device_v2 events
KDE_OUT_EVT_GEOMETRY = 0
KDE_OUT_EVT_DONE = 3
KDE_OUT_EVT_EDID = 5
KDE_OUT_EVT_NAME = 14
KDE_OUT_EVT_HIGH_DYNAMIC_RANGE = 15
KDE_OUT_EVT_COLOR_POWER_TRADEOFF = 25


def pack_wl_string(text: str) -> bytes:
    raw = text.encode("utf-8") + b"\x00"
    pad = (4 - (len(raw) % 4)) % 4
    return struct.pack("<I", len(raw)) + raw + (b"\x00" * pad)


def read_wl_string(payload: bytes, offset: int) -> Tuple[str, int]:
    if offset + 4 > len(payload):
        return ("", len(payload))
    slen = struct.unpack_from("<I", payload, offset)[0]
    start = offset + 4
    end = min(len(payload), start + slen)
    text_end = end - 1 if (slen > 0 and end > start and payload[end - 1] == 0) else end
    val = payload[start:text_end].decode("utf-8", errors="replace")
    padded = (slen + 3) & ~3
    return (val, min(len(payload), start + padded))


def build_wl_message(obj_id: int, opcode: int, payload: bytes = b"") -> bytes:
    size = 8 + len(payload)
    return struct.pack("<II", obj_id, (size << 16) | (opcode & 0xFFFF)) + payload


@dataclass
class _OutputState:
    global_name: int
    version: int = 1
    name: str = ""
    make: str = ""
    model: str = ""
    description: str = ""
    edid_model: str = ""
    hdr_enabled: Optional[bool] = None
    cm_out_id: Optional[int] = None


@dataclass
class _ImgInfoPending:
    out_id: int
    img_desc_id: int
    tf_named: Optional[int] = None
    max_lum: int = 0
    ref_lum: int = 0


_GENERIC_CONNECTOR_LABELS = frozenset(("displayport", "hdmi", "digital", "dvi", "vga", "unknown"))


def is_xiaomi_output(
    output: _OutputState,
    target_connector: str = "",
) -> bool:
    """Determines whether a Wayland output corresponds to the connected Xiaomi/Redmi G Pro 27i."""
    if output.edid_model in ("XMI27B2", "XMIB015"):
        return True

    norm_target = target_connector.split(" (", 1)[0].strip().lower() if target_connector else ""
    out_name = output.name.strip().lower()

    # Only enforce exact connector-name matching when target_connector is a concrete DRM port
    # (e.g. "dp-1", "hdmi-a-1"). NVIDIA/non-DRM fallback labels like "DisplayPort (~EDID)"
    # normalize to generic "displayport" and must fall through to make/model/description matching (#24).
    is_concrete_drm_target = bool(
        norm_target
        and norm_target not in _GENERIC_CONNECTOR_LABELS
        and ("-" in norm_target or any(ch.isdigit() for ch in norm_target))
    )
    if is_concrete_drm_target and out_name:
        return out_name == norm_target

    # Never match built-in laptop eDP panels when connector isn't a concrete DRM port
    if out_name.startswith("edp"):
        return False

    combined = f"{output.make} {output.model} {output.description}".lower()
    return any(tok in combined for tok in ("xmi27b2", "xmib015", "g pro 27", "xiaomi", "redmi"))


class WaylandWireParser:
    """Pure-Python, headless-testable Wayland wire state machine for HDR change detection."""

    def __init__(
        self,
        target_connector: str = "",
        on_hdr_changed: Optional[Callable[[bool, str], None]] = None,
    ) -> None:
        self._lock = threading.RLock()
        self._target_connector = target_connector
        self._on_hdr_changed = on_hdr_changed

        self._next_id = 3  # 1=wl_display, 2=wl_registry
        self._free_ids: List[int] = []
        self._rx_buf = bytearray()
        self._tx_queue: List[bytes] = []

        self._cm_id: Optional[int] = None
        self._wl_outputs: Dict[int, _OutputState] = {}       # wl_output obj_id -> state
        self._cm_outs: Dict[int, int] = {}                   # wp_color_management_output_v1 id -> wl_output id
        self._img_descs: Dict[int, int] = {}                 # wp_image_description_v1 id -> wl_output id
        self._img_infos: Dict[int, _ImgInfoPending] = {}     # wp_image_description_info_v1 id -> pending
        self._kde_outputs: Dict[int, _OutputState] = {}      # kde_output_device_v2 id -> state
        self._pending_kde_globals: List[Tuple[int, int]] = []  # deferred until initial sync prevents dual bind
        self._global_to_obj: Dict[int, Tuple[str, int]] = {} # global_name -> (kind, obj_id)

        self._init_sync_id: Optional[int] = None
        self._init_sync_done: bool = False
        self._active_protocol: str = "none"
        self._current_is_hdr: Optional[bool] = None
        self._current_output_name: str = ""
        self._pending_callbacks: List[Tuple[bool, str]] = []

    @property
    def current_is_hdr(self) -> Optional[bool]:
        with self._lock:
            return self._current_is_hdr

    @property
    def active_protocol(self) -> str:
        with self._lock:
            return self._active_protocol

    @property
    def current_output_name(self) -> str:
        with self._lock:
            return self._current_output_name

    def _mark_disconnected(self) -> None:
        with self._lock:
            self._active_protocol = "none"

    def _flush_callbacks(self) -> None:
        with self._lock:
            if not self._pending_callbacks:
                return
            cbs = list(self._pending_callbacks)
            self._pending_callbacks.clear()
            handler = self._on_hdr_changed
        if handler is None:
            return
        for is_hdr, out_name in cbs:
            try:
                handler(is_hdr, out_name)
            except Exception:
                pass

    def set_target_connector(self, connector: str) -> None:
        with self._lock:
            self._target_connector = connector or ""
            self._reevaluate_tracked_output()
        self._flush_callbacks()

    def _alloc_id(self) -> int:
        if self._free_ids:
            return self._free_ids.pop()
        obj_id = self._next_id
        self._next_id += 1
        return obj_id

    def _queue(self, obj_id: int, opcode: int, payload: bytes = b"") -> None:
        self._tx_queue.append(build_wl_message(obj_id, opcode, payload))

    def drain_outbound(self) -> bytes:
        if not self._tx_queue:
            return b""
        data = b"".join(self._tx_queue)
        self._tx_queue.clear()
        return data

    def start_handshake(self) -> bytes:
        """Queues wl_display.get_registry(2) + wl_display.sync(sync_id)."""
        self._queue(WL_DISPLAY_ID, WL_DISPLAY_OP_GET_REGISTRY, struct.pack("<I", WL_REGISTRY_ID))
        self._init_sync_id = self._alloc_id()
        self._queue(WL_DISPLAY_ID, WL_DISPLAY_OP_SYNC, struct.pack("<I", self._init_sync_id))
        return self.drain_outbound()

    def _bind_global(self, name: int, iface: str, version: int) -> int:
        obj_id = self._alloc_id()
        payload = struct.pack("<I", name) + pack_wl_string(iface) + struct.pack("<II", version, obj_id)
        self._queue(WL_REGISTRY_ID, WL_REGISTRY_OP_BIND, payload)
        return obj_id

    def _attach_cm_output(self, out_id: int) -> None:
        if self._cm_id is None or out_id not in self._wl_outputs:
            return
        st = self._wl_outputs[out_id]
        if st.cm_out_id is not None:
            return
        cm_out_id = self._alloc_id()
        st.cm_out_id = cm_out_id
        self._cm_outs[cm_out_id] = out_id
        self._queue(self._cm_id, WP_CM_OP_GET_OUTPUT, struct.pack("<II", cm_out_id, out_id))
        self._request_image_description(cm_out_id, out_id)

    def _request_image_description(self, cm_out_id: int, out_id: int) -> None:
        img_id = self._alloc_id()
        self._img_descs[img_id] = out_id
        self._queue(cm_out_id, WP_CM_OUT_OP_GET_IMAGE_DESCRIPTION, struct.pack("<I", img_id))

    def _update_output_hdr(self, out: _OutputState, is_hdr: bool) -> None:
        out.hdr_enabled = is_hdr
        if not is_xiaomi_output(out, self._target_connector):
            return
        self._emit_if_changed(is_hdr, out.name or self._current_output_name)

    def _reevaluate_tracked_output(self) -> None:
        pool = self._wl_outputs.values() if self._cm_id is not None else self._kde_outputs.values()
        for out in pool:
            if out.hdr_enabled is not None and is_xiaomi_output(out, self._target_connector):
                self._emit_if_changed(out.hdr_enabled, out.name)
                return

    def _emit_if_changed(self, is_hdr: bool, out_name: str) -> None:
        prev = self._current_is_hdr
        self._current_is_hdr = is_hdr
        if out_name:
            self._current_output_name = out_name
        if prev != is_hdr and self._on_hdr_changed is not None:
            self._pending_callbacks.append((is_hdr, self._current_output_name))

    def feed(self, data: bytes) -> bytes:
        """Feeds raw Wayland bytes from the socket and returns any outbound reply bytes."""
        with self._lock:
            self._rx_buf.extend(data)
            while len(self._rx_buf) >= 8:
                obj_id, size_op = struct.unpack_from("<II", self._rx_buf, 0)
                size = size_op >> 16
                opcode = size_op & 0xFFFF
                if size < 8:
                    # Corrupt stream; stop parsing safely
                    self._rx_buf.clear()
                    break
                if len(self._rx_buf) < size:
                    break
                payload = bytes(self._rx_buf[8:size])
                del self._rx_buf[:size]
                self._dispatch(obj_id, opcode, payload)
            outbound = self.drain_outbound()
        self._flush_callbacks()
        return outbound

    def _bind_kde_output(self, gname: int, ver: int) -> None:
        kid = self._bind_global(gname, "kde_output_device_v2", min(ver, 26))
        self._kde_outputs[kid] = _OutputState(global_name=gname, version=min(ver, 26))
        self._global_to_obj[gname] = ("kde_output", kid)

    def _dispatch(self, obj_id: int, op: int, payload: bytes) -> None:
        # 1. wl_display events
        if obj_id == WL_DISPLAY_ID:
            if op == WL_DISPLAY_EVT_DELETE_ID and len(payload) >= 4:
                freed = struct.unpack_from("<I", payload, 0)[0]
                if freed >= 3 and freed not in self._free_ids:
                    self._free_ids.append(freed)
            return

        # 2. Initial sync callback: decide single authoritative protocol (prevent dual binding, #24)
        if self._init_sync_id is not None and obj_id == self._init_sync_id:
            self._init_sync_id = None
            self._init_sync_done = True
            if self._cm_id is not None:
                self._pending_kde_globals.clear()
                self._kde_outputs.clear()
                self._active_protocol = "wp_color_manager_v1"
                for oid in list(self._wl_outputs.keys()):
                    self._attach_cm_output(oid)
            elif self._pending_kde_globals:
                for gname, ver in self._pending_kde_globals:
                    self._bind_kde_output(gname, ver)
                self._pending_kde_globals.clear()
                self._active_protocol = "kde_output_device_v2"
            elif self._kde_outputs:
                self._active_protocol = "kde_output_device_v2"
            return

        # 3. wl_registry events
        if obj_id == WL_REGISTRY_ID:
            if op == WL_REGISTRY_EVT_GLOBAL and len(payload) >= 12:
                gname = struct.unpack_from("<I", payload, 0)[0]
                iface, off = read_wl_string(payload, 4)
                ver = struct.unpack_from("<I", payload, off)[0] if off + 4 <= len(payload) else 1
                if iface == "wp_color_manager_v1" and self._cm_id is None:
                    self._cm_id = self._bind_global(gname, iface, 1)
                    self._active_protocol = "wp_color_manager_v1"
                    self._pending_kde_globals.clear()
                    self._kde_outputs.clear()
                    for oid in list(self._wl_outputs.keys()):
                        self._attach_cm_output(oid)
                elif iface == "wl_output":
                    bound_ver = min(ver, 4)
                    oid = self._bind_global(gname, iface, bound_ver)
                    self._wl_outputs[oid] = _OutputState(global_name=gname, version=bound_ver)
                    self._global_to_obj[gname] = ("wl_output", oid)
                    if self._cm_id is not None:
                        self._attach_cm_output(oid)
                elif iface == "kde_output_device_v2" and self._cm_id is None:
                    if not self._init_sync_done and self._init_sync_id is not None:
                        # Defer binding until initial wl_display.sync completes so wp_color_manager_v1
                        # announced after kde_output_device_v2 prevents dual binding (#24).
                        self._pending_kde_globals.append((gname, ver))
                    else:
                        self._bind_kde_output(gname, ver)
                        if self._active_protocol == "none":
                            self._active_protocol = "kde_output_device_v2"
            elif op == WL_REGISTRY_EVT_GLOBAL_REMOVE and len(payload) >= 4:
                gname = struct.unpack_from("<I", payload, 0)[0]
                self._pending_kde_globals = [
                    (gn, v) for (gn, v) in self._pending_kde_globals if gn != gname
                ]
                entry = self._global_to_obj.pop(gname, None)
                if entry is not None:
                    kind, oid = entry
                    if kind == "wl_output":
                        st = self._wl_outputs.pop(oid, None)
                        if st is not None:
                            if st.cm_out_id is not None:
                                self._cm_outs.pop(st.cm_out_id, None)
                                self._queue(st.cm_out_id, WP_CM_OUT_OP_DESTROY)
                            if st.version >= 3:
                                self._queue(oid, WL_OUTPUT_OP_RELEASE)
                    elif kind == "kde_output":
                        self._kde_outputs.pop(oid, None)
            return

        # 4. wl_output events
        if obj_id in self._wl_outputs:
            st = self._wl_outputs[obj_id]
            if op == WL_OUTPUT_EVT_GEOMETRY and len(payload) >= 24:
                st.make, off = read_wl_string(payload, 20)
                st.model, _ = read_wl_string(payload, off)
            elif op == WL_OUTPUT_EVT_NAME:
                st.name, _ = read_wl_string(payload, 0)
            elif op == WL_OUTPUT_EVT_DESCRIPTION:
                st.description, _ = read_wl_string(payload, 0)
            elif op == WL_OUTPUT_EVT_DONE:
                if st.hdr_enabled is not None:
                    self._update_output_hdr(st, st.hdr_enabled)
            return

        # 5. wp_color_management_output_v1 events
        if obj_id in self._cm_outs:
            if op == WP_CM_OUT_EVT_IMAGE_DESCRIPTION_CHANGED:
                out_id = self._cm_outs[obj_id]
                self._request_image_description(obj_id, out_id)
            return

        # 6. wp_image_description_v1 events
        if obj_id in self._img_descs:
            out_id = self._img_descs[obj_id]
            if op == WP_IMG_DESC_EVT_READY:
                info_id = self._alloc_id()
                self._img_infos[info_id] = _ImgInfoPending(out_id=out_id, img_desc_id=obj_id)
                self._queue(obj_id, WP_IMG_DESC_OP_GET_INFORMATION, struct.pack("<I", info_id))
            elif op == WP_IMG_DESC_EVT_FAILED:
                self._img_descs.pop(obj_id, None)
                self._queue(obj_id, WP_IMG_DESC_OP_DESTROY)
            return

        # 7. wp_image_description_info_v1 events
        if obj_id in self._img_infos:
            pending = self._img_infos[obj_id]
            if op == WP_IMG_INFO_EVT_TF_NAMED and len(payload) >= 4:
                pending.tf_named = struct.unpack_from("<I", payload, 0)[0]
            elif op == WP_IMG_INFO_EVT_LUMINANCES and len(payload) >= 12:
                _min_l, max_l, ref_l = struct.unpack_from("<III", payload, 0)
                pending.max_lum = max_l
                pending.ref_lum = ref_l
            elif op == WP_IMG_INFO_EVT_DONE:
                self._img_infos.pop(obj_id, None)
                self._img_descs.pop(pending.img_desc_id, None)
                self._queue(pending.img_desc_id, WP_IMG_DESC_OP_DESTROY)

                # In Wayland color-management-v1, KWin (Plasma 6.3+) describes HDR outputs using
                # either an HDR transfer function (st2084_pq/hlg/ext_linear/ext_srgb) OR its
                # desktop blending curve (gamma22/srgb) with extended HDR luminance headroom
                # (max_lum > ref_lum, whereas SDR outputs report max_lum == ref_lum).
                is_hdr = (
                    (pending.tf_named in WP_HDR_TRANSFER_FUNCTIONS)
                    or (pending.max_lum > 0 and pending.ref_lum > 0 and pending.max_lum > int(pending.ref_lum * 1.15))
                )
                out = self._wl_outputs.get(pending.out_id)
                if out is not None:
                    self._update_output_hdr(out, is_hdr)
            return

        # 8. kde_output_device_v2 events (strictly fallback when wp_color_manager_v1 is absent)
        if self._cm_id is None and obj_id in self._kde_outputs:
            st = self._kde_outputs[obj_id]
            if op == KDE_OUT_EVT_GEOMETRY and len(payload) >= 24:
                st.make, off = read_wl_string(payload, 20)
                st.model, _ = read_wl_string(payload, off)
            elif op == KDE_OUT_EVT_EDID:
                b64_edid, _ = read_wl_string(payload, 0)
                if b64_edid:
                    try:
                        raw_edid = base64.b64decode(b64_edid)
                        matched = EdidVerifier.match_supported_model(raw_edid)
                        if matched:
                            st.edid_model = matched
                    except Exception:
                        pass
            elif op == KDE_OUT_EVT_NAME:
                st.name, _ = read_wl_string(payload, 0)
            elif op == KDE_OUT_EVT_HIGH_DYNAMIC_RANGE and len(payload) >= 4:
                hdr_u32 = struct.unpack_from("<I", payload, 0)[0]
                st.hdr_enabled = (hdr_u32 != 0)
            elif op == KDE_OUT_EVT_DONE:
                if st.hdr_enabled is not None:
                    self._update_output_hdr(st, st.hdr_enabled)
            return


class WaylandHdrWatcher:
    """Blocking select()-driven Wayland HDR listener thread (0.0% idle CPU, zero polling)."""

    def __init__(
        self,
        on_hdr_changed: Callable[[bool, str], None],
        target_connector: str = "",
    ) -> None:
        self._parser = WaylandWireParser(
            target_connector=target_connector,
            on_hdr_changed=on_hdr_changed,
        )
        self._fd_lock = threading.Lock()
        self._sock: Optional[socket.socket] = None
        self._wake_r: Optional[int] = None
        self._wake_w: Optional[int] = None
        self._thread: Optional[threading.Thread] = None
        self._stopped = False

    @property
    def current_is_hdr(self) -> Optional[bool]:
        return self._parser.current_is_hdr

    @property
    def active_protocol(self) -> str:
        return self._parser.active_protocol

    def set_target_connector(self, connector: str) -> None:
        self._parser.set_target_connector(connector)

    def start(self) -> bool:
        """Connects to the Wayland display socket if available. Fails silently on X11/headless."""
        xdg = os.environ.get("XDG_RUNTIME_DIR", "")
        disp = os.environ.get("WAYLAND_DISPLAY", "")
        if not xdg or not disp:
            return False

        sock_path = disp if os.path.isabs(disp) else os.path.join(xdg, disp)
        if not os.path.exists(sock_path):
            return False

        sock: Optional[socket.socket] = None
        wake_r: Optional[int] = None
        wake_w: Optional[int] = None
        try:
            sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            sock.connect(sock_path)
            wake_r, wake_w = os.pipe()
            initial_tx = self._parser.start_handshake()
            if initial_tx:
                sock.sendall(initial_tx)
        except OSError:
            if sock is not None:
                try:
                    sock.close()
                except OSError:
                    pass
            if wake_r is not None:
                try:
                    os.close(wake_r)
                except OSError:
                    pass
            if wake_w is not None:
                try:
                    os.close(wake_w)
                except OSError:
                    pass
            return False

        with self._fd_lock:
            self._sock = sock
            self._wake_r = wake_r
            self._wake_w = wake_w
        self._thread = threading.Thread(target=self._run_loop, name="xiaomi-wl-hdr", daemon=True)
        self._thread.start()
        return True

    def _run_loop(self) -> None:
        with self._fd_lock:
            sock = self._sock
            wake_r = self._wake_r
        if sock is None or wake_r is None:
            return

        try:
            while not self._stopped:
                rlist, _, _ = select.select([sock, wake_r], [], [])
                if wake_r in rlist or self._stopped:
                    break
                if sock in rlist:
                    data, ancdata, _, _ = sock.recvmsg(4096, socket.CMSG_SPACE(64))
                    # Close any passed file descriptors (e.g., wp_image_description_info_v1.icc_file)
                    for cmsg_level, cmsg_type, cmsg_data in ancdata:
                        if cmsg_level == socket.SOL_SOCKET and cmsg_type == socket.SCM_RIGHTS:
                            count = len(cmsg_data) // 4
                            for fd in struct.unpack(f"<{count}i", cmsg_data[: count * 4]):
                                try:
                                    os.close(fd)
                                except OSError:
                                    pass
                    if not data:
                        break
                    out = self._parser.feed(data)
                    if out:
                        sock.sendall(out)
        except OSError:
            pass
        finally:
            self._parser._mark_disconnected()
            self._cleanup_fds()

    def _cleanup_fds(self) -> None:
        with self._fd_lock:
            sock, self._sock = self._sock, None
            wake_r, self._wake_r = self._wake_r, None
            wake_w, self._wake_w = self._wake_w, None
        if sock is not None:
            try:
                sock.close()
            except OSError:
                pass
        if wake_r is not None:
            try:
                os.close(wake_r)
            except OSError:
                pass
        if wake_w is not None:
            try:
                os.close(wake_w)
            except OSError:
                pass

    def stop(self) -> None:
        self._stopped = True
        with self._fd_lock:
            wake_w = self._wake_w
        if wake_w is not None:
            try:
                os.write(wake_w, b"x")
            except OSError:
                pass
        thread = self._thread
        self._thread = None
        if thread is not None:
            thread.join(timeout=1.0)
        self._cleanup_fds()
