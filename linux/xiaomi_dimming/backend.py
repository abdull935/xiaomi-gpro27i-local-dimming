"""Linux /dev/i2c-* DDC/CI backend, EDID verifier, DimmingEngine, and SessionManager.

Matches v1.2.3 src/MonitorBackend.cs protocol, safety gates, OSD-Off handoff,
glitch-free staged write ordering, and reverse-order transactional rollback.
Zero external dependencies (Python 3 standard library only).
"""

from __future__ import annotations

import ctypes
import errno
import fcntl
import glob
import json
import os
import stat
import tempfile
import threading
import time
from pathlib import Path
from typing import Callable, Dict, List, Optional, Sequence, Tuple

from .protocol import (
    AdaptiveProbeOrPrimeBufferPrimer,
    DdcCommandPolicy,
    DdcFrames,
    DdcProtocolException,
    DdcTimeoutException,
    Deadline,
    DimmingSnapshot,
    DimmingState,
    FirmwareFingerprint,
    FirmwareGateResult,
    FirmwareNotVerifiedException,
    IBufferPrimer,
    IDdcSession,
    KnownFirmware,
    MonitorNotFoundException,
    OperationResult,
    OpStats,
    PartialStateException,
    PolicyViolationException,
    SleepFn,
)


def _default_sleep_ms(ms: int) -> None:
    if ms > 0:
        time.sleep(ms / 1000.0)


# =========================================================================
# Strict 12-Byte EDID Verifier
# =========================================================================

class EdidVerifier:
    @staticmethod
    def has_valid_edid_header(edid: Optional[bytes]) -> bool:
        return (
            edid is not None
            and len(edid) >= 128
            and edid[0] == 0x00
            and edid[1] == 0xFF
            and edid[2] == 0xFF
            and edid[3] == 0xFF
            and edid[4] == 0xFF
            and edid[5] == 0xFF
            and edid[6] == 0xFF
            and edid[7] == 0x00
        )

    @classmethod
    def format_pnp_id(cls, edid: Optional[bytes]) -> Optional[str]:
        """Decodes the 7-character VESA EDID PNP ID (e.g., 'XMI27B2', 'XMIB015')."""
        if not cls.has_valid_edid_header(edid):
            return None
        assert edid is not None
        mfg = (edid[8] << 8) | edid[9]
        a = (mfg >> 10) & 0x1F
        b = (mfg >> 5) & 0x1F
        c = mfg & 0x1F
        if not (1 <= a <= 26 and 1 <= b <= 26 and 1 <= c <= 26):
            return None
        prod = edid[10] | (edid[11] << 8)
        return f"{chr(64 + a)}{chr(64 + b)}{chr(64 + c)}{prod:04X}"

    @classmethod
    def match_supported_model(cls, edid: Optional[bytes]) -> Optional[str]:
        """Strictly matches supported Xiaomi/Redmi G Pro 27i EDIDs:
          - XMI27B2: 00 FF FF FF FF FF FF 00 61 A9 B2 27 (Xiaomi G Pro 27i Global)
          - XMIB015: 00 FF FF FF FF FF FF 00 61 A9 15 B0 (Redmi G Pro 27 CN)
        """
        if not cls.has_valid_edid_header(edid):
            return None
        assert edid is not None
        if edid[8] != 0x61 or edid[9] != 0xA9:  # "XMI"
            return None
        if edid[10] == 0xB2 and edid[11] == 0x27:
            return "XMI27B2"
        if edid[10] == 0x15 and edid[11] == 0xB0:
            return "XMIB015"
        return None

    @classmethod
    def is_xiaomi_gpro27i(cls, edid: Optional[bytes]) -> bool:
        return cls.match_supported_model(edid) is not None

    @staticmethod
    def describe_connector_from_edid(edid: bytes) -> str:
        if len(edid) > 20 and edid[20] >= 0x80:
            iface = edid[20] & 0x0F
            if iface == 5:
                return "DisplayPort (~EDID)"
            if iface in (2, 3):
                return "HDMI (~EDID)"
        return "Digital (~EDID)"


# =========================================================================
# Linux /dev/i2c-* ioctl Transport (AMD, NVIDIA, Intel)
# =========================================================================

_I2C_RDWR = 0x0707
_I2C_M_RD = 0x0001
_EDID_I2C_ADDR_7BIT = 0x50  # 8-bit 0xA0/0xA1 (strictly read-only EDID probing)

_PCI_VENDORS: Dict[str, str] = {
    "0x1002": "AMD",
    "0x10de": "NVIDIA",
    "0x8086": "Intel",
}


class _I2cMsg(ctypes.Structure):
    _fields_ = [
        ("addr", ctypes.c_uint16),
        ("flags", ctypes.c_uint16),
        ("len", ctypes.c_uint16),
        ("buf", ctypes.POINTER(ctypes.c_uint8)),
    ]


class _I2cRdwrIoctlData(ctypes.Structure):
    _fields_ = [
        ("msgs", ctypes.POINTER(_I2cMsg)),
        ("nmsgs", ctypes.c_uint32),
    ]


def _read_text(path: Path) -> str:
    try:
        return path.read_text(encoding="utf-8", errors="ignore").strip()
    except OSError:
        return ""


def _inspect_i2c_sysfs(bus_name: str) -> Tuple[bool, str, str]:
    """Inspects sysfs for an i2c-N device.

    Returns (is_display_bus, gpu_vendor, drm_connector_hint).
    Protects non-display buses (SMBus / SPD RAM / DesignWare touchpads / HID)
    from ever being probed even when running as root.
    """
    dev_link = Path(f"/sys/class/i2c-dev/{bus_name}/device")
    try:
        real_dev = dev_link.resolve(strict=True)
    except OSError:
        return (False, "Linux", "")

    adapter_name = _read_text(Path(f"/sys/class/i2c-dev/{bus_name}/name"))

    # Map /sys/class/drm/card*-*/ddc -> connector name (e.g. "HDMI-A-1", "DP-1")
    connector_hint = ""
    drm_root = Path("/sys/class/drm")
    if drm_root.is_dir():
        for conn_dir in sorted(drm_root.glob("card*-*")):
            ddc_link = conn_dir / "ddc"
            try:
                if ddc_link.exists() and ddc_link.resolve() == real_dev:
                    # Strip leading "cardN-" prefix
                    parts = conn_dir.name.split("-", 1)
                    connector_hint = parts[1] if len(parts) == 2 else conn_dir.name
                    break
            except OSError:
                continue

    # Walk up ancestors (up to 6 levels) looking for PCI class & vendor
    pci_class = ""
    pci_vendor = ""
    cur = real_dev
    for _ in range(6):
        cls_file = cur / "class"
        if cls_file.is_file():
            pci_class = _read_text(cls_file).lower()
            pci_vendor = _read_text(cur / "vendor").lower()
            break
        if cur.parent == cur:
            break
        cur = cur.parent

    gpu_vendor = _PCI_VENDORS.get(pci_vendor, "")
    if not gpu_vendor:
        lower_name = adapter_name.lower()
        if "i915" in lower_name or "xe" in lower_name or "intel" in lower_name:
            gpu_vendor = "Intel"
        elif "amdgpu" in lower_name or "radeon" in lower_name:
            gpu_vendor = "AMD"
        elif "nvidia" in lower_name or "nouveau" in lower_name:
            gpu_vendor = "NVIDIA"
        else:
            gpu_vendor = "Linux"

    if pci_class:
        # PCI base class 0x03 = Display Controller (0x030000 VGA, 0x030200 3D, 0x038000 Display)
        is_display = pci_class.startswith("0x03")
        return (is_display, gpu_vendor, connector_hint)

    # Non-PCI SoC / ARM display buses
    real_str = str(real_dev).lower()
    lower_name = adapter_name.lower()
    if "/drm/" in real_str or connector_hint:
        return (True, gpu_vendor, connector_hint)
    if any(bad in lower_name for bad in ("smbus", "designware", "hid", "synopsys", "ish", "piix4")):
        return (False, gpu_vendor, connector_hint)
    return (False, gpu_vendor, connector_hint)


