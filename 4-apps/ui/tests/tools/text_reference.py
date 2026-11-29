#!/usr/bin/env python3
# The UI engine's text references (UI-Engine-Plan.md §9, U1.4), made on the host with the libraries it has: HarfBuzz for
# font metrics, glyph outlines and shaping. Called through ctypes; nothing of them is linked into os.net.
#
#   4-apps/ui/tests/tools/text_reference.py fonts     write 4-apps/ui/tests/reference/text/FONT.json for each vendored font: metrics, and for the
#                                     characters below their glyph, advance, extents and outline (font units)
#   4-apps/ui/tests/tools/text_reference.py shaping   write 4-apps/ui/tests/reference/text/shaping.json: HarfBuzz's shaping (default features, Latin,
#                                     left to right) of every text of the reference pages and of kerning probes, in each font
#   4-apps/ui/tests/tools/text_reference.py masks     write 4-apps/ui/tests/reference/text/masks.json: FreeType's unhinted grayscale masks (its
#                                     smooth rasteriser, as Skia uses it) of some glyphs at a few sizes, at whole-pixel origins
#   4-apps/ui/tests/tools/text_reference.py breaks    write 4-apps/ui/tests/reference/text/breaks.json: ICU's line-break opportunities (UAX #14, as
#                                     Chromium breaks lines) in the reference pages' texts, every pair of classes, and probes

import ctypes
import json
import os
import sys
from pathlib import Path

ROOT = str(next(p for p in Path(__file__).resolve().parents if (p / "global.json").exists()))
FONTS = os.path.join(ROOT, "4-apps/ui/engine/fonts")
OUT = os.path.join(ROOT, "4-apps/ui/tests/reference/text")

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


class GlyphInfo(ctypes.Structure):
    _fields_ = [("codepoint", c_uint), ("mask", c_uint), ("cluster", c_uint), ("var1", c_uint), ("var2", c_uint)]


class GlyphPosition(ctypes.Structure):
    _fields_ = [("x_advance", ctypes.c_int32), ("y_advance", ctypes.c_int32), ("x_offset", ctypes.c_int32), ("y_offset", ctypes.c_int32), ("var", c_uint)]


PROBES = ["AVA To Wa Ty Yo LT P. r, f) ff fi fl ffi", "Kerning pairs: AVA, To, Wa, Ty; Av Aw Ay F. L' T- V; W: Y,",
          "\u00e9t\u00e9 na\u00efve \u00c5ngstr\u00f6m \u2014 \u201cquoted\u201d \u2026 \u20ac9.99", "0123456789 +-*/=<> ()[]{}"]


def page_texts():
    texts = []
    reference = os.path.join(ROOT, "4-apps/ui/tests/reference/expected")
    for name in sorted(os.listdir(reference)):
        if name.endswith(".json") and not name.endswith(".style.json") and name != "references.json":
            with open(os.path.join(reference, name)) as f:
                texts += [n["text"] for n in json.load(f)["nodes"] if "text" in n]
    return list(dict.fromkeys(t for t in texts))


