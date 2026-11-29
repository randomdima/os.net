#!/usr/bin/env python3
"""Writes the UI engine's test images (4-apps/ui/tests/reference/pages): small PNGs in the colour types, bit depths and
interlacing the decoder handles, made here so their bytes are known. Run once; the files are committed."""
import os
import struct
import zlib
from pathlib import Path

OUT = os.path.join(str(next(p for p in Path(__file__).resolve().parents if (p / "global.json").exists())), "4-apps/ui/tests/reference/pages")


def chunk(kind, body):
    return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body))


def png(name, width, height, colour, depth, rows, palette=None, trns=None, interlace=0):
    """rows: one bytes object of packed samples per scanline (for Adam7, the passes' scanlines in order); filter 0 or Sub."""
    raw = b""
    for i, row in enumerate(rows):
        step = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}[colour] * depth // 8 or 1
        if i % 2 and depth >= 8:            # Sub on odd rows: the decoder's filters are exercised too
            raw += b"\x01" + bytes((row[j] - (row[j - step] if j >= step else 0)) & 255 for j in range(len(row)))
        else:
            raw += b"\x00" + row
    data = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, depth, colour, 0, 0, interlace))
    if palette:
        data += chunk(b"PLTE", palette)
    if trns:
        data += chunk(b"tRNS", trns)
    data += chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b"")
    with open(os.path.join(OUT, name), "wb") as f:
        f.write(data)


def main():
    os.makedirs(OUT, exist_ok=True)
    # A 64x32 RGB gradient.
    png("gradient.png", 64, 32, 2, 8, [bytes(v for x in range(64) for v in (x * 4, y * 8, 255 - x * 4)) for y in range(32)])
    # A 32x32 RGBA disc with a soft edge.
    rows = []
    for y in range(32):
        row = b""
        for x in range(32):
            d = ((x - 15.5) ** 2 + (y - 15.5) ** 2) ** 0.5
            alpha = max(0, min(255, int((14 - d) * 128 + 128)))
            row += bytes((0x2E, 0x6D, 0xA4, alpha))
        rows.append(row)
    png("disc.png", 32, 32, 6, 8, rows)
    # A 16x16 four-bit palette checker; index 3 transparent through tRNS.
    palette = bytes([0xE0, 0x3C, 0x31, 0xF2, 0xA9, 0x00, 0x2E, 0x8B, 0x57, 0, 0, 0])
    rows = []
    for y in range(16):
        indices = [((x // 4 + y // 4) % 3) if (x + y) % 7 else 3 for x in range(16)]
        rows.append(bytes(indices[i] << 4 | indices[i + 1] for i in range(0, 16, 2)))
    png("palette.png", 16, 16, 3, 4, rows, palette=palette, trns=bytes([255, 255, 255, 0]))
    # A 24x24 Adam7-interlaced RGB pattern.
    pixel = lambda x, y: bytes(((x * 10) & 255, (y * 10) & 255, ((x ^ y) * 16) & 255))
    rows = []
    for px, py, dx, dy in [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)]:
        for y in range(py, 24, dy):
            if px < 24:
                rows.append(b"".join(pixel(x, y) for x in range(px, 24, dx)))
    png("interlaced.png", 24, 24, 2, 8, rows, interlace=1)


if __name__ == "__main__":
    main()