class LinuxI2cSession:
    """Linux /dev/i2c-* DDC/CI session using standard I2C_RDWR ioctl on 7-bit 0x37.

    Works uniformly across AMD (amdgpu), NVIDIA (nvidia/nouveau), and Intel (i915/xe).
    """

    def __init__(
        self,
        fd: int,
        bus_path: str,
        gpu_vendor: str,
        connector: str,
        edid_model: str,
    ) -> None:
        self._fd: Optional[int] = fd
        self._bus_path = bus_path
        self._gpu_vendor = gpu_vendor
        self._connector = connector
        self._edid_model = edid_model

    @property
    def bus_path(self) -> str:
        return self._bus_path

    @property
    def gpu_vendor(self) -> str:
        return self._gpu_vendor

    @property
    def connector(self) -> str:
        return self._connector

    @property
    def edid_model(self) -> str:
        return self._edid_model

    @staticmethod
    def read_edid_readonly(fd: int) -> Optional[bytes]:
        """Reads 128-byte base EDID block strictly read-only from 7-bit I2C 0x50 (8-bit 0xA0)."""
        offset = (ctypes.c_uint8 * 1)(0x00)
        buf = (ctypes.c_uint8 * 128)()
        msgs = (_I2cMsg * 2)(
            _I2cMsg(addr=_EDID_I2C_ADDR_7BIT, flags=0, len=1, buf=offset),
            _I2cMsg(addr=_EDID_I2C_ADDR_7BIT, flags=_I2C_M_RD, len=128, buf=buf),
        )
        data = _I2cRdwrIoctlData(msgs=msgs, nmsgs=2)
        try:
            fcntl.ioctl(fd, _I2C_RDWR, data)
            return bytes(buf)
        except OSError:
            return None

    @classmethod
    def try_open(cls, explicit_bus: Optional[str] = None) -> Tuple[Optional["LinuxI2cSession"], str]:
        """Scans display /dev/i2c-* buses (or explicit_bus), verifies 12-byte EDID over I2C 0x50,
        and opens a session for XMI27B2 or XMIB015.
        """
        if explicit_bus:
            bus_paths = [explicit_bus]
        else:
            raw_paths = glob.glob("/dev/i2c-*")

            def _bus_sort_key(p: str) -> Tuple[int, str]:
                tail = p.rsplit("-", 1)[-1]
                return (int(tail), p) if tail.isdigit() else (999999, p)

            bus_paths = sorted(raw_paths, key=_bus_sort_key)

        if not bus_paths:
            return (
                None,
                "No /dev/i2c-* devices found. Load the i2c-dev kernel module: sudo modprobe i2c-dev",
            )

        seen_edids: List[str] = []
        permission_denied_buses: List[str] = []
        probed_display_buses = 0

        for path in bus_paths:
            bus_name = os.path.basename(path)
            is_display, gpu_vendor, conn_hint = _inspect_i2c_sysfs(bus_name)
            if not is_display:
                if explicit_bus:
                    return (
                        None,
                        f"Refusing to probe non-display I2C bus '{path}' "
                        "(not a GPU/DRM display adapter; refusing SMBus/SPD traffic).",
                    )
                continue

            probed_display_buses += 1
            try:
                fd = os.open(path, os.O_RDWR)
            except PermissionError:
                permission_denied_buses.append(path)
                continue
            except OSError:
                continue

            edid = cls.read_edid_readonly(fd)
            if edid is not None:
                matched = EdidVerifier.match_supported_model(edid)
                if matched is not None:
                    base_conn = conn_hint or EdidVerifier.describe_connector_from_edid(edid)
                    connector = f"{base_conn} ({path})"
                    return (cls(fd, path, gpu_vendor, connector, matched), "")
                pnp = EdidVerifier.format_pnp_id(edid)
                if pnp and pnp not in seen_edids:
                    seen_edids.append(pnp)

            os.close(fd)

        parts = ["Xiaomi/Redmi G Pro 27i (XMI27B2 / XMIB015) not found on Linux /dev/i2c-* display buses."]
        if seen_edids:
            parts.append("Active EDIDs: " + ", ".join(seen_edids) + ".")
        if permission_denied_buses:
            parts.append(
                f"Permission denied on {len(permission_denied_buses)} display bus(es) "
                f"({', '.join(permission_denied_buses[:4])}). "
                "Add your user to the 'i2c' group (sudo usermod -aG i2c $USER) or configure udev access."
            )
        elif probed_display_buses == 0:
            parts.append("No display I2C adapters detected under /sys/class/i2c-dev.")
        return (None, " ".join(parts))

    @staticmethod
    def build_i2c_write_bytes(payload: bytes) -> bytes:
        """Builds the I2C payload bytes following the 7-bit 0x37 (0x6E) address byte:
        [0x51, 0x80|len, payload..., xor_chk].
        Enforces DdcCommandPolicy unconditionally.
        """
        DdcCommandPolicy.check_i2c_address(DdcFrames.DDC_WRITE_ADDR)
        DdcCommandPolicy.check_payload(payload)
        full_frame = DdcFrames.build_write_frame(payload)
        # Linux kernel I2C_RDWR transmits the 0x6E (0x37<<1|0) address byte on the wire automatically.
        return full_frame[1:]

    def write_ddc_payload(self, payload: bytes) -> bool:
        if self._fd is None:
            return False
        wire_body = self.build_i2c_write_bytes(payload)
        buf = (ctypes.c_uint8 * len(wire_body)).from_buffer_copy(wire_body)
        msg = _I2cMsg(addr=DdcFrames.DDC_I2C_ADDR_7BIT, flags=0, len=len(wire_body), buf=buf)
        data = _I2cRdwrIoctlData(msgs=ctypes.pointer(msg), nmsgs=1)
        try:
            fcntl.ioctl(self._fd, _I2C_RDWR, data)
            return True
        except OSError:
            return False

    def read_ddc_raw(self, length: int) -> Optional[bytes]:
        if self._fd is None or length <= 0:
            return None
        DdcCommandPolicy.check_i2c_address(DdcFrames.DDC_READ_ADDR)
        buf = (ctypes.c_uint8 * length)()
        msg = _I2cMsg(addr=DdcFrames.DDC_I2C_ADDR_7BIT, flags=_I2C_M_RD, len=length, buf=buf)
        data = _I2cRdwrIoctlData(msgs=ctypes.pointer(msg), nmsgs=1)
        try:
            fcntl.ioctl(self._fd, _I2C_RDWR, data)
            return bytes(buf)
        except OSError:
            return None

    def close(self) -> None:
        if self._fd is not None:
            try:
                os.close(self._fd)
            except OSError:
                pass
            self._fd = None


# =========================================================================
# Per-Session Runtime State Store (for CLI OSD-Off Handoff Across Invocations)
# =========================================================================

def _is_safe_private_dir(path: Path, uid: int) -> bool:
    """Verifies via lstat that path is a real directory (not a symlink) owned by uid
    with no group/other permissions (0o077 == 0).
    """
    try:
        st = os.lstat(str(path))
    except OSError:
        return False
    if not stat.S_ISDIR(st.st_mode) or stat.S_ISLNK(st.st_mode):
        return False
    if st.st_uid != uid:
        return False
    if (st.st_mode & 0o077) != 0:
        try:
            os.chmod(str(path), 0o700)
            st = os.lstat(str(path))
        except OSError:
            return False
        if not stat.S_ISDIR(st.st_mode) or st.st_uid != uid or (st.st_mode & 0o077) != 0:
            return False
    return True


def _ensure_private_user_dir(path: Path, uid: int) -> bool:
    try:
        if path.exists() or path.is_symlink():
            return _is_safe_private_dir(path, uid)
        path.mkdir(parents=True, mode=0o700, exist_ok=True)
        return _is_safe_private_dir(path, uid)
    except OSError:
        return False


def get_runtime_dir() -> Path:
    uid = os.getuid()
    xdg = os.environ.get("XDG_RUNTIME_DIR")
    if xdg:
        try:
            xdg_path = Path(xdg)
            st = os.lstat(str(xdg_path))
            if (
                stat.S_ISDIR(st.st_mode)
                and not stat.S_ISLNK(st.st_mode)
                and st.st_uid == uid
                and (st.st_mode & 0o022) == 0
            ):
                candidate = xdg_path / "xiaomi-dimming"
                if _ensure_private_user_dir(candidate, uid):
                    return candidate
        except OSError:
            pass

    # Never fall back to world-writable /tmp; use a private per-user directory under XDG_CACHE_HOME.
    xdg_cache = os.environ.get("XDG_CACHE_HOME")
    cache_root = Path(xdg_cache) if xdg_cache else (Path.home() / ".cache")
    fallback = cache_root / "xiaomi-dimming" / "run"
    if not _ensure_private_user_dir(fallback, uid):
        raise PermissionError(f"Unsafe or unwritable runtime directory: {fallback}")
    return fallback


