"""Command-line interface matching Windows v1.2.3 CliRunner commands, JSON schema, and exit codes."""

from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Dict, Optional, Sequence, TextIO

from . import __version__
from .backend import SessionManager, create_linux_session_manager
from .protocol import DimmingState, OperationErrorKind, OperationResult, OpStats


@dataclass
class CliSettings:
    toggle_target: DimmingState = DimmingState.HIGH
    allow_unknown_firmware: bool = False
    enforce_mode: bool = False
    desired_mode: DimmingState = DimmingState.OFF
    desired_mode_sdr: DimmingState = DimmingState.OFF
    desired_mode_hdr: DimmingState = DimmingState.UNKNOWN

    @staticmethod
    def default_config_path() -> Path:
        xdg = os.environ.get("XDG_CONFIG_HOME")
        if xdg:
            return Path(xdg) / "xiaomi-dimming" / "config.txt"
        return Path.home() / ".config" / "xiaomi-dimming" / "config.txt"

    @staticmethod
    def _parse_mode(vl: str) -> Optional[DimmingState]:
        if vl == "high":
            return DimmingState.HIGH
        if vl in ("medium", "med"):
            return DimmingState.MEDIUM
        if vl == "low":
            return DimmingState.LOW
        if vl == "off":
            return DimmingState.OFF
        if vl == "unknown":
            return DimmingState.UNKNOWN
        return None

    @classmethod
    def load(cls, path: Optional[Path] = None) -> "CliSettings":
        cfg_path = path or cls.default_config_path()
        settings = cls()
        has_sdr = False
        has_hdr = False
        try:
            if cfg_path.is_file():
                for raw_line in cfg_path.read_text(encoding="utf-8", errors="ignore").splitlines():
                    line = raw_line.strip()
                    if not line or line.startswith("#") or "=" not in line:
                        continue
                    k, v = line.split("=", 1)
                    kl = k.strip().lower()
                    vl = v.strip().lower()
                    if kl == "target":
                        if vl in ("medium", "med"):
                            settings.toggle_target = DimmingState.MEDIUM
                        elif vl == "low":
                            settings.toggle_target = DimmingState.LOW
                        else:
                            settings.toggle_target = DimmingState.HIGH
                    elif kl == "allow_unknown_firmware":
                        settings.allow_unknown_firmware = vl in ("true", "1")
                    elif kl == "enforce_mode":
                        settings.enforce_mode = vl in ("true", "1")
                    elif kl == "desired_mode":
                        m = cls._parse_mode(vl)
                        if m is not None:
                            settings.desired_mode = m
                    elif kl == "desired_mode_sdr":
                        m = cls._parse_mode(vl)
                        if m is not None:
                            settings.desired_mode_sdr = m
                            has_sdr = True
                    elif kl == "desired_mode_hdr":
                        m = cls._parse_mode(vl)
                        if m is not None:
                            settings.desired_mode_hdr = m
                            has_hdr = True
        except OSError:
            pass
        if not has_sdr:
            settings.desired_mode_sdr = settings.desired_mode
        if not has_hdr:
            settings.desired_mode_hdr = DimmingState.UNKNOWN
        return settings


def exit_code_for_error(kind: OperationErrorKind) -> int:
    if kind == OperationErrorKind.NONE:
        return 0
    if kind == OperationErrorKind.MONITOR_NOT_FOUND:
        return 3
    if kind in (OperationErrorKind.FIRMWARE_NOT_VERIFIED, OperationErrorKind.POLICY_VIOLATION):
        return 4
    if kind in (OperationErrorKind.TIMEOUT, OperationErrorKind.PROTOCOL_ERROR):
        return 5
    if kind == OperationErrorKind.PARTIAL_STATE:
        return 6
    return 1


