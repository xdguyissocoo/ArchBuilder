#!/usr/bin/env python3
"""Generate assets/app.ico (classic 32-bpp BMP/DIB entries) with no third-party deps."""
import math
import os
import struct

SIZES = (16, 24, 32, 48, 64, 128, 256)


def pixel(size, x, y):
    cx = cy = (size - 1) / 2.0
    dx, dy = x - cx, y - cy
    r = size * 0.46
    q = size * 0.10
    hx = max(abs(dx) - (r - q), 0.0)
    hy = max(abs(dy) - (r - q), 0.0)
    inside_badge = (max(abs(dx), abs(dy)) <= r) and (hx * hx + hy * hy <= q * q)
    if not inside_badge:
        return (0, 0, 0, 0)
    t = (dx + dy + 2 * r) / (4 * r)
    bg = (int(18 + 8 * t), int(168 - 70 * t), int(160 - 22 * t), 255)
    u, v = dx / r, dy / r
    stroke = max(0.075, 1.6 / size)
    leg = abs(abs(u + 0.04) - (0.42 - (v + 0.52) * 0.36))
    is_arch = (-0.56 <= v <= 0.50) and leg < stroke
    is_bar = (-0.08 <= v <= -0.08 + stroke * 1.2) and abs(u + 0.04) < 0.34
    if is_arch or is_bar:
        return (238, 248, 250, 255)
    dist = math.sqrt(dx * dx + dy * dy)
    if dist > r - max(1.0, size * 0.025):
        return (12, 24, 34, 255)
    return bg


def make_dib(size):
    # BITMAPINFOHEADER (height = 2 * size: XOR bitmap + AND mask)
    mask_stride = ((size + 31) // 32) * 4
    header = struct.pack("<IiiHHIIiiII", 40, size, size * 2, 1, 32, 0,
                         size * size * 4 + size * mask_stride, 0, 0, 0, 0)
    xor = bytearray()
    for y in range(size - 1, -1, -1):  # bottom-up
        for x in range(size):
            b, g, r, a = pixel(size, x, y)
            xor += bytes((b, g, r, a))
    and_mask = bytes(mask_stride * size)
    return header + bytes(xor) + and_mask


def main():
    out = os.path.join(os.path.dirname(os.path.abspath(__file__)), "app.ico")
    images = [make_dib(s) for s in SIZES]
    header = struct.pack("<HHH", 0, 1, len(images))
    offset = 6 + 16 * len(images)
    entries = []
    for size, data in zip(SIZES, images):
        w = 0 if size == 256 else size
        entries.append(struct.pack("<BBBBHHII", w, w, 0, 0, 1, 32, len(data), offset))
        offset += len(data)
    with open(out, "wb") as f:
        f.write(header)
        for entry in entries:
            f.write(entry)
        for data in images:
            f.write(data)
    print("wrote %s (%d bytes)" % (out, os.path.getsize(out)))


if __name__ == "__main__":
    main()
