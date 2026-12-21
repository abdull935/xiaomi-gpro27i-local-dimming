#!/usr/bin/env python3
"""Deterministic single-file zipapp builder for Xiaomi G Pro 27i Linux CLI & Tray GUI.

Produces two standalone executable Python 3 zipapps with `#!/usr/bin/env python3`,
chmod +x, sorted ZIP entries, and fixed ZIP timestamps so repeated builds yield
identical SHA-256 digests:
  - dist/xiaomi-dimming-linux      (pure CLI, zero GUI modules/dependencies)
  - dist/xiaomi-dimming-linux-gui  (silent system-tray GUI + CLI passthrough)

Zero external dependencies (Python 3 standard library only).
"""

from __future__ import annotations

import argparse
import hashlib
import io
import os
import stat
import sys
import zipapp
import zipfile
from pathlib import Path
from typing import Iterable, List, Optional, Tuple

INTERPRETER = "/usr/bin/env python3"
FIXED_ZIP_TIMESTAMP = (2026, 1, 1, 0, 0, 0)

CLI_MODULES: Tuple[str, ...] = (
    "__init__.py",
    "__main__.py",
    "protocol.py",
    "backend.py",
    "cli.py",
)

GUI_MODULES: Tuple[str, ...] = CLI_MODULES + (
    "icons.py",
    "gui_core.py",
    "wayland_hdr.py",
    "sni_dbus.py",
    "gui.py",
)

CLI_MAIN_STUB = (
    "import sys\n"
    "from xiaomi_dimming.cli import main\n"
    "if __name__ == '__main__':\n"
    "    raise SystemExit(main())\n"
).encode("utf-8")

GUI_MAIN_STUB = (
    "import sys\n"
    "from xiaomi_dimming.gui import main\n"
    "if __name__ == '__main__':\n"
    "    raise SystemExit(main())\n"
).encode("utf-8")


def _collect_package_files(
    pkg_dir: Path,
    module_names: Iterable[str],
    main_stub: bytes,
) -> List[Tuple[str, bytes]]:
    if not pkg_dir.is_dir():
        raise FileNotFoundError(f"Package directory not found: {pkg_dir}")

    entries: List[Tuple[str, bytes]] = [("__main__.py", main_stub)]
    for name in sorted(set(module_names)):
        path = pkg_dir / name
        if not path.is_file():
            raise FileNotFoundError(f"Expected package file missing: {path}")
        rel = path.relative_to(pkg_dir.parent).as_posix()
        raw = path.read_bytes().replace(b"\r\n", b"\n")
        entries.append((rel, raw))

    entries.sort(key=lambda item: item[0])
    return entries


def build_zipapp_bytes(
    pkg_dir: Path,
    variant: str = "cli",
) -> bytes:
    if variant == "cli":
        entries = _collect_package_files(pkg_dir, CLI_MODULES, CLI_MAIN_STUB)
    elif variant == "gui":
        entries = _collect_package_files(pkg_dir, GUI_MODULES, GUI_MAIN_STUB)
    else:
        raise ValueError(f"Unknown variant: {variant}")

    buf = io.BytesIO()
    buf.write(f"#!{INTERPRETER}\n".encode("utf-8"))

    with zipfile.ZipFile(
        buf,
        mode="w",
        compression=zipfile.ZIP_DEFLATED,
        compresslevel=9,
    ) as zf:
        for arcname, content in entries:
            zi = zipfile.ZipInfo(filename=arcname, date_time=FIXED_ZIP_TIMESTAMP)
            zi.compress_type = zipfile.ZIP_DEFLATED
            zi.create_system = 3  # Unix
            zi.external_attr = 0o100644 << 16
            zf.writestr(zi, content)

    return buf.getvalue()


def build_standalone(output_path: Path, pkg_dir: Path, variant: str = "cli") -> str:
    payload = build_zipapp_bytes(pkg_dir, variant=variant)
    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_bytes(payload)

    mode = output_path.stat().st_mode
    output_path.chmod(
        mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH | stat.S_IRUSR | stat.S_IRGRP | stat.S_IROTH
    )

    interp = zipapp.get_interpreter(output_path)
    if interp != INTERPRETER:
        raise RuntimeError(f"Unexpected zipapp interpreter: {interp!r} != {INTERPRETER!r}")

    return hashlib.sha256(payload).hexdigest()


def main(argv: Optional[List[str]] = None) -> int:
    script_dir = Path(__file__).resolve().parent
    repo_root = script_dir.parent
    dist_dir = repo_root / "dist"
    pkg_dir = script_dir / "xiaomi_dimming"

    parser = argparse.ArgumentParser(
        description="Build deterministic standalone Linux CLI & Tray GUI zipapps."
    )
    parser.add_argument(
        "--dist-dir",
        type=Path,
        default=dist_dir,
        help=f"Output directory (default: {dist_dir})",
    )
    parser.add_argument(
        "--variant",
        choices=("all", "cli", "gui"),
        default="all",
        help="Which bundle(s) to build (default: all)",
    )
    parser.add_argument(
        "-o",
        "--output",
        type=Path,
        default=None,
        help="Explicit output path (only valid with --variant cli or gui)",
    )
    parser.add_argument(
        "--check-reproducible",
        action="store_true",
        help="Build each target twice and assert identical SHA-256 digests.",
    )
    args = parser.parse_args(argv)

    if args.output is not None and args.variant == "all":
        parser.error("--output requires --variant cli or --variant gui")

    targets: List[Tuple[str, Path]] = []
    if args.variant in ("all", "cli"):
        targets.append(("cli", args.output if args.output else (args.dist_dir / "xiaomi-dimming-linux")))
    if args.variant in ("all", "gui"):
        targets.append(("gui", args.output if args.output else (args.dist_dir / "xiaomi-dimming-linux-gui")))

    for variant, out_path in targets:
        sha1 = build_standalone(out_path, pkg_dir, variant=variant)
        if args.check_reproducible:
            sha2 = hashlib.sha256(build_zipapp_bytes(pkg_dir, variant=variant)).hexdigest()
            if sha1 != sha2:
                print(f"ERROR: Non-deterministic {variant} build: {sha1} != {sha2}", file=sys.stderr)
                return 1
        size = os.path.getsize(out_path)
        print(f"Built [{variant}] {out_path} ({size} bytes)")
        print(f"SHA-256 [{variant}]: {sha1}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