def print_usage(w: TextIO) -> None:
    w.write(f"Xiaomi G Pro 27i Local Dimming Controller v{__version__} (Linux /dev/i2c-*)\n")
    w.write("Supported GPUs: AMD, NVIDIA, and Intel via Linux i2c-dev.\n")
    w.write("Usage: xiaomi-dimming <command> [--json] [--bus /dev/i2c-N] [--target high|medium|low]\n")
    w.write("Commands:\n")
    w.write("  status   Read current hardware Local Dimming mode & SC2E registers (read-only)\n")
    w.write("  probe    Full read-only monitor, EDID, VCP, panel ID & firmware gate diagnostics\n")
    w.write("  toggle   Flip Off <-> High (or Medium/Low, based on --target or config)\n")
    w.write("  high     Switch Local Dimming to High\n")
    w.write("  medium   Switch Local Dimming to Medium\n")
    w.write("  low      Switch Local Dimming to Low\n")
    w.write("  off      Switch Local Dimming to Off\n")
    w.write("Exit codes: 0=ok, 1=error, 2=usage, 3=not-found, 4=firmware/policy, 5=timeout/protocol, 6=partial-state\n")


def _write_probe_text(stdout: TextIO, stderr: TextIO, res: OperationResult) -> None:
    if not res.success and res.gate_result is None and res.snapshot is None:
        stderr.write(f"Probe failed [{res.error_kind.value}]: {res.message}\n")
        return

    g = res.gate_result
    edid_label = g.edid_model if (g is not None and g.edid_model) else "XMI27B2"
    edid_desc = (
        "XMIB015 (Redmi G Pro 27 CN - 00 FF FF FF FF FF FF 00 61 A9 15 B0)"
        if edid_label == "XMIB015"
        else "XMI27B2 (Xiaomi G Pro 27i Global - 00 FF FF FF FF FF FF 00 61 A9 B2 27)"
    )

    stdout.write("=== Xiaomi/Redmi G Pro 27i Read-Only Probe ===\n")
    stdout.write(f"App Version : {__version__}.0 (Linux)\n")
    stdout.write(f"EDID Match  : {edid_desc}\n")
    stdout.write(f"GPU Vendor  : {res.gpu_vendor}\n")
    stdout.write(f"Connector   : {res.connector}\n")

    if g is not None:
        stdout.write(
            f"VCP 0xC9    : {'OK' if g.has_c9 else 'FAIL'} (cur=0x{g.vcp_c9:04X}, raw=[{g.raw_c9_hex}])\n"
        )
        stdout.write(
            f"VCP 0xC8    : {'OK' if g.has_c8 else 'FAIL'} (cur=0x{g.vcp_c8:04X}, Controller Type)\n"
        )
        stdout.write(
            f"VCP 0xC6    : {'OK' if g.has_c6 else 'FAIL'} (cur=0x{g.vcp_c6:04X}, App Enable Key)\n"
        )
        stdout.write(
            f"VCP 0xFD    : {'OK' if g.has_fd else 'FAIL'} (cur=0x{g.vcp_fd:04X}, Vendor VCP)\n"
        )
        stdout.write(f"CMD CC 36   : '{g.panel_id}'\n")
        stdout.write(f"CC 36 Raw   : [{g.raw_panel_hex}]\n")
        stdout.write(f"SC2E Sig    : 48=0x{g.sig_48:02X} B0=0x{g.sig_b0:02X} 79=0x{g.reg_79:02X}\n")
        verdict = "PASS (writes permitted)" if g.passed else "FAIL (read-only mode)"
        stdout.write(
            f"Gate Verdict: {verdict} (Profile='{g.matched_profile_name}', "
            f"Override={g.used_unverified_override}) - {g.reason}\n"
        )

    if res.snapshot is not None:
        stdout.write(f"LD State    : {res.snapshot.state.value.upper()}\n")
        stdout.write(f"LD Regs     : [{res.snapshot.format_registers()}]\n")
        if res.snapshot.has_backlight_info:
            bit2 = 1 if (res.snapshot.bl_mode_gpio & 0x04) != 0 else 0
            mode_str = "LD-SPI" if bit2 == 1 else "Global-PWM"
            stdout.write(
                f"BL Mode/Str : RIU_042C=0x{res.snapshot.bl_mode_gpio:02X} "
                f"(bit2={bit2}, {mode_str}) SC2E_4B=0x{res.snapshot.global_strength:02X}\n"
            )

    if res.stats is not None:
        stdout.write(
            f"Timing/Stats: elapsed={res.stats.elapsed_ms}ms primes={res.stats.prime_calls} "
            f"primeRetries={res.stats.prime_retries} fastProbes={res.stats.fast_probes} "
            f"readRetries={res.stats.read_retries}\n"
        )

    if not res.success:
        stderr.write(f"Probe error [{res.error_kind.value}]: {res.message}\n")


