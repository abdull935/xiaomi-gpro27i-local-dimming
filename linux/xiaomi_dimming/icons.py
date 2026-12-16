"""Pure Python stdlib 64x64 RGBA PNG tray icon generator (zero Pillow/Cairo dependencies).

Generates 4 crisp circular icons matching the Windows tray app's visual language:
  - on    : Amber sunburst (Local Dimming ON: High / Medium / Low)
  - off   : Gray slashed circle (Local Dimming OFF)
  - busy  : Blue sunburst (Communicating with monitor)
  - error : Red alert badge (Error / safety abort)
"""

from __future__ import annotations

import math
import struct
import zlib
from pathlib import Path
from typing import Dict, Tuple

from .backend import get_runtime_dir

ICON_SIZE = 64

ICON_NAMES: Dict[str, str] = {
    "on": "xiaomi-dimming-on",
    "off": "xiaomi-dimming-off",
    "busy": "xiaomi-dimming-busy",
    "error": "xiaomi-dimming-error",
}


def _png_chunk(chunk_type: bytes, data: bytes) -> bytes:
    crc = zlib.crc32(chunk_type + data) & 0xFFFFFFFF
    return struct.pack(">I", len(data)) + chunk_type + data + struct.pack(">I", crc)


def encode_rgba_png(width: int, height: int, rgba: bytearray) -> bytes:
    """Encodes raw RGBA bytes into a deterministic PNG byte stream."""
    raw_rows = bytearray()
    stride = width * 4
    for y in range(height):
        raw_rows.append(0)  # Filter type 0 (None)
        start = y * stride
        raw_rows.extend(rgba[start : start + stride])

    ihdr = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)  # 8-bit RGBA
    idat = zlib.compress(bytes(raw_rows), level=9)
    return (
        b"\x89PNG\r\n\x1a\n"
        + _png_chunk(b"IHDR", ihdr)
        + _png_chunk(b"IDAT", idat)
        + _png_chunk(b"IEND", b"")
    )


def _blend_pixel(buf: bytearray, width: int, x: int, y: int, r: int, g: int, b: int, alpha: float) -> None:
    if alpha <= 0.0:
        return
    if alpha > 1.0:
        alpha = 1.0
    idx = (y * width + x) * 4
    dr, dg, db, da = buf[idx], buf[idx + 1], buf[idx + 2], buf[idx + 3] / 255.0
    out_a = alpha + da * (1.0 - alpha)
    if out_a <= 0.0:
        return
    out_r = (r * alpha + dr * da * (1.0 - alpha)) / out_a
    out_g = (g * alpha + dg * da * (1.0 - alpha)) / out_a
    out_b = (b * alpha + db * da * (1.0 - alpha)) / out_a
    buf[idx] = max(0, min(255, int(round(out_r))))
    buf[idx + 1] = max(0, min(255, int(round(out_g))))
    buf[idx + 2] = max(0, min(255, int(round(out_b))))
    buf[idx + 3] = max(0, min(255, int(round(out_a * 255.0))))


def _smoothstep(edge0: float, edge1: float, x: float) -> float:
    if edge0 == edge1:
        return 1.0 if x >= edge1 else 0.0
    t = max(0.0, min(1.0, (x - edge0) / (edge1 - edge0)))
    return t * t * (3.0 - 2.0 * t)


def _dist_segment(px: float, py: float, ax: float, ay: float, bx: float, by: float) -> float:
    vx, vy = bx - ax, by - ay
    wx, wy = px - ax, py - ay
    c1 = vx * wx + vy * wy
    if c1 <= 0.0:
        return math.hypot(px - ax, py - ay)
    c2 = vx * vx + vy * vy
    if c2 <= c1:
        return math.hypot(px - bx, py - by)
    t = c1 / c2
    return math.hypot(px - (ax + t * vx), py - (ay + t * vy))


def _render_sunburst(
    bg_rgb: Tuple[int, int, int],
    ring_rgb: Tuple[int, int, int],
    fg_rgb: Tuple[int, int, int],
    size: int = ICON_SIZE,
) -> bytes:
    buf = bytearray(size * size * 4)
    cx = (size - 1) / 2.0
    cy = (size - 1) / 2.0
    outer_r = size * 0.455
    ring_w = size * 0.055
    core_r = size * 0.145
    ray_inner = size * 0.215
    ray_outer = size * 0.345
    ray_half_w = size * 0.036

    rays = []
    for k in range(8):
        ang = k * (math.pi / 4.0)
        ca, sa = math.cos(ang), math.sin(ang)
        rays.append((cx + ray_inner * ca, cy + ray_inner * sa, cx + ray_outer * ca, cy + ray_outer * sa))

    for y in range(size):
        for x in range(size):
            d = math.hypot(x - cx, y - cy)
            # Circular dark badge background
            a_bg = 1.0 - _smoothstep(outer_r - 1.2, outer_r + 0.4, d)
            if a_bg > 0.0:
                _blend_pixel(buf, size, x, y, *bg_rgb, a_bg)
            # Crisp colored border ring
            ring_d = abs(d - (outer_r - ring_w * 0.6))
            a_ring = 1.0 - _smoothstep(ring_w * 0.55 - 0.8, ring_w * 0.55 + 0.8, ring_d)
            if a_ring > 0.0:
                _blend_pixel(buf, size, x, y, *ring_rgb, a_ring)
            # Sunburst core
            a_core = 1.0 - _smoothstep(core_r - 1.0, core_r + 0.6, d)
            if a_core > 0.0:
                _blend_pixel(buf, size, x, y, *fg_rgb, a_core)
            # 8 radial rays
            best_ray = 999.0
            for ax, ay, bx, by in rays:
                rd = _dist_segment(x, y, ax, ay, bx, by)
                if rd < best_ray:
                    best_ray = rd
            a_ray = 1.0 - _smoothstep(ray_half_w - 0.8, ray_half_w + 0.8, best_ray)
            if a_ray > 0.0:
                _blend_pixel(buf, size, x, y, *fg_rgb, a_ray)

    return encode_rgba_png(size, size, buf)


