#!/usr/bin/env python3
# The UI engine's text references (UI-Engine-Plan.md §9, U1.4), made on the host with the libraries it has: HarfBuzz for
# font metrics, glyph outlines and shaping. Called through ctypes; nothing of them is linked into os.net.
#
#   tools/text_reference.py fonts   write tests/ui-reference/text/FONT.json for each vendored font: metrics, and for the
#                                   characters below their glyph, advance, extents and outline (font units)

import ctypes
import json
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FONTS = os.path.join(ROOT, "third_party", "fonts", "liberation")
OUT = os.path.join(ROOT, "tests", "ui-reference", "text")

# ASCII, Latin-1 (accented letters are composite glyphs in these fonts), and the punctuation UI text uses.
CHARACTERS = list(range(0x20, 0x7F)) + list(range(0xA0, 0x100)) + [
    0x2013, 0x2014, 0x2018, 0x2019, 0x201C, 0x201D, 0x2022, 0x2026, 0x20AC, 0x2122, 0x2190, 0x2192, 0x0152, 0x0153, 0x0131]

hb = ctypes.CDLL("libharfbuzz.so.0")
c_void_p, c_uint, c_int, c_float = ctypes.c_void_p, ctypes.c_uint, ctypes.c_int, ctypes.c_float


class Extents(ctypes.Structure):
    _fields_ = [("x_bearing", ctypes.c_int32), ("y_bearing", ctypes.c_int32), ("width", ctypes.c_int32), ("height", ctypes.c_int32)]


class FontExtents(ctypes.Structure):
    _fields_ = [("ascender", ctypes.c_int32), ("descender", ctypes.c_int32), ("line_gap", ctypes.c_int32)] + [(f"r{i}", ctypes.c_int32) for i in range(9)]


def declare():
    hb.hb_version_string.restype = ctypes.c_char_p
    hb.hb_blob_create_from_file.restype = c_void_p
    hb.hb_blob_create_from_file.argtypes = [ctypes.c_char_p]
    hb.hb_face_create.restype = c_void_p
    hb.hb_face_create.argtypes = [c_void_p, c_uint]
    hb.hb_face_get_upem.restype = c_uint
    hb.hb_face_get_upem.argtypes = [c_void_p]
    hb.hb_face_get_glyph_count.restype = c_uint
    hb.hb_face_get_glyph_count.argtypes = [c_void_p]
    hb.hb_font_create.restype = c_void_p
    hb.hb_font_create.argtypes = [c_void_p]
    hb.hb_font_get_nominal_glyph.restype = c_int
    hb.hb_font_get_nominal_glyph.argtypes = [c_void_p, c_uint, ctypes.POINTER(c_uint)]
    hb.hb_font_get_glyph_h_advance.restype = ctypes.c_int32
    hb.hb_font_get_glyph_h_advance.argtypes = [c_void_p, c_uint]
    hb.hb_font_get_glyph_extents.restype = c_int
    hb.hb_font_get_glyph_extents.argtypes = [c_void_p, c_uint, ctypes.POINTER(Extents)]
    hb.hb_font_get_h_extents.restype = c_int
    hb.hb_font_get_h_extents.argtypes = [c_void_p, ctypes.POINTER(FontExtents)]
    hb.hb_draw_funcs_create.restype = c_void_p
    hb.hb_font_draw_glyph.argtypes = [c_void_p, c_uint, c_void_p, c_void_p]
    for name in ("move_to", "line_to", "quadratic_to", "cubic_to", "close_path"):
        getattr(hb, f"hb_draw_funcs_set_{name}_func").argtypes = [c_void_p, c_void_p, c_void_p, c_void_p]