class PwmHandoffStateStore:
    """Persists entered_ld_from_pwm_mode in XDG_RUNTIME_DIR (tmpfs, cleared on reboot)
    so separate one-shot CLI invocations (`xiaomi-dimming high` then `xiaomi-dimming off`)
    correctly restore RIU 0x042C bit 2 -> 0 when entered from OSD-Off mode, while NEVER
    touching 0x042C when OSD Local Dimming was already On.
    """

    def __init__(self, state_path: Optional[Path] = None) -> None:
        self._path = state_path or (get_runtime_dir() / "state.json")

    def _load_all(self) -> Dict[str, bool]:
        try:
            if not self._path.is_file():
                return {}
            raw = json.loads(self._path.read_text(encoding="utf-8"))
            if isinstance(raw, dict):
                return {str(k): bool(v) for k, v in raw.items()}
        except (OSError, ValueError):
            pass
        return {}

    def get_entered_from_pwm(self, key: str) -> bool:
        return self._load_all().get(key, False)

    def set_entered_from_pwm(self, key: str, value: bool) -> None:
        data = self._load_all()
        if data.get(key, False) == value:
            return
        data[key] = value
        tmp_path: Optional[str] = None
        try:
            self._path.parent.mkdir(parents=True, exist_ok=True)
            with tempfile.NamedTemporaryFile(
                mode="w",
                encoding="utf-8",
                dir=str(self._path.parent),
                prefix=".state.",
                suffix=".tmp",
                delete=False,
            ) as tf:
                tmp_path = tf.name
                tf.write(json.dumps(data))
            try:
                os.chmod(tmp_path, 0o600)
            except OSError:
                pass
            os.replace(tmp_path, self._path)
            tmp_path = None
        except OSError:
            pass
        finally:
            if tmp_path is not None:
                try:
                    os.unlink(tmp_path)
                except OSError:
                    pass


# =========================================================================
# Cross-Process Bus Lock (Linux flock Equivalent of Windows Named Mutex)
# =========================================================================

class _FileBusLock:
    def __init__(self, lock_path: Optional[Path] = None) -> None:
        self._path = lock_path or (get_runtime_dir() / "bus.lock")
        self._fd: Optional[int] = None

    def acquire(self, timeout_ms: int) -> bool:
        self._path.parent.mkdir(parents=True, exist_ok=True)
        fd = os.open(str(self._path), os.O_CREAT | os.O_RDWR, 0o600)
        dl = Deadline(timeout_ms)
        while True:
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                self._fd = fd
                return True
            except OSError as e:
                if e.errno not in (errno.EACCES, errno.EAGAIN):
                    os.close(fd)
                    raise
                if dl.expired:
                    os.close(fd)
                    return False
                time.sleep(0.01)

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
# Protocol & Local Dimming Engine (Exact v1.2.3 Port)
# =========================================================================