def _render_off_icon(size: int = ICON_SIZE) -> bytes:
    buf = bytearray(size * size * 4)
    cx = (size - 1) / 2.0
    cy = (size - 1) / 2.0
    outer_r = size * 0.455
    ring_r = size * 0.30
    stroke_w = size * 0.048

    # Diagonal slash endpoints across the inner circle
    s_off = ring_r * 0.72
    sx0, sy0 = cx - s_off, cy - s_off
    sx1, sy1 = cx + s_off, cy + s_off

    bg_rgb = (44, 48, 56)
    border_rgb = (130, 138, 150)
    fg_rgb = (195, 202, 212)

    for y in range(size):
        for x in range(size):
            d = math.hypot(x - cx, y - cy)
            a_bg = 1.0 - _smoothstep(outer_r - 1.2, outer_r + 0.4, d)
            if a_bg > 0.0:
                _blend_pixel(buf, size, x, y, *bg_rgb, a_bg)
            b_d = abs(d - (outer_r - size * 0.032))
            a_b = 1.0 - _smoothstep(1.2, 2.6, b_d)
            if a_b > 0.0:
                _blend_pixel(buf, size, x, y, *border_rgb, a_b * 0.85)
            # Inner slashed circle ring
            r_d = abs(d - ring_r)
            a_r = 1.0 - _smoothstep(stroke_w - 0.8, stroke_w + 0.8, r_d)
            if a_r > 0.0:
                _blend_pixel(buf, size, x, y, *fg_rgb, a_r)
            # Diagonal slash
            sd = _dist_segment(x, y, sx0, sy0, sx1, sy1)
            a_s = 1.0 - _smoothstep(stroke_w - 0.8, stroke_w + 0.8, sd)
            if a_s > 0.0:
                _blend_pixel(buf, size, x, y, *fg_rgb, a_s)

    return encode_rgba_png(size, size, buf)


def _render_error_icon(size: int = ICON_SIZE) -> bytes:
    buf = bytearray(size * size * 4)
    cx = (size - 1) / 2.0
    cy = (size - 1) / 2.0
    outer_r = size * 0.455

    bg_rgb = (196, 38, 48)
    ring_rgb = (242, 92, 102)
    fg_rgb = (255, 255, 255)

    bar_top = cy - size * 0.21
    bar_bot = cy + size * 0.06
    dot_y = cy + size * 0.20
    half_w = size * 0.055

    for y in range(size):
        for x in range(size):
            d = math.hypot(x - cx, y - cy)
            a_bg = 1.0 - _smoothstep(outer_r - 1.2, outer_r + 0.4, d)
            if a_bg > 0.0:
                _blend_pixel(buf, size, x, y, *bg_rgb, a_bg)
            b_d = abs(d - (outer_r - size * 0.032))
            a_b = 1.0 - _smoothstep(1.2, 2.6, b_d)
            if a_b > 0.0:
                _blend_pixel(buf, size, x, y, *ring_rgb, a_b)
            # Exclamation vertical bar
            bd = _dist_segment(x, y, cx, bar_top, cx, bar_bot)
            a_bar = 1.0 - _smoothstep(half_w - 0.8, half_w + 0.8, bd)
            if a_bar > 0.0:
                _blend_pixel(buf, size, x, y, *fg_rgb, a_bar)
            # Exclamation dot
            dd = math.hypot(x - cx, y - dot_y)
            a_dot = 1.0 - _smoothstep(half_w - 0.5, half_w + 0.9, dd)
            if a_dot > 0.0:
                _blend_pixel(buf, size, x, y, *fg_rgb, a_dot)

    return encode_rgba_png(size, size, buf)


def generate_icon_pngs(size: int = ICON_SIZE) -> Dict[str, bytes]:
    return {
        "on": _render_sunburst((38, 30, 18), (245, 166, 35), (255, 196, 61), size=size),
        "off": _render_off_icon(size=size),
        "busy": _render_sunburst((20, 34, 52), (56, 152, 255), (105, 188, 255), size=size),
        "error": _render_error_icon(size=size),
    }


def ensure_icon_theme_dir(icon_dir: Path | None = None) -> Tuple[Path, Dict[str, Path]]:
    """Writes the 4 tray PNG icons into `$XDG_RUNTIME_DIR/xiaomi-dimming/icons/`.

    Skips rasterization when all 4 PNGs are already cached on disk (saves startup RAM & CPU).
    """
    target_dir = icon_dir if icon_dir is not None else (get_runtime_dir() / "icons")
    target_dir.mkdir(parents=True, exist_ok=True)
    paths: Dict[str, Path] = {kind: target_dir / f"{name}.png" for kind, name in ICON_NAMES.items()}
    if all(p.is_file() and p.stat().st_size > 64 for p in paths.values()):
        return (target_dir, paths)

    pngs = generate_icon_pngs()
    for kind, data in pngs.items():
        path = paths[kind]
        if not path.is_file() or path.stat().st_size != len(data):
            path.write_bytes(data)
    return (target_dir, paths)