def shaping():
    hb.hb_buffer_create.restype = c_void_p
    hb.hb_buffer_add_utf16.argtypes = [c_void_p, ctypes.c_void_p, c_int, c_uint, c_int]
    hb.hb_buffer_guess_segment_properties.argtypes = [c_void_p]
    hb.hb_buffer_destroy.argtypes = [c_void_p]
    hb.hb_shape.argtypes = [c_void_p, c_void_p, c_void_p, c_uint]
    hb.hb_buffer_get_glyph_infos.restype = ctypes.POINTER(GlyphInfo)
    hb.hb_buffer_get_glyph_infos.argtypes = [c_void_p, ctypes.POINTER(c_uint)]
    hb.hb_buffer_get_glyph_positions.restype = ctypes.POINTER(GlyphPosition)
    hb.hb_buffer_get_glyph_positions.argtypes = [c_void_p, ctypes.POINTER(c_uint)]
    texts = [json.loads('"' + p + '"') for p in PROBES] + page_texts()
    result = {"harfbuzz": hb.hb_version_string().decode(), "texts": texts, "fonts": {}}
    for path in sorted(os.path.join(FONTS, f) for f in os.listdir(FONTS) if f.endswith(".ttf")):
        font = hb.hb_font_create(hb.hb_face_create(hb.hb_blob_create_from_file(path.encode()), 0))
        runs = []
        for text in texts:
            units = text.encode("utf-16-le")
            buffer = hb.hb_buffer_create()
            hb.hb_buffer_add_utf16(buffer, units, len(units) // 2, 0, len(units) // 2)
            hb.hb_buffer_guess_segment_properties(buffer)
            hb.hb_shape(font, buffer, None, 0)
            count = c_uint()
            infos = hb.hb_buffer_get_glyph_infos(buffer, ctypes.byref(count))
            positions = hb.hb_buffer_get_glyph_positions(buffer, ctypes.byref(count))
            runs.append([[infos[i].codepoint, infos[i].cluster, positions[i].x_advance, positions[i].x_offset, positions[i].y_offset] for i in range(count.value)])
            hb.hb_buffer_destroy(buffer)
        result["fonts"][os.path.basename(path)] = runs
    out = os.path.join(OUT, "shaping.json")
    with open(out, "w") as f:
        f.write('{"harfbuzz": ' + json.dumps(result["harfbuzz"]) + ',\n "texts": [\n')
        f.write(",\n".join("  " + json.dumps(t, ensure_ascii=False) for t in texts))
        f.write('\n ],\n "fonts": {\n')
        f.write(",\n".join(f'  {json.dumps(name)}: [\n' + ",\n".join("   " + json.dumps(run, separators=(",", ":")) for run in runs) + "\n  ]"
                            for name, runs in result["fonts"].items()))
        f.write("\n }\n}\n")
    print(f"text-reference: {os.path.relpath(out, ROOT)}: {len(texts)} texts in {len(result['fonts'])} fonts")


BREAK_PROBES = ["e.g. well-formed, ready-made words", "$(12.50)% 1,000.00 -5 +3 10\u00a0km", "\u201cquoted\u201d \u00abguillemets\u00bb (paren) [sq]",
                "a/b c:d e;f g!h i?j", "x\u2014y x \u2014 y x\u2013y", "http://example.com/a-b_c?d=e", "\u4e2d\u6587\u6f22\u5b57 \u3001\u3002",
                "\u0e20\u0e32\u0e29\u0e32\u0e44\u0e17\u0e22", "\U0001F600\U0001F44D\U0001F3FD \U0001F1EB\U0001F1F7\U0001F1EB\U0001F1F7",
                "a\u200bb a\u2060b a\u00adb", "1.5em 3-4 #5 @6 ~7", "'single' \"double\" it's"]


def breaks():
    import glob
    import re
    library = sorted(glob.glob("/usr/lib64/libicuuc.so.[0-9]*"))[0]
    version = re.search(r"\.so\.(\d+)", library).group(1)
    icu = ctypes.CDLL(library)
    def f(name, restype, argtypes):
        fn = getattr(icu, f"{name}_{version}")
        fn.restype, fn.argtypes = restype, argtypes
        return fn
    status = ctypes.c_int(0)
    ubrk_open = f("ubrk_open", c_void_p, [c_int, ctypes.c_char_p, c_void_p, ctypes.c_int32, ctypes.POINTER(c_int)])
    ubrk_next = f("ubrk_next", ctypes.c_int32, [c_void_p])
    ubrk_close = f("ubrk_close", None, [c_void_p])
    prop = f("u_getIntPropertyValue", ctypes.c_int32, [ctypes.c_int32, c_int])
    category = f("u_charType", ctypes.c_int8, [ctypes.c_int32])

    # One assigned representative of each class, preferring the BMP and letters over marks.
    representatives = {}
    for code in range(0x20, 0x30000):
        if category(code) == 0 or 0xD800 <= code <= 0xDFFF:         # unassigned, or a surrogate (no character to put in a string)
            continue
        representatives.setdefault(prop(code, 0x1008), code)
    texts = list(BREAK_PROBES) + page_texts()
    reps = [chr(c) for _, c in sorted(representatives.items())]
    for a in reps:
        for b in reps:
            for gap in ("", " ", "  "):
                texts.append(a + gap + b)

    result = []
    for text in texts:
        units = text.encode("utf-16-le")
        iterator = ubrk_open(2, b"en", units, len(units) // 2, ctypes.byref(status))     # UBRK_LINE
        positions = []
        while (position := ubrk_next(iterator)) != -1:
            positions.append(position)
        ubrk_close(iterator)
        result.append([text, positions[:-1] if positions and positions[-1] == len(units) // 2 else positions])
    out = os.path.join(OUT, "breaks.json")
    with open(out, "w") as f:
        f.write('{"icu": ' + json.dumps(version) + ', "breaks": [\n')
        f.write(",\n".join(" " + json.dumps(r, ensure_ascii=True) for r in result))
        f.write("\n]}\n")
    print(f"text-reference: {os.path.relpath(out, ROOT)}: {len(result)} texts, ICU {version}")


class FtBitmap(ctypes.Structure):
    _fields_ = [("rows", c_uint), ("width", c_uint), ("pitch", c_int), ("buffer", ctypes.POINTER(ctypes.c_ubyte)),
                ("num_grays", ctypes.c_ushort), ("pixel_mode", ctypes.c_ubyte), ("palette_mode", ctypes.c_ubyte), ("palette", c_void_p)]


class FtGlyphSlot(ctypes.Structure):
    _fields_ = [("library", c_void_p), ("face", c_void_p), ("next", c_void_p), ("glyph_index", c_uint), ("generic", c_void_p * 2),
                ("metrics", ctypes.c_long * 8), ("linearHoriAdvance", ctypes.c_long), ("linearVertAdvance", ctypes.c_long),
                ("advance", ctypes.c_long * 2), ("format", c_uint), ("bitmap", FtBitmap), ("bitmap_left", c_int), ("bitmap_top", c_int)]


class FtFace(ctypes.Structure):
    _fields_ = [("num_faces", ctypes.c_long), ("face_index", ctypes.c_long), ("face_flags", ctypes.c_long), ("style_flags", ctypes.c_long),
                ("num_glyphs", ctypes.c_long), ("family_name", ctypes.c_char_p), ("style_name", ctypes.c_char_p), ("num_fixed_sizes", c_int),
                ("available_sizes", c_void_p), ("num_charmaps", c_int), ("charmaps", c_void_p), ("generic", c_void_p * 2),
                ("bbox", ctypes.c_long * 4), ("units_per_EM", ctypes.c_ushort), ("ascender", ctypes.c_short), ("descender", ctypes.c_short),
                ("height", ctypes.c_short), ("max_advance_width", ctypes.c_short), ("max_advance_height", ctypes.c_short),
                ("underline_position", ctypes.c_short), ("underline_thickness", ctypes.c_short), ("glyph", ctypes.POINTER(FtGlyphSlot))]


MASK_FONTS = ["LiberationSans-Regular.ttf", "LiberationSans-Bold.ttf", "LiberationMono-Regular.ttf"]
MASK_TEXT = "AaBgjQ@&%\u00e9\u2014"
MASK_SIZES = [12, 16, 24]


def masks():
    ft = ctypes.CDLL("libfreetype.so.6")
    ft.FT_Init_FreeType.argtypes = [ctypes.POINTER(c_void_p)]
    ft.FT_New_Face.argtypes = [c_void_p, ctypes.c_char_p, ctypes.c_long, ctypes.POINTER(ctypes.POINTER(FtFace))]
    ft.FT_Set_Pixel_Sizes.argtypes = [ctypes.POINTER(FtFace), c_uint, c_uint]
    ft.FT_Get_Char_Index.argtypes = [ctypes.POINTER(FtFace), ctypes.c_ulong]
    ft.FT_Get_Char_Index.restype = c_uint
    ft.FT_Load_Glyph.argtypes = [ctypes.POINTER(FtFace), c_uint, ctypes.c_int32]
    ft.FT_Render_Glyph.argtypes = [ctypes.POINTER(FtGlyphSlot), c_int]
    library = c_void_p()
    ft.FT_Init_FreeType(ctypes.byref(library))
    FT_LOAD_NO_HINTING, FT_RENDER_MODE_NORMAL = 1 << 1, 0
    result = {"fonts": {}}
    for name in MASK_FONTS:
        face = ctypes.POINTER(FtFace)()
        ft.FT_New_Face(library, os.path.join(FONTS, name).encode(), 0, ctypes.byref(face))
        entries = []
        for size in MASK_SIZES:
            ft.FT_Set_Pixel_Sizes(face, 0, size)
            for char in MASK_TEXT:
                glyph = ft.FT_Get_Char_Index(face, ord(char))
                ft.FT_Load_Glyph(face, glyph, FT_LOAD_NO_HINTING)
                slot = face.contents.glyph
                ft.FT_Render_Glyph(slot, FT_RENDER_MODE_NORMAL)
                bitmap = slot.contents.bitmap
                rows = [bytes(bitmap.buffer[r * bitmap.pitch + c] for c in range(bitmap.width)).hex() for r in range(bitmap.rows)]
                entries.append({"size": size, "char": ord(char), "glyph": glyph, "left": slot.contents.bitmap_left, "top": slot.contents.bitmap_top,
                                "width": bitmap.width, "rows": rows})
        result["fonts"][name] = entries
    ft.FT_Library_Version.argtypes = [c_void_p, ctypes.POINTER(c_int), ctypes.POINTER(c_int), ctypes.POINTER(c_int)]
    major, minor, patch = c_int(), c_int(), c_int()
    ft.FT_Library_Version(library, ctypes.byref(major), ctypes.byref(minor), ctypes.byref(patch))
    out = os.path.join(OUT, "masks.json")
    with open(out, "w") as f:
        f.write('{"freetype": "' + f"{major.value}.{minor.value}.{patch.value}" + '", "fonts": {\n')
        f.write(",\n".join(f' {json.dumps(n)}: [\n' + ",\n".join("  " + json.dumps(e) for e in entries) + "\n ]" for n, entries in result["fonts"].items()))
        f.write("\n}}\n")
    print(f"text-reference: {os.path.relpath(out, ROOT)}: {sum(len(e) for e in result['fonts'].values())} masks, FreeType {major.value}.{minor.value}.{patch.value}")


def main():
    if sys.argv[1:] not in (["fonts"], ["shaping"], ["breaks"], ["masks"]):
        print("usage: 4-apps/ui/tests/tools/text_reference.py fonts|shaping|breaks|masks")
        return 2
    if sys.argv[1] == "masks":
        masks()
        return 0
    if sys.argv[1] == "breaks":
        breaks()
        return 0
    declare()
    if sys.argv[1] == "shaping":
        shaping()
        return 0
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