class DimmingEngine:
    DEFAULT_STATUS_DEADLINE_MS = 4500
    DEFAULT_SET_DEADLINE_MS = 8500
    ROLLBACK_DEADLINE_MS = 2500

    def __init__(
        self,
        primer: Optional[IBufferPrimer] = None,
        allowed_fingerprints: Optional[Sequence[FirmwareFingerprint]] = None,
        allow_unknown_firmware: bool = False,
        sleep_override: Optional[SleepFn] = None,
        pwm_state_store: Optional[PwmHandoffStateStore] = None,
    ) -> None:
        self._primer: IBufferPrimer = primer if primer is not None else AdaptiveProbeOrPrimeBufferPrimer()
        self._allowed_fingerprints: Tuple[FirmwareFingerprint, ...] = (
            tuple(allowed_fingerprints) if allowed_fingerprints is not None else ()
        )
        self._allow_unknown_firmware = allow_unknown_firmware
        self._sleep: SleepFn = sleep_override if sleep_override is not None else _default_sleep_ms
        self._pwm_state_store = pwm_state_store

        self.rollback_budget_ms = self.ROLLBACK_DEADLINE_MS
        self.post_rollback_measure_budget_ms = 1500

        self._cached_gate: Optional[FirmwareGateResult] = None
        self._has_confirmed_preserved: List[bool] = [False] * 7
        self._confirmed_preserved_bits: List[int] = [0] * 7
        self._has_confirmed_42c_preserved = False
        self._confirmed_42c_preserved_bits = 0
        self._entered_ld_from_pwm_mode = False
        self._pwm_state_loaded = False

    @property
    def cached_gate(self) -> Optional[FirmwareGateResult]:
        return self._cached_gate

    def invalidate_gate(self) -> None:
        self._cached_gate = None
        self._has_confirmed_42c_preserved = False
        self._entered_ld_from_pwm_mode = False
        self._pwm_state_loaded = False
        self._primer.reset_session_state()

    @staticmethod
    def _session_state_key(s: IDdcSession) -> str:
        return f"{s.edid_model}:{s.connector}"

    def _get_entered_ld_from_pwm(self, s: IDdcSession) -> bool:
        if not self._pwm_state_loaded and self._pwm_state_store is not None:
            self._entered_ld_from_pwm_mode = self._pwm_state_store.get_entered_from_pwm(
                self._session_state_key(s)
            )
            self._pwm_state_loaded = True
        return self._entered_ld_from_pwm_mode

    def _set_entered_ld_from_pwm(self, s: IDdcSession, val: bool) -> None:
        self._entered_ld_from_pwm_mode = val
        self._pwm_state_loaded = True
        if self._pwm_state_store is not None:
            self._pwm_state_store.set_entered_from_pwm(self._session_state_key(s), val)

    def try_read_vcp(
        self, s: IDdcSession, vcp_code: int, deadline: Deadline, stats: OpStats
    ) -> Tuple[bool, int, int, str]:
        req = DdcFrames.build_vcp_get_payload(vcp_code)
        attempt = 0
        while not deadline.expired:
            DdcCommandPolicy.check_payload(req)
            if s.write_ddc_payload(req):
                self._sleep(20 if attempt < 4 else 40)
                reply = s.read_ddc_raw(11)
                ok, max_val, cur_val = DdcFrames.parse_vcp_reply(reply, vcp_code)
                if ok:
                    raw_hex = DdcFrames.format_hex(reply, 11)
                    self._primer.notify_vcp_primed()
                    return (True, max_val, cur_val, raw_hex)
            stats.read_retries += 1
            self._sleep(10)
            attempt += 1

        self._primer.notify_transport_fault()
        return (False, 0, 0, "")

    def try_read_panel_id(
        self, s: IDdcSession, deadline: Deadline, stats: OpStats
    ) -> Tuple[bool, Optional[str], str]:
        """Reads CMD 0xCC 0x36 (panel ID string) in 16+16 byte chunks so DisplayPort 1.4 AUX
        native 16-byte burst transfers do not truncate the 30-byte reply.
        """
        req = DdcFrames.build_panel_id_payload()
        attempt = 0
        while not deadline.expired:
            DdcCommandPolicy.check_payload(req)
            if s.write_ddc_payload(req):
                self._sleep(40 if attempt < 4 else 55)
                chunk1 = s.read_ddc_raw(16)
                if (
                    chunk1 is not None
                    and len(chunk1) >= 4
                    and chunk1[0] == DdcFrames.DDC_WRITE_ADDR
                    and (chunk1[1] & 0x80) != 0
                ):
                    dlen = chunk1[1] & 0x7F
                    if 0 < dlen and dlen + 3 <= 16:
                        ok, panel_id = DdcFrames.try_parse_panel_id_reply(chunk1)
                        if ok:
                            raw_hex = DdcFrames.format_hex(chunk1, dlen + 3)
                            self._sleep(15)
                            return (True, panel_id, raw_hex)
                    elif 0 < dlen and dlen + 3 <= 32:
                        chunk2 = s.read_ddc_raw(16)
                        if chunk2 is not None and len(chunk2) == 16:
                            combined = chunk1 + chunk2
                            ok, panel_id = DdcFrames.try_parse_panel_id_reply(combined)
                            if ok:
                                raw_hex = DdcFrames.format_hex(combined, dlen + 3)
                                self._sleep(15)
                                return (True, panel_id, raw_hex)
            self._primer.notify_transport_fault()
            stats.read_retries += 1
            self._sleep(15)
            attempt += 1
        return (False, None, "")

    def try_read_reg_bound(
        self, s: IDdcSession, addr: int, deadline: Deadline, stats: OpStats
    ) -> Tuple[bool, int]:
        """Request-bound register read. Every register read passes through this method.
        Never raises on transport timeouts; returns (False, 0). PolicyViolationException propagates.
        """
        req = DdcFrames.build_reg_read_payload(addr)
        DdcCommandPolicy.check_payload(req)

        attempt = 0
        while not deadline.expired:
            if not self._primer.ensure_ready_for_reg_read(s, deadline, stats, self._sleep):
                return (False, 0)
            if deadline.expired:
                return (False, 0)

            DdcCommandPolicy.check_payload(req)
            if s.write_ddc_payload(req):
                self._sleep(6 if attempt < 4 else (12 if attempt < 8 else 25))
                recv = s.read_ddc_raw(8)
                if recv is not None:
                    if DdcFrames.is_valid_reg_reply(recv):
                        return (True, recv[2])
                else:
                    self._primer.notify_transport_fault()
            else:
                self._primer.notify_transport_fault()

            stats.read_retries += 1
            self._sleep(2 if attempt < 4 else 8)
            attempt += 1
        return (False, 0)

    def try_write_reg_verified(
        self,
        s: IDdcSession,
        addr: int,
        new_val: int,
        pre_read_val: int,
        deadline: Deadline,
        stats: OpStats,
    ) -> bool:
        DdcCommandPolicy.check_write(addr, new_val, pre_read_val)
        req = DdcFrames.build_reg_write_payload(addr, new_val)
        DdcCommandPolicy.check_payload(req)

        attempt = 0
        while not deadline.expired:
            if not s.write_ddc_payload(req):
                self._primer.notify_transport_fault()
                stats.write_retries += 1
                self._sleep(4 if attempt < 4 else 12)
                attempt += 1
                continue

            self._sleep(10 if attempt < 4 else (16 if attempt < 8 else 25))
            ok, read_back = self.try_read_reg_bound(s, addr, deadline, stats)
            if ok and read_back == new_val:
                return True

            stats.write_retries += 1
            self._sleep(4 if attempt < 4 else 10)
            attempt += 1
        return False

    def evaluate_firmware_gate(
        self, s: IDdcSession, deadline: Deadline, stats: OpStats
    ) -> FirmwareGateResult:
        has_c9, _, c9, raw_c9 = self.try_read_vcp(s, 0xC9, deadline, stats)
        if not deadline.expired:
            has_c8, _, c8, _ = self.try_read_vcp(s, 0xC8, deadline, stats)
        else:
            has_c8, c8 = False, 0
        if not deadline.expired:
            has_c6, _, c6, _ = self.try_read_vcp(s, 0xC6, deadline, stats)
        else:
            has_c6, c6 = False, 0
        if not deadline.expired:
            has_fd, _, fd, _ = self.try_read_vcp(s, 0xFD, deadline, stats)
        else:
            has_fd, fd = False, 0

        if not deadline.expired:
            has_panel, panel_id_opt, raw_panel = self.try_read_panel_id(s, deadline, stats)
        else:
            has_panel, panel_id_opt, raw_panel = False, None, ""
        panel_id = panel_id_opt or ""

        sig_48 = sig_b0 = reg_79 = 0
        has_regs = False
        if not deadline.expired:
            ok48, sig_48 = self.try_read_reg_bound(s, DdcCommandPolicy.REG_SIG_48, deadline, stats)
            if ok48:
                okb0, sig_b0 = self.try_read_reg_bound(s, DdcCommandPolicy.REG_SIG_B0, deadline, stats)
                if okb0:
                    ok79, reg_79 = self.try_read_reg_bound(s, DdcCommandPolicy.REG_GAIN_HI, deadline, stats)
                    has_regs = ok79

        edid_model = s.edid_model or ""

        def _make(
            passed: bool,
            timed_out: bool,
            used_override: bool,
            profile: str,
            reason: str,
        ) -> FirmwareGateResult:
            return FirmwareGateResult(
                passed=passed,
                timed_out=timed_out,
                used_unverified_override=used_override,
                edid_model=edid_model,
                matched_profile_name=profile,
                reason=reason,
                panel_id=panel_id,
                raw_panel_hex=raw_panel,
                has_c9=has_c9,
                vcp_c9=c9,
                raw_c9_hex=raw_c9,
                has_c8=has_c8,
                vcp_c8=c8,
                has_c6=has_c6,
                vcp_c6=c6,
                has_fd=has_fd,
                vcp_fd=fd,
                has_regs=has_regs,
                sig_48=sig_48,
                sig_b0=sig_b0,
                reg_79=reg_79,
            )

        # Mandatory non-skippable check 1: Panel string via CC 36
        if not has_panel:
            return _make(False, True, False, "", "Timed out reading panel ID (CMD 0xCC 0x36) from monitor.")
        if KnownFirmware.EXPECTED_PANEL_SUBSTRING not in panel_id:
            return _make(
                False,
                False,
                False,
                "",
                f"Panel ID mismatch (observed='{panel_id}', expected substring '{KnownFirmware.EXPECTED_PANEL_SUBSTRING}').",
            )

        # Mandatory non-skippable check 2: Bound SC2E signature & gain-MSB sanity (1x retry for ISR race)
        if has_regs and (sig_48 != 0xFF or sig_b0 != 0xFF or (reg_79 & 0x01) != 0) and not deadline.expired:
            ok48b, r48b = self.try_read_reg_bound(s, DdcCommandPolicy.REG_SIG_48, deadline, stats)
            if ok48b:
                okb0b, rb0b = self.try_read_reg_bound(s, DdcCommandPolicy.REG_SIG_B0, deadline, stats)
                if okb0b:
                    ok79b, r79b = self.try_read_reg_bound(s, DdcCommandPolicy.REG_GAIN_HI, deadline, stats)
                    if ok79b:
                        sig_48, sig_b0, reg_79 = r48b, rb0b, r79b

        if not has_regs:
            return _make(False, True, False, "", "Timed out reading SC2E signature registers (SC2E_48, SC2E_B0, SC2E_79).")
        if sig_48 != 0xFF or sig_b0 != 0xFF or (reg_79 & 0x01) != 0:
            return _make(
                False,
                False,
                False,
                "",
                f"SC2E register signature check failed (48=0x{sig_48:02X}, B0=0x{sig_b0:02X}, 79=0x{reg_79:02X}; expected 48=FF, B0=FF, 79&1=0).",
            )

        # Check 3: Multi-factor EDID + VCP fingerprint against allowlist
        if not self._allowed_fingerprints:
            if self._allow_unknown_firmware:
                return _make(
                    True,
                    False,
                    True,
                    "Unverified Override",
                    "Passed panel + SC2E checks using allow_unknown_firmware override (empty allowlist).",
                )
            return _make(
                False,
                False,
                False,
                "",
                "Read-only mode: no verified firmware fingerprints configured in KnownFirmware.",
            )

        if not (has_c9 and has_c8 and has_c6 and has_fd):
            if self._allow_unknown_firmware:
                return _make(
                    True,
                    False,
                    True,
                    "Unverified Override",
                    "Passed panel + SC2E checks using allow_unknown_firmware override (VCP fingerprint unreadable).",
                )
            return _make(
                False,
                deadline.expired,
                False,
                "",
                f"Could not read VCP firmware fingerprint (C9={'ok' if has_c9 else 'fail'}, "
                f"C8={'ok' if has_c8 else 'fail'}, C6={'ok' if has_c6 else 'fail'}, FD={'ok' if has_fd else 'fail'}).",
            )

        for fp in self._allowed_fingerprints:
            edid_ok = (not fp.edid_model) or (edid_model.lower() == fp.edid_model.lower())
            if (
                edid_ok
                and fp.panel_id_substring in panel_id
                and c9 == fp.expected_vcp_c9
                and c8 == fp.expected_vcp_c8
                and c6 == fp.expected_vcp_c6
                and fd == fp.expected_vcp_fd
            ):
                return _make(True, False, False, fp.name, f"Verified ({fp.name}).")

        if self._allow_unknown_firmware:
            return _make(
                True,
                False,
                True,
                "Unverified Override",
                f"Unverified firmware override active (EDID={edid_model} C9=0x{c9:04X} C8=0x{c8:04X} C6=0x{c6:04X} FD=0x{fd:04X}).",
            )

        return _make(
            False,
            False,
            False,
            "",
            f"Model/firmware not yet verified (EDID={edid_model} C9=0x{c9:04X} C8=0x{c8:04X} C6=0x{c6:04X} FD=0x{fd:04X}). Running read-only for safety.",
        )

    @staticmethod
    def decode_state(
        r4a: int, r8c: int, r78: int, r79: int, r3e: int, r87: int, r49: int
    ) -> DimmingState:
        if (
            r4a == 0x00
            and (r8c & 0x40) == 0
            and (r78 & 0xF0) == 0x00
            and (r79 & 0x01) == 0
            and (r3e & 0x0F) == 0x00
            and r87 == 0xF5
            and r49 == 0xF5
        ):
            return DimmingState.OFF

        if r4a == 0xFF and (r8c & 0x40) != 0 and r87 == r49:
            gain = ((r79 & 1) << 4) | (r78 >> 4)
            p2 = r3e & 0x0F
            if gain == 15 and p2 == 8 and r87 == 0x00:
                return DimmingState.HIGH
            if gain == 11 and p2 == 6 and r87 == 0x00:
                return DimmingState.MEDIUM
            if gain == 8 and p2 == 1 and r87 == 0xF5:
                return DimmingState.LOW

        return DimmingState.UNKNOWN

    def _try_read_reg_consensus(
        self, s: IDdcSession, addr: int, first_val: int, deadline: Deadline, stats: OpStats
    ) -> Tuple[bool, int]:
        """Confirms a register value via 2 consecutive agreeing bound reads to defeat the
        ~1-in-1,400 MT9800 180Hz VSync ISR bank-switch race in firmware ReadRegByte (0x0542B0).
        """
        prev = first_val
        for _ in range(4):
            if deadline.expired:
                break
            ok, cur = self.try_read_reg_bound(s, addr, deadline, stats)
            if not ok:
                return (False, first_val)
            if cur == prev:
                return (True, cur)
            prev = cur
        return (False, first_val)

    def _try_read_snapshot_raw(
        self, s: IDdcSession, deadline: Deadline, stats: OpStats
    ) -> Tuple[bool, Optional[DimmingSnapshot]]:
        ok4a, r4a = self.try_read_reg_bound(s, DdcCommandPolicy.REG_STRENGTH, deadline, stats)
        if not ok4a:
            return (False, None)
        ok8c, r8c = self.try_read_reg_bound(s, DdcCommandPolicy.REG_ENABLE, deadline, stats)
        if not ok8c:
            return (False, None)
        ok78, r78 = self.try_read_reg_bound(s, DdcCommandPolicy.REG_GAIN_LO, deadline, stats)
        if not ok78:
            return (False, None)
        ok79, r79 = self.try_read_reg_bound(s, DdcCommandPolicy.REG_GAIN_HI, deadline, stats)
        if not ok79:
            return (False, None)
        ok3e, r3e = self.try_read_reg_bound(s, DdcCommandPolicy.REG_PARAM2, deadline, stats)
        if not ok3e:
            return (False, None)
        ok87, r87 = self.try_read_reg_bound(s, DdcCommandPolicy.REG_FLOOR1, deadline, stats)
        if not ok87:
            return (False, None)
        ok49, r49 = self.try_read_reg_bound(s, DdcCommandPolicy.REG_FLOOR2, deadline, stats)
        if not ok49:
            return (False, None)

        state = self.decode_state(r4a, r8c, r78, r79, r3e, r87, r49)
        return (True, DimmingSnapshot(state, s.gpu_vendor, s.connector, r4a, r8c, r78, r79, r3e, r87, r49))

    def try_read_snapshot(
        self, s: IDdcSession, deadline: Deadline, stats: OpStats
    ) -> Tuple[bool, Optional[DimmingSnapshot]]:
        ok, snap = self._try_read_snapshot_raw(s, deadline, stats)
        if not ok or snap is None:
            return (False, None)

        if snap.state == DimmingState.UNKNOWN and not deadline.expired:
            ok2, retry_snap = self._try_read_snapshot_raw(s, deadline, stats)
            if ok2 and retry_snap is not None and retry_snap.state != DimmingState.UNKNOWN:
                snap = retry_snap
        return (True, snap)

    def read_snapshot(self, s: IDdcSession, deadline: Deadline, stats: OpStats) -> DimmingSnapshot:
        ok, snap = self.try_read_snapshot(s, deadline, stats)
        if not ok or snap is None:
            raise DdcTimeoutException("Timed out reading Xiaomi G Pro 27i SC2E status registers.")
        return snap

    def warm_status(self, s: IDdcSession, deadline: Deadline, stats: OpStats) -> DimmingSnapshot:
        """Strictly read-only warm-up: verifies & caches firmware gate + masked-register preserved bits."""
        if self._cached_gate is None or not self._cached_gate.passed:
            gate = self.evaluate_firmware_gate(s, deadline, stats)
            if gate.passed:
                self._cached_gate = gate

        snap = self.read_snapshot(s, deadline, stats)

        if not deadline.expired:
            masked_specs = (
                (1, DdcCommandPolicy.REG_ENABLE, snap.r8c, 0xBF),
                (2, DdcCommandPolicy.REG_GAIN_LO, snap.r78, 0x0F),
                (4, DdcCommandPolicy.REG_PARAM2, snap.r3e, 0xF0),
            )
            for idx, addr, pre_val, mask in masked_specs:
                if deadline.expired:
                    break
                if self._has_confirmed_preserved[idx]:
                    continue
                ok, confirmed = self._try_read_reg_consensus(s, addr, pre_val, deadline, stats)
                if ok:
                    self._has_confirmed_preserved[idx] = True
                    self._confirmed_preserved_bits[idx] = confirmed & mask

            if not self._has_confirmed_42c_preserved and not deadline.expired:
                ok_raw, raw42c = self.try_read_reg_bound(s, DdcCommandPolicy.REG_BL_MODE_GPIO, deadline, stats)
                if ok_raw:
                    ok_conf, conf42c = self._try_read_reg_consensus(
                        s, DdcCommandPolicy.REG_BL_MODE_GPIO, raw42c, deadline, stats
                    )
                    if ok_conf:
                        self._has_confirmed_42c_preserved = True
                        self._confirmed_42c_preserved_bits = conf42c & 0xFB
                        # Safe state.json clearing (#12/#28, 0 extra DDC reads): clear pwm_handoff ONLY
                        # when hardware directly confirms RIU 0x042C bit 2 == 0 (Global-PWM restored).
                        if (conf42c & 0x04) == 0 and self._get_entered_ld_from_pwm(s):
                            self._set_entered_ld_from_pwm(s, False)

        return snap

    def set_mode(
        self,
        s: IDdcSession,
        target: DimmingState,
        deadline: Deadline,
        stats: OpStats,
        is_hdr: bool = False,
    ) -> DimmingSnapshot:
        return self._set_mode_internal(s, target, None, deadline, stats, is_hdr=is_hdr)

    def _set_mode_internal(
        self,
        s: IDdcSession,
        target: DimmingState,
        pre_read_or_null: Optional[DimmingSnapshot],
        deadline: Deadline,
        stats: OpStats,
        is_hdr: bool = False,
    ) -> DimmingSnapshot:
        if target == DimmingState.OFF:
            strength, enable, gain_nibble, param2, floor = 0x00, False, 0x00, 0x00, 0xF5
        elif target == DimmingState.LOW:
            strength, enable, gain_nibble, param2, floor = 0xFF, True, 0x80, 0x01, 0xF5
        elif target == DimmingState.MEDIUM:
            strength, enable, gain_nibble, param2, floor = 0xFF, True, 0xB0, 0x06, 0x00
        elif target == DimmingState.HIGH:
            strength, enable, gain_nibble, param2, floor = 0xFF, True, 0xF0, 0x08, 0x00
        else:
            raise ValueError(f"Unsupported dimming mode: {target}")

        # 1. Evaluate firmware gate before any write (cached per session once passed)
        if self._cached_gate is None or not self._cached_gate.passed:
            self._cached_gate = self.evaluate_firmware_gate(s, deadline, stats)
        if not self._cached_gate.passed:
            if self._cached_gate.timed_out:
                raise DdcTimeoutException(self._cached_gate.reason)
            raise FirmwareNotVerifiedException(self._cached_gate.reason, self._cached_gate)

        # 2. Bound-read all 7 pre-state registers (reuse snapshot if toggle already measured it)
        pre = pre_read_or_null if pre_read_or_null is not None else self.read_snapshot(s, deadline, stats)

        # Unified 9-slot register table:
        #   0..6 = SC2E Local Dimming registers (4A, 8C, 78, 79, 3E, 87, 49)
        #   7    = SC2E_4B [Global Strength] (only populated on OSD-Off -> On handoff)
        #   8    = RIU 0x042C bit 2 GPIO (only populated on OSD-Off <-> On handoff)
        addrs = (
            DdcCommandPolicy.REG_STRENGTH,
            DdcCommandPolicy.REG_ENABLE,
            DdcCommandPolicy.REG_GAIN_LO,
            DdcCommandPolicy.REG_GAIN_HI,
            DdcCommandPolicy.REG_PARAM2,
            DdcCommandPolicy.REG_FLOOR1,
            DdcCommandPolicy.REG_FLOOR2,
            DdcCommandPolicy.REG_GLOBAL_STRENGTH,
            DdcCommandPolicy.REG_BL_MODE_GPIO,
        )

        pre_vals = [pre.r4a, pre.r8c, pre.r78, pre.r79, pre.r3e, pre.r87, pre.r49, 0, 0]
        tgt_vals = [
            strength,
            (pre_vals[1] | 0x40) if enable else (pre_vals[1] & 0xBF),
            (pre_vals[2] & 0x0F) | gain_nibble,
            pre_vals[3] & 0xFE,
            (pre_vals[4] & 0xF0) | param2,
            floor,
            floor,
            0,
            0,
        ]

        # 2b. VSync ISR bank-race consensus guard for every masked RMW register we plan to write
        masked_specs = (
            (1, 0xBF),
            (2, 0x0F),
            (3, 0xFE),
            (4, 0xF0),
        )
        for idx, preserved_mask in masked_specs:
            if pre_vals[idx] == tgt_vals[idx]:
                continue

            cur_preserved = pre_vals[idx] & preserved_mask
            if self._has_confirmed_preserved[idx] and self._confirmed_preserved_bits[idx] == cur_preserved:
                continue

            ok, confirmed = self._try_read_reg_consensus(s, addrs[idx], pre_vals[idx], deadline, stats)
            if not ok:
                raise DdcTimeoutException(
                    f"Timed out confirming masked pre-read consensus for 0x{addrs[idx]:08X}."
                )

            pre_vals[idx] = confirmed
            self._has_confirmed_preserved[idx] = True
            self._confirmed_preserved_bits[idx] = confirmed & preserved_mask
            if idx == 1:
                tgt_vals[1] = (confirmed | 0x40) if enable else (confirmed & 0xBF)
            elif idx == 2:
                tgt_vals[2] = (confirmed & 0x0F) | gain_nibble
            elif idx == 3:
                tgt_vals[3] = confirmed & 0xFE
            elif idx == 4:
                tgt_vals[4] = (confirmed & 0xF0) | param2

        # 2c. OSD-Off backlight mode handoff (RIU 0x042C bit 2 + SC2E_4B [Global Strength])
        will_enter_ld_from_pwm = False
        will_exit_ld_to_pwm = False

        if target != DimmingState.OFF:
            ok42c, raw42c = self.try_read_reg_bound(s, DdcCommandPolicy.REG_BL_MODE_GPIO, deadline, stats)
            if not ok42c:
                raise DdcTimeoutException("Timed out reading backlight mode GPIO (RIU 0x042C).")

            if (raw42c & 0x04) == 0:
                confirmed42c = raw42c
                cur_preserved_42c = raw42c & 0xFB
                if not self._has_confirmed_42c_preserved or self._confirmed_42c_preserved_bits != cur_preserved_42c:
                    ok_c, confirmed42c = self._try_read_reg_consensus(
                        s, DdcCommandPolicy.REG_BL_MODE_GPIO, raw42c, deadline, stats
                    )
                    if not ok_c:
                        raise DdcTimeoutException(
                            "Timed out confirming backlight mode GPIO consensus (RIU 0x042C)."
                        )
                    self._has_confirmed_42c_preserved = True
                    self._confirmed_42c_preserved_bits = confirmed42c & 0xFB

                if (confirmed42c & 0x04) == 0:
                    if is_hdr:
                        # HDR always requires 100% peak Global Strength (0xFF); never dim HDR with SDR VCP 0x10.
                        target4b = 0xFF
                    else:
                        ok_bri, max_bri, cur_bri, _ = self.try_read_vcp(s, 0x10, deadline, stats)
                        if not ok_bri:
                            raise DdcTimeoutException(
                                "Timed out reading VCP 0x10 brightness before enabling Local Dimming."
                            )

                        if max_bri > 0 and max_bri != 100:
                            brightness_pct = (cur_bri * 100 + (max_bri // 2)) // max_bri
                        else:
                            brightness_pct = cur_bri
                        target4b = DdcCommandPolicy.compute_ld_global_strength(brightness_pct)

                    ok4b, pre4b = self.try_read_reg_bound(
                        s, DdcCommandPolicy.REG_GLOBAL_STRENGTH, deadline, stats
                    )
                    if not ok4b:
                        raise DdcTimeoutException("Timed out reading SC2E_4B global strength.")

                    pre_vals[7] = pre4b
                    tgt_vals[7] = target4b
                    pre_vals[8] = confirmed42c
                    tgt_vals[8] = confirmed42c | 0x04
                    will_enter_ld_from_pwm = True
            elif self._get_entered_ld_from_pwm(s):
                # Already in LD-SPI mode from an earlier OSD-Off handoff:
                # In HDR, always force SC2E_4B = 0xFF (100% peak). In SDR, keep synced with VCP 0x10.
                if is_hdr:
                    ok4b, pre4b = self.try_read_reg_bound(
                        s, DdcCommandPolicy.REG_GLOBAL_STRENGTH, deadline, stats
                    )
                    if ok4b:
                        pre_vals[7] = pre4b
                        tgt_vals[7] = 0xFF
                else:
                    ok_bri, max_bri, cur_bri, _ = self.try_read_vcp(s, 0x10, deadline, stats)
                    if ok_bri:
                        ok4b, pre4b = self.try_read_reg_bound(
                            s, DdcCommandPolicy.REG_GLOBAL_STRENGTH, deadline, stats
                        )
                        if ok4b:
                            if max_bri > 0 and max_bri != 100:
                                brightness_pct = (cur_bri * 100 + (max_bri // 2)) // max_bri
                            else:
                                brightness_pct = cur_bri
                            pre_vals[7] = pre4b
                            tgt_vals[7] = DdcCommandPolicy.compute_ld_global_strength(brightness_pct)
        elif self._get_entered_ld_from_pwm(s):
            ok42c, raw42c = self.try_read_reg_bound(s, DdcCommandPolicy.REG_BL_MODE_GPIO, deadline, stats)
            if not ok42c:
                raise DdcTimeoutException(
                    "Timed out reading backlight mode GPIO (RIU 0x042C) while returning to Off."
                )

            if (raw42c & 0x04) != 0:
                confirmed42c = raw42c
                cur_preserved_42c = raw42c & 0xFB
                if not self._has_confirmed_42c_preserved or self._confirmed_42c_preserved_bits != cur_preserved_42c:
                    ok_c, confirmed42c = self._try_read_reg_consensus(
                        s, DdcCommandPolicy.REG_BL_MODE_GPIO, raw42c, deadline, stats
                    )
                    if not ok_c:
                        raise DdcTimeoutException(
                            "Timed out confirming backlight mode GPIO consensus (RIU 0x042C)."
                        )
                    self._has_confirmed_42c_preserved = True
                    self._confirmed_42c_preserved_bits = confirmed42c & 0xFB

                if (confirmed42c & 0x04) != 0:
                    pre_vals[8] = confirmed42c
                    tgt_vals[8] = confirmed42c & 0xFB
                    will_exit_ld_to_pwm = True
            else:
                self._set_entered_ld_from_pwm(s, False)

        # Pre-validate every intended write against DdcCommandPolicy BEFORE touching hardware
        write_reqs: List[Optional[bytes]] = [None] * 9
        for i in range(len(addrs)):
            if pre_vals[i] != tgt_vals[i]:
                DdcCommandPolicy.check_write(addrs[i], tgt_vals[i], pre_vals[i])
                req = DdcFrames.build_reg_write_payload(addrs[i], tgt_vals[i])
                DdcCommandPolicy.check_payload(req)
                write_reqs[i] = req

        # 3. Apply changed registers in strict glitch-free hardware stages with verified barriers
        #    Indices: 0=4A, 1=8C, 2=78, 3=79, 4=3E, 5=87, 6=49, 7=SC2E_4B, 8=RIU_042C
        floor_lowering = (pre_vals[5] != tgt_vals[5] and tgt_vals[5] == 0x00) or (
            pre_vals[6] != tgt_vals[6] and tgt_vals[6] == 0x00
        )
        floor_raising = (pre_vals[5] != tgt_vals[5] and tgt_vals[5] == 0xF5) or (
            pre_vals[6] != tgt_vals[6] and tgt_vals[6] == 0xF5
        )

        if target == DimmingState.OFF or floor_raising:
            stage_templates: Tuple[Tuple[int, ...], ...] = (
                (5, 6),           # Stage 1: Raise Floor to 0xF5 first (safe bright floor)
                (1, 0),           # Stage 2: Disable Enable/Strength (no-op for High->Low)
                (7, 2, 3, 4, 8),  # Stage 3: Sync SC2E_4B (for High/Med->Low) + Gain/Param2 + restore 0x042C bit 2 -> 0
            )
        elif floor_lowering:
            stage_templates = (
                (7, 2, 3, 4),     # Stage 1: Sync SC2E_4B + Gain/Param2 while 0x042C=PWM / LD OFF
                (8,),             # Stage 2: Flip 0x042C bit 2 -> 1 and verify BEFORE enabling LD
                (0, 1),           # Stage 3: Enable Strength & LD bit while 0x042C=1 & Floor=0xF5
                (5, 6),           # Stage 4: Lower Floor to 0x00 only after Stage 3 is verified!
            )
        else:
            stage_templates = (
                (7, 2, 3, 4),
                (8,),
                (0, 1),
                (5, 6),
            )

        verified_vals = list(pre_vals)
        attempted_indices: List[int] = []

        for stage in stage_templates:
            stage_changed = [idx for idx in stage if write_reqs[idx] is not None]
            if not stage_changed:
                continue

            for idx in stage_changed:
                if deadline.expired:
                    break
                attempted_indices.append(idx)
                req = write_reqs[idx]
                assert req is not None
                if not s.write_ddc_payload(req):
                    self._primer.notify_transport_fault()
                    stats.write_retries += 1
                self._sleep(12)

            for i in stage_changed:
                ok = False
                if not deadline.expired:
                    r_ok, read_back = self.try_read_reg_bound(s, addrs[i], deadline, stats)
                    ok = r_ok and (read_back == tgt_vals[i])

                if not ok and not deadline.expired:
                    stats.write_retries += 1
                    ok = self.try_write_reg_verified(s, addrs[i], tgt_vals[i], pre_vals[i], deadline, stats)

                if not ok:
                    # 4. Best-effort rollback within dedicated rollback deadline in reverse stage order
                    rb_deadline = Deadline(self.rollback_budget_ms)
                    for m in range(len(attempted_indices) - 1, -1, -1):
                        if rb_deadline.expired:
                            break
                        idx = attempted_indices[m]
                        slice_ms = max(15, rb_deadline.remaining_ms // (m + 1))
                        reg_rb_deadline = Deadline(slice_ms)
                        try:
                            cur_ok, cur_val = self.try_read_reg_bound(s, addrs[idx], reg_rb_deadline, stats)
                            if cur_ok and cur_val != pre_vals[idx]:
                                self.try_write_reg_verified(
                                    s, addrs[idx], pre_vals[idx], cur_val, reg_rb_deadline, stats
                                )
                        except PolicyViolationException:
                            pass

                    meas_deadline = Deadline(self.post_rollback_measure_budget_ms)
                    meas_ok, measured = self.try_read_snapshot(s, meas_deadline, stats)
                    if meas_ok and measured is not None:
                        if measured.state == pre.state:
                            raise DdcTimeoutException(
                                f"Write failed on 0x{addrs[i]:08X}; rolled back cleanly to "
                                f"{measured.state.value} [{measured.format_registers()}]."
                            )
                        if measured.state == target and not will_enter_ld_from_pwm and not will_exit_ld_to_pwm:
                            return measured
                        raise PartialStateException(
                            f"Write failed on 0x{addrs[i]:08X} and rollback left partial state "
                            f"({measured.state.value}) [{measured.format_registers()}].",
                            measured,
                        )

                    raise PartialStateException(
                        f"Write failed on 0x{addrs[i]:08X} and monitor became unreachable during rollback/verification.",
                        None,
                    )

                verified_vals[i] = tgt_vals[i]

        if will_enter_ld_from_pwm:
            self._set_entered_ld_from_pwm(s, True)
        elif will_exit_ld_to_pwm:
            self._set_entered_ld_from_pwm(s, False)

        verified_state = self.decode_state(
            verified_vals[0],
            verified_vals[1],
            verified_vals[2],
            verified_vals[3],
            verified_vals[4],
            verified_vals[5],
            verified_vals[6],
        )

        return DimmingSnapshot(
            verified_state,
            s.gpu_vendor,
            s.connector,
            verified_vals[0],
            verified_vals[1],
            verified_vals[2],
            verified_vals[3],
            verified_vals[4],
            verified_vals[5],
            verified_vals[6],
        )

    def toggle(
        self,
        s: IDdcSession,
        on_target: DimmingState,
        deadline: Deadline,
        stats: OpStats,
        is_hdr: bool = False,
    ) -> DimmingSnapshot:
        if on_target not in (DimmingState.HIGH, DimmingState.MEDIUM, DimmingState.LOW):
            on_target = DimmingState.HIGH

        if self._cached_gate is None or not self._cached_gate.passed:
            self._cached_gate = self.evaluate_firmware_gate(s, deadline, stats)
        if not self._cached_gate.passed:
            if self._cached_gate.timed_out:
                raise DdcTimeoutException(self._cached_gate.reason)
            raise FirmwareNotVerifiedException(self._cached_gate.reason, self._cached_gate)

        pre = self.read_snapshot(s, deadline, stats)
        currently_on = (pre.r4a != 0x00) and ((pre.r8c & 0x40) != 0)
        return self._set_mode_internal(
            s, DimmingState.OFF if currently_on else on_target, pre, deadline, stats, is_hdr=is_hdr
        )

    def is_pwm_handoff_active(self, s: IDdcSession) -> bool:
        return self._get_entered_ld_from_pwm(s)

    def restore_pwm_if_needed(
        self, s: IDdcSession, deadline: Deadline, stats: OpStats
    ) -> DimmingSnapshot:
        """Called on HDR -> SDR exit when OSD-Off pwm_handoff is active:
        - If LD is OFF (e.g. monitor reset SC2E on HDR -> SDR modeset): restores
          RIU 0x042C bit 2 -> 0 (Global-PWM at OSD brightness) and clears pwm_handoff.
        - If LD is still ON in SDR: re-syncs SC2E_4B to SDR VCP 0x10 LUT so SDR
          does not stay stuck at 100% HDR peak brightness (0xFF).
        """
        if self._cached_gate is None or not self._cached_gate.passed:
            self._cached_gate = self.evaluate_firmware_gate(s, deadline, stats)
        if not self._cached_gate.passed:
            if self._cached_gate.timed_out:
                raise DdcTimeoutException(self._cached_gate.reason)
            raise FirmwareNotVerifiedException(self._cached_gate.reason, self._cached_gate)

        snap = self.read_snapshot(s, deadline, stats)
        if not self._get_entered_ld_from_pwm(s):
            return snap

        if snap.state == DimmingState.UNKNOWN:
            raise DdcTimeoutException("Monitor returned UNKNOWN state during HDR -> SDR PWM restore.")

        if snap.state != DimmingState.OFF:
            # LD is still active in SDR: sync SC2E_4B from SDR VCP 0x10 LUT (keep 0x042C bit 2 = 1).
            ok_bri, max_bri, cur_bri, _ = self.try_read_vcp(s, 0x10, deadline, stats)
            if not ok_bri:
                raise DdcTimeoutException("Timed out reading VCP 0x10 brightness during HDR -> SDR restore.")
            ok4b, pre4b = self.try_read_reg_bound(
                s, DdcCommandPolicy.REG_GLOBAL_STRENGTH, deadline, stats
            )
            if not ok4b:
                raise DdcTimeoutException("Timed out reading SC2E_4B during HDR -> SDR restore.")
            brightness_pct = (
                (cur_bri * 100 + (max_bri // 2)) // max_bri
                if (max_bri > 0 and max_bri != 100)
                else cur_bri
            )
            target4b = DdcCommandPolicy.compute_ld_global_strength(brightness_pct)
            if pre4b != target4b:
                if not self.try_write_reg_verified(
                    s, DdcCommandPolicy.REG_GLOBAL_STRENGTH, target4b, pre4b, deadline, stats
                ):
                    raise DdcTimeoutException("Timed out restoring SC2E_4B SDR brightness after HDR exit.")
            return snap

        ok42c, raw42c = self.try_read_reg_bound(s, DdcCommandPolicy.REG_BL_MODE_GPIO, deadline, stats)
        if not ok42c:
            raise DdcTimeoutException("Timed out reading RIU 0x042C during HDR -> SDR PWM restore.")

        if (raw42c & 0x04) != 0:
            ok_c, confirmed42c = self._try_read_reg_consensus(
                s, DdcCommandPolicy.REG_BL_MODE_GPIO, raw42c, deadline, stats
            )
            if not ok_c:
                raise DdcTimeoutException("Timed out confirming RIU 0x042C consensus during PWM restore.")
            if (confirmed42c & 0x04) != 0:
                target42c = confirmed42c & 0xFB
                if not self.try_write_reg_verified(
                    s, DdcCommandPolicy.REG_BL_MODE_GPIO, target42c, confirmed42c, deadline, stats
                ):
                    raise DdcTimeoutException("Timed out restoring RIU 0x042C bit 2 -> 0 after HDR exit.")

        self._set_entered_ld_from_pwm(s, False)
        return snap


# =========================================================================
# Persistent Session Manager
# =========================================================================

class SessionManager:
    BUS_MUTEX_WAIT_MS = 10000
    MAX_CONSECUTIVE_TRANSPORT_FAILURES = 3

    def __init__(
        self,
        session_factory: Callable[[], IDdcSession],
        engine_factory: Callable[[bool], DimmingEngine],
        use_cross_process_lock: bool = True,
        lock_path: Optional[Path] = None,
        pwm_state_store: Optional[PwmHandoffStateStore] = None,
    ) -> None:
        self._sync = threading.Lock()
        self._session_factory = session_factory
        self._engine_factory = engine_factory
        self._use_cross_process_lock = use_cross_process_lock
        self._lock_path = lock_path
        self._pwm_state_store = pwm_state_store
        self._last_state_key: str = ""

        self._active_session: Optional[IDdcSession] = None
        self._active_engine: Optional[DimmingEngine] = None
        self._allow_unknown_firmware = False
        self._consecutive_transport_failures = 0
        self._disposed = False

        self.session_open_count = 0
        self.last_gate_result: Optional[FirmwareGateResult] = None

    def set_allow_unknown_firmware(self, allow: bool) -> None:
        with self._sync:
            if self._allow_unknown_firmware == allow:
                return
            self._allow_unknown_firmware = allow
            self._close_session_locked()

    def _close_session_locked(self) -> None:
        if self._active_session is not None:
            try:
                self._active_session.close()
            except Exception:
                pass
            self._active_session = None
        self._active_engine = None
        self._consecutive_transport_failures = 0

    def _ensure_session_locked(self) -> None:
        if self._disposed:
            raise RuntimeError("SessionManager is closed.")
        if self._active_session is None:
            self._active_session = self._session_factory()
            self._active_engine = self._engine_factory(self._allow_unknown_firmware)
            self.session_open_count += 1
            self._consecutive_transport_failures = 0

    def _execute(
        self,
        deadline_ms: int,
        body: Callable[[IDdcSession, DimmingEngine, Deadline, OpStats], DimmingSnapshot],
    ) -> OperationResult:
        stats = OpStats()
        start_ns = time.monotonic_ns()
        vendor = ""
        conn = ""
        gate: Optional[FirmwareGateResult] = None

        with self._sync:
            bus_lock: Optional[_FileBusLock] = None
            try:
                if self._use_cross_process_lock:
                    bus_lock = _FileBusLock(self._lock_path)
                    if not bus_lock.acquire(self.BUS_MUTEX_WAIT_MS):
                        raise DdcTimeoutException("Timed out waiting for monitor DDC/CI bus lock.")

                self._ensure_session_locked()
                assert self._active_session is not None
                assert self._active_engine is not None
                vendor = self._active_session.gpu_vendor
                conn = self._active_session.connector
                self._last_state_key = f"{self._active_session.edid_model}:{self._active_session.connector}"

                deadline = Deadline(deadline_ms)
                snap = body(self._active_session, self._active_engine, deadline, stats)

                gate = self._active_engine.cached_gate
                if gate is not None:
                    self.last_gate_result = gate
                self._consecutive_transport_failures = 0

                stats.elapsed_ms = (time.monotonic_ns() - start_ns) // 1_000_000
                return OperationResult.ok(snap, gate, stats)
            except Exception as ex:
                if self._active_engine is not None and self._active_engine.cached_gate is not None:
                    gate = self._active_engine.cached_gate
                    self.last_gate_result = gate

                if isinstance(ex, MonitorNotFoundException):
                    self._close_session_locked()
                elif isinstance(ex, (DdcTimeoutException, DdcProtocolException, PartialStateException)):
                    self._consecutive_transport_failures += 1
                    if self._consecutive_transport_failures >= self.MAX_CONSECUTIVE_TRANSPORT_FAILURES:
                        self._close_session_locked()

                stats.elapsed_ms = (time.monotonic_ns() - start_ns) // 1_000_000
                return OperationResult.from_exception(ex, vendor, conn, gate, stats)
            finally:
                if bus_lock is not None:
                    bus_lock.release()

    def get_status(self) -> OperationResult:
        return self._execute(
            DimmingEngine.DEFAULT_STATUS_DEADLINE_MS,
            lambda s, eng, dl, st: eng.read_snapshot(s, dl, st),
        )

    def warm_status(self) -> OperationResult:
        return self._execute(
            DimmingEngine.DEFAULT_SET_DEADLINE_MS,
            lambda s, eng, dl, st: eng.warm_status(s, dl, st),
        )

    def set_mode(self, mode: DimmingState, is_hdr: bool = False) -> OperationResult:
        return self._execute(
            DimmingEngine.DEFAULT_SET_DEADLINE_MS,
            lambda s, eng, dl, st: eng.set_mode(s, mode, dl, st, is_hdr=is_hdr),
        )

    def toggle(self, on_target: DimmingState, is_hdr: bool = False) -> OperationResult:
        return self._execute(
            DimmingEngine.DEFAULT_SET_DEADLINE_MS,
            lambda s, eng, dl, st: eng.toggle(s, on_target, dl, st, is_hdr=is_hdr),
        )

    def is_pwm_handoff_active(self) -> bool:
        with self._sync:
            if self._active_session is not None and self._active_engine is not None:
                return self._active_engine.is_pwm_handoff_active(self._active_session)
            if self._pwm_state_store is not None and self._last_state_key:
                return self._pwm_state_store.get_entered_from_pwm(self._last_state_key)
        return False

    def restore_pwm_if_needed(self) -> OperationResult:
        return self._execute(
            DimmingEngine.DEFAULT_SET_DEADLINE_MS,
            lambda s, eng, dl, st: eng.restore_pwm_if_needed(s, dl, st),
        )

    def probe_read_only(self) -> OperationResult:
        probed_gate_box: List[Optional[FirmwareGateResult]] = [None]

        def _body(s: IDdcSession, eng: DimmingEngine, dl: Deadline, st: OpStats) -> DimmingSnapshot:
            probed_gate = eng.evaluate_firmware_gate(s, dl, st)
            probed_gate_box[0] = probed_gate
            self.last_gate_result = probed_gate
            snap = eng.read_snapshot(s, dl, st)
            if not dl.expired:
                ok_gpio, bl_gpio = eng.try_read_reg_bound(s, DdcCommandPolicy.REG_BL_MODE_GPIO, dl, st)
                if ok_gpio and not dl.expired:
                    ok_str, bl_str = eng.try_read_reg_bound(s, DdcCommandPolicy.REG_GLOBAL_STRENGTH, dl, st)
                    if ok_str:
                        snap = snap.with_backlight_info(bl_gpio, bl_str)
            return snap

        res = self._execute(DimmingEngine.DEFAULT_SET_DEADLINE_MS, _body)
        if probed_gate_box[0] is not None and res.gate_result is None:
            return OperationResult(
                success=res.success,
                state=res.state,
                snapshot=res.snapshot,
                gate_result=probed_gate_box[0],
                error_kind=res.error_kind,
                short_reason=res.short_reason,
                message=res.message,
                gpu_vendor=res.gpu_vendor,
                connector=res.connector,
                stats=res.stats,
            )
        return res

    def invalidate(self, _reason: str = "") -> None:
        with self._sync:
            if not self._disposed:
                self._close_session_locked()

    def close(self) -> None:
        with self._sync:
            if self._disposed:
                return
            self._disposed = True
            self._close_session_locked()

    def __enter__(self) -> "SessionManager":
        return self

    def __exit__(self, exc_type, exc, tb) -> None:
        self.close()


def create_linux_session_manager(
    explicit_bus: Optional[str] = None,
    allow_unknown_firmware: bool = False,
) -> SessionManager:
    def _open_session() -> IDdcSession:
        sess, diag = LinuxI2cSession.try_open(explicit_bus=explicit_bus)
        if sess is None:
            raise MonitorNotFoundException(diag)
        return sess

    state_store = PwmHandoffStateStore()
    mgr = SessionManager(
        session_factory=_open_session,
        engine_factory=lambda allow: DimmingEngine(
            primer=AdaptiveProbeOrPrimeBufferPrimer(),
            allowed_fingerprints=KnownFirmware.VERIFIED_PROFILES,
            allow_unknown_firmware=allow,
            sleep_override=None,
            pwm_state_store=state_store,
        ),
        use_cross_process_lock=True,
        pwm_state_store=state_store,
    )
    mgr.set_allow_unknown_firmware(allow_unknown_firmware)
    return mgr