def _write_json_output(w: TextIO, command: str, res: OperationResult) -> None:
    st = res.stats if res.stats is not None else OpStats()
    obj: Dict[str, Any] = {
        "command": command,
        "success": res.success,
        "exitCode": 0 if res.success else exit_code_for_error(res.error_kind),
        "errorKind": res.error_kind.value,
        "shortReason": res.short_reason,
        "message": res.message,
        "gpuVendor": res.gpu_vendor,
        "connector": res.connector,
        "state": res.state.value.lower(),
    }

    if res.snapshot is not None:
        obj["registers"] = {
            "4A": f"{res.snapshot.r4a:02X}",
            "8C": f"{res.snapshot.r8c:02X}",
            "78": f"{res.snapshot.r78:02X}",
            "79": f"{res.snapshot.r79:02X}",
            "3E": f"{res.snapshot.r3e:02X}",
            "87": f"{res.snapshot.r87:02X}",
            "49": f"{res.snapshot.r49:02X}",
        }
        if res.snapshot.has_backlight_info:
            bit2 = 1 if (res.snapshot.bl_mode_gpio & 0x04) != 0 else 0
            obj["backlight"] = {
                "riu042c": f"0x{res.snapshot.bl_mode_gpio:02X}",
                "bit2": bit2,
                "mode": "LD-SPI" if bit2 == 1 else "Global-PWM",
                "sc2e4b": f"0x{res.snapshot.global_strength:02X}",
            }
    else:
        obj["registers"] = None

    if res.gate_result is not None:
        g = res.gate_result
        obj["gate"] = {
            "passed": g.passed,
            "edidModel": g.edid_model,
            "override": g.used_unverified_override,
            "profile": g.matched_profile_name,
            "reason": g.reason,
            "panelId": g.panel_id,
            "rawPanelHex": g.raw_panel_hex,
            "vcpC9": f"0x{g.vcp_c9:04X}",
            "rawC9Hex": g.raw_c9_hex,
            "vcpC8": f"0x{g.vcp_c8:04X}",
            "vcpC6": f"0x{g.vcp_c6:04X}",
            "vcpFD": f"0x{g.vcp_fd:04X}",
            "sig48": f"0x{g.sig_48:02X}",
            "sigB0": f"0x{g.sig_b0:02X}",
            "reg79": f"0x{g.reg_79:02X}",
        }
    else:
        obj["gate"] = None

    obj["stats"] = {
        "elapsedMs": st.elapsed_ms,
        "primes": st.prime_calls,
        "primeRetries": st.prime_retries,
        "fastProbes": st.fast_probes,
        "readRetries": st.read_retries,
        "writeRetries": st.write_retries,
    }

    w.write(json.dumps(obj, separators=(",", ":")) + "\n")


def _try_delegate_to_running_tray(command: str, target_override: Optional[DimmingState]) -> bool:
    """If the Xiaomi Dimming tray GUI is running on session D-Bus, delegate write commands
    to it so hotkeys (e.g. Ctrl+Shift+Z) stay 100% in sync with SDR/HDR Enforce memory,
    HDR SC2E_4B=0xFF protection, and the tray icon.
    """
    if command not in ("toggle", "high", "on", "medium", "med", "low", "off"):
        return False
    if not os.environ.get("DBUS_SESSION_BUS_ADDRESS") and not os.environ.get("XDG_RUNTIME_DIR"):
        return False
    gdbus = shutil.which("gdbus")
    if not gdbus:
        return False
    tgt = target_override.value.lower() if target_override is not None else ""
    try:
        proc = subprocess.run(
            [
                gdbus, "call", "--session",
                "--dest", "org.xiaomi.Dimming",
                "--object-path", "/org/xiaomi/Dimming",
                "--method", "org.xiaomi.Dimming.Trigger",
                command, tgt,
            ],
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            timeout=1.0,
            text=True,
        )
        return proc.returncode == 0 and "true" in (proc.stdout or "").lower()
    except (OSError, subprocess.SubprocessError):
        return False