# void f(hb_draw_funcs_t*, void* draw_data, hb_draw_state_t*, float..., void* user_data)
POINT = ctypes.CFUNCTYPE(None, c_void_p, c_void_p, c_void_p, c_float, c_float, c_void_p)
QUAD = ctypes.CFUNCTYPE(None, c_void_p, c_void_p, c_void_p, c_float, c_float, c_float, c_float, c_void_p)
CUBIC = ctypes.CFUNCTYPE(None, c_void_p, c_void_p, c_void_p, c_float, c_float, c_float, c_float, c_float, c_float, c_void_p)
CLOSE = ctypes.CFUNCTYPE(None, c_void_p, c_void_p, c_void_p, c_void_p)


def outline_drawer():
    """Draw funcs that append HarfBuzz's drawing of a glyph to `ops`: ["M", x, y], ["L", x, y], ["Q", cx, cy, x, y], ["Z"]."""
    ops = []
    callbacks = [
        POINT(lambda f, d, s, x, y, u: ops.append(["M", round(x), round(y)])),
        POINT(lambda f, d, s, x, y, u: ops.append(["L", round(x), round(y)])),
        QUAD(lambda f, d, s, cx, cy, x, y, u: ops.append(["Q", round(cx), round(cy), round(x), round(y)])),
        CUBIC(lambda f, d, s, a, b, c, e, x, y, u: ops.append(["C", round(a), round(b), round(c), round(e), round(x), round(y)])),
        CLOSE(lambda f, d, s, u: ops.append(["Z"])),
    ]
    funcs = hb.hb_draw_funcs_create()
    for name, callback in zip(("move_to", "line_to", "quadratic_to", "cubic_to", "close_path"), callbacks):
        getattr(hb, f"hb_draw_funcs_set_{name}_func")(funcs, ctypes.cast(callback, c_void_p), None, None)
    return funcs, ops, callbacks


def font_reference(path):
    blob = hb.hb_blob_create_from_file(path.encode())
    face = hb.hb_face_create(blob, 0)
    font = hb.hb_font_create(face)                  # scale defaults to the upem: values are font units
    extents = FontExtents()
    hb.hb_font_get_h_extents(font, ctypes.byref(extents))
    funcs, ops, keep = outline_drawer()
    glyphs = []
    for code in CHARACTERS:
        glyph = c_uint(0)
        if not hb.hb_font_get_nominal_glyph(font, code, ctypes.byref(glyph)):
            glyphs.append({"char": code, "glyph": 0})
            continue
        box = Extents()
        hb.hb_font_get_glyph_extents(font, glyph.value, ctypes.byref(box))
        ops.clear()
        hb.hb_font_draw_glyph(font, glyph.value, funcs, None)
        glyphs.append({"char": code, "glyph": glyph.value, "advance": hb.hb_font_get_glyph_h_advance(font, glyph.value),
                       "extents": [box.x_bearing, box.y_bearing, box.width, box.height], "outline": [list(op) for op in ops]})
    return {"font": os.path.basename(path), "harfbuzz": hb.hb_version_string().decode(), "upem": hb.hb_face_get_upem(face),
            "glyph_count": hb.hb_face_get_glyph_count(face),
            "h_extents": [extents.ascender, extents.descender, extents.line_gap], "glyphs": glyphs}


def main():
    if sys.argv[1:] != ["fonts"]:
        print(__doc__ or "usage: tools/text_reference.py fonts")
        return 2
    declare()
    os.makedirs(OUT, exist_ok=True)
    for path in sorted(os.path.join(FONTS, f) for f in os.listdir(FONTS) if f.endswith(".ttf")):
        reference = font_reference(path)
        out = os.path.join(OUT, os.path.splitext(reference["font"])[0] + ".json")
        with open(out, "w") as f:
            head = {k: v for k, v in reference.items() if k != "glyphs"}
            f.write(json.dumps(head)[:-1] + ', "glyphs": [\n')
            f.write(",\n".join("  " + json.dumps(g, separators=(",", ":")) for g in reference["glyphs"]))
            f.write("\n]}\n")
        print(f"text-reference: {os.path.relpath(out, ROOT)}: {len(reference['glyphs'])} characters, upem {reference['upem']}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
