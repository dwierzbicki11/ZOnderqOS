#!/usr/bin/env python3
"""
Pre-bakes licensed Noto Sans (SIL Open Font License 1.1) into a compact,
zero-allocation multi-size grayscale anti-aliased binary atlas for ZonderqOS GUI 2.0.

Binary format (little-endian, magic "ZQFA"):
  Header (16 bytes):
    4B magic = b"ZQFA"
    u16 version = 1
    u16 size_count = 4  (Small=11px, Body=13px, Subheading=16px, Heading=21px)
    u16 glyph_count = N (ASCII 32..126 + Polish diacritics + UI symbols)
    u16 reserved = 0
    u32 total_bytes
  Codepoint table (glyph_count * 2 bytes):
    u16 utf16_codepoint[glyph_count]
  For each size (size_count entries):
    SizeHeader (12 bytes):
      u16 pixel_size
      u16 line_height
      u16 ascent
      u16 reserved
      u32 glyph_table_offset
    GlyphMetric (12 bytes * glyph_count):
      i8  bearing_x
      i8  bearing_y
      u8  width
      u8  height
      u8  advance
      u8  reserved
      u16 reserved2
      u32 pixel_data_offset  (absolute byte offset in file; 4-bit nibbles 0..7 packed 2 pixels/byte)
"""
import os
import struct
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parent.parent
OUT_BIN = ROOT / "source/GUI/Assets/NotoSansAtlas.bin"

FONT_REGULAR = "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf"
FONT_SEMIBOLD = "/usr/share/fonts/truetype/noto/NotoSans-SemiBold.ttf"
FONT_BOLD = "/usr/share/fonts/truetype/noto/NotoSans-Bold.ttf"

if not os.path.exists(FONT_SEMIBOLD):
    FONT_SEMIBOLD = FONT_BOLD

# 4 ergonomic modern OS sizes: Small (11px), Body (13px), Subheading (16px), Heading (21px)
SIZE_SPECS = [
    (11, FONT_REGULAR, 14),
    (13, FONT_REGULAR, 17),
    (16, FONT_SEMIBOLD, 21),
    (21, FONT_BOLD, 27),
]

# Printable ASCII 32..126 + full Polish diacritics + clean UI symbols
CHARS = (
    [chr(c) for c in range(32, 127)]
    + list("ąćęłńóśźżĄĆĘŁŃÓŚŹŻ")
    + list("°•–—×→▲▼")
)


def rasterize_glyph(font: ImageFont.FreeTypeFont, ch: str, ascent: int, line_h: int):
    adv = max(1, int(round(font.getlength(ch))))
    if ch == " ":
        return 0, 0, 0, 0, adv, b""

    # Render onto a generous grayscale scratch buffer so diacritics and descenders never clip
    pad_x = 6
    pad_y = 6
    canvas_w = max(adv + pad_x * 2 + 12, 32)
    canvas_h = max(line_h + pad_y * 2 + 12, 40)
    img = Image.new("L", (canvas_w, canvas_h), 0)
    draw = ImageDraw.Draw(img)
    draw.text((pad_x, pad_y), ch, fill=255, font=font)

    bbox = img.getbbox()
    if bbox is None:
        return 0, 0, 0, 0, adv, b""

    x0, y0, x1, y1 = bbox
    gw = x1 - x0
    gh = y1 - y0
    bx = max(-120, min(120, x0 - pad_x))
    by = max(-120, min(120, y0 - pad_y))

    crop = img.crop(bbox)
    raw = list(crop.getdata())

    # Quantize 0..255 alpha into 8 crisp grayscale AA levels (0..7), packed 2 pixels per byte
    packed = bytearray((len(raw) + 1) // 2)
    for idx, val in enumerate(raw):
        # Slight gamma lift for crispness on linear RGB software framebuffers
        if val < 18:
            lvl = 0
        else:
            lvl = min(7, (val * 7 + 127) // 255)
        if (idx & 1) == 0:
            packed[idx >> 1] = lvl << 4
        else:
            packed[idx >> 1] |= lvl

    return bx, by, gw, gh, min(255, adv), bytes(packed)


def main():
    assert os.path.exists(FONT_REGULAR), f"Missing font {FONT_REGULAR}"
    OUT_BIN.parent.mkdir(parents=True, exist_ok=True)

    glyph_count = len(CHARS)
    size_count = len(SIZE_SPECS)

    # First pass: rasterize all sizes
    baked_sizes = []
    for px_size, font_path, line_h in SIZE_SPECS:
        font = ImageFont.truetype(font_path, px_size)
        ascent, descent = font.getmetrics()
        glyphs = []
        for ch in CHARS:
            glyphs.append(rasterize_glyph(font, ch, ascent, line_h))
        baked_sizes.append((px_size, line_h, ascent, glyphs))

    # Layout calculation
    header_size = 16
    cp_table_size = glyph_count * 2
    size_headers_size = size_count * 12
    metrics_per_size = glyph_count * 12
    pixel_data_start = header_size + cp_table_size + size_headers_size + size_count * metrics_per_size

    pixel_blob = bytearray()
    size_headers = bytearray()
    metrics_blob = bytearray()

    for s_idx, (px_size, line_h, ascent, glyphs) in enumerate(baked_sizes):
        glyph_table_offset = header_size + cp_table_size + size_headers_size + s_idx * metrics_per_size
        size_headers.extend(struct.pack("<HHHHI", px_size, line_h, ascent, 0, glyph_table_offset))
        for bx, by, gw, gh, adv, packed in glyphs:
            pix_off = pixel_data_start + len(pixel_blob) if len(packed) > 0 else 0
            pixel_blob.extend(packed)
            metrics_blob.extend(struct.pack("<bbBBBBHI", bx, by, gw, gh, adv, 0, 0, pix_off))

    total_bytes = pixel_data_start + len(pixel_blob)
    header = struct.pack("<4sHHHHI", b"ZQFA", 1, size_count, glyph_count, 0, total_bytes)
    cp_table = struct.pack(f"<{glyph_count}H", *[ord(c) for c in CHARS])

    out = header + cp_table + size_headers + metrics_blob + pixel_blob
    assert len(out) == total_bytes
    OUT_BIN.write_bytes(out)
    print(f"[FONT-ATLAS] Generated {OUT_BIN} ({len(out):,} bytes, {size_count} sizes x {glyph_count} glyphs)")
    for px_size, line_h, ascent, glyphs in baked_sizes:
        sample_w = sum(g[4] for g in glyphs[:10])
        print(f"  - Noto Sans {px_size}px: line_h={line_h}, ascent={ascent}, sample10_adv={sample_w}px")


if __name__ == "__main__":
    main()