def run_cli(
    args: Sequence[str],
    settings: Optional[CliSettings] = None,
    manager_override: Optional[SessionManager] = None,
    stdout: Optional[TextIO] = None,
    stderr: Optional[TextIO] = None,
) -> int:
    out = stdout if stdout is not None else sys.stdout
    err = stderr if stderr is not None else sys.stderr
    cfg = settings if settings is not None else CliSettings.load()

    if not args:
        print_usage(out)
        return 2

    command: Optional[str] = None
    json_mode = False
    explicit_bus: Optional[str] = None
    target_override: Optional[DimmingState] = None

    i = 0
    while i < len(args):
        raw = (args[i] or "").strip()
        al = raw.lower()
        if al == "--json":
            json_mode = True
            i += 1
            continue
        if al in ("--help", "-h", "/?"):
            print_usage(out)
            return 0
        if al == "--bus":
            if i + 1 >= len(args):
                err.write("Missing value for --bus\n")
                print_usage(err)
                return 2
            explicit_bus = args[i + 1].strip()
            i += 2
            continue
        if al == "--target":
            if i + 1 >= len(args):
                err.write("Missing value for --target\n")
                print_usage(err)
                return 2
            tv = args[i + 1].strip().lower()
            if tv == "high":
                target_override = DimmingState.HIGH
            elif tv in ("medium", "med"):
                target_override = DimmingState.MEDIUM
            elif tv == "low":
                target_override = DimmingState.LOW
            else:
                err.write(f"Invalid --target value: {args[i + 1]}\n")
                print_usage(err)
                return 2
            i += 2
            continue
        if al.startswith("-"):
            err.write(f"Unknown option: {raw}\n")
            print_usage(err)
            return 2
        if command is None:
            command = al
        else:
            err.write(f"Unexpected extra argument: {raw}\n")
            print_usage(err)
            return 2
        i += 1

    if not command:
        print_usage(err)
        return 2

    valid_commands = ("status", "high", "on", "medium", "med", "low", "off", "toggle", "probe")
    if command not in valid_commands:
        err.write(f"Unknown command: {command}\n")
        print_usage(err)
        return 2

    local_mgr: Optional[SessionManager] = None
    try:
        mgr = manager_override
        if (
            mgr is None
            and not json_mode
            and explicit_bus is None
            and _try_delegate_to_running_tray(command, target_override)
        ):
            out.write(f"Xiaomi G Pro 27i: Delegated '{command}' to running tray.\n")
            return 0
        if mgr is None:
            local_mgr = create_linux_session_manager(
                explicit_bus=explicit_bus,
                allow_unknown_firmware=cfg.allow_unknown_firmware,
            )
            mgr = local_mgr

        toggle_target = target_override if target_override is not None else cfg.toggle_target

        if command == "probe":
            res = mgr.probe_read_only()
        elif command == "status":
            res = mgr.get_status()
        elif command == "toggle":
            res = mgr.toggle(toggle_target)
        elif command in ("high", "on"):
            res = mgr.set_mode(DimmingState.HIGH)
        elif command in ("medium", "med"):
            res = mgr.set_mode(DimmingState.MEDIUM)
        elif command == "low":
            res = mgr.set_mode(DimmingState.LOW)
        else:
            res = mgr.set_mode(DimmingState.OFF)

        if json_mode:
            _write_json_output(out, command, res)
        elif command == "probe":
            _write_probe_text(out, err, res)
        elif res.success and res.snapshot is not None:
            out.write(
                f"Xiaomi G Pro 27i ({res.connector} / {res.gpu_vendor}): "
                f"Local Dimming = {res.state.value.upper()} "
                f"[{res.snapshot.format_registers()}] ({res.stats.elapsed_ms} ms)\n"
            )
        else:
            err.write(f"Error [{res.error_kind.value}]: {res.message}\n")
            if res.snapshot is not None:
                err.write(f"Measured registers: [{res.snapshot.format_registers()}]\n")

        return 0 if res.success else exit_code_for_error(res.error_kind)
    finally:
        if local_mgr is not None:
            local_mgr.close()


def main(argv: Optional[Sequence[str]] = None) -> int:
    return run_cli(sys.argv[1:] if argv is None else argv)
