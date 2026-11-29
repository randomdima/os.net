#!/usr/bin/env python3
# The UI engine's reference harness on the host (UI-Engine-Plan.md §9, U1.0): headless Chromium renders each page of
# 4-apps/ui/tests/reference/pages with the vendored fonts only, and writes a screenshot, the geometry of every element and
# text line, and every element's computed style, which the engine's tests compare against (geometry exactly, in
# Chromium's 1/64 px units).
#
#   4-apps/ui/tests/tools/ui_reference.py references [NAMES]   render the references into 4-apps/ui/tests/reference/expected (review before committing)
#   4-apps/ui/tests/tools/ui_reference.py check [NAMES]        render again into build/ui-reference and report what differs
#
# A page sets its viewport with <meta name="osnet-viewport" content="WIDTHxHEIGHT"> (640x400 otherwise). It may name
# interaction states to render as well (Interaction-Plan.md U3.1), each <meta name="osnet-state" content="NAME STATES #ID">:
# NAME.png is the page with the pointer on the element with that id (STATES: hover, or hover,active with a button down
# over it), or with the focus on it (focus,focus-visible: the keyboard's). "NAME scroll #ID X Y" (or "scroll viewport X Y")
# is the page with that element, or the viewport, scrolled to that offset; "NAME check #ID" with that checkbox or radio
# button checked. The command line cannot force a pseudo-class, so the page's :hover and :active become attribute selectors
# that a script sets on the element and its ancestors, which is what those pseudo-classes match.

import argparse
import glob
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

ROOT = str(next(p for p in Path(__file__).resolve().parents if (p / "global.json").exists()))
PAGES = os.path.join(ROOT, "4-apps/ui/tests/reference/pages")
REFERENCES = os.path.join(ROOT, "4-apps/ui/tests/reference/expected")
WORK = os.path.join(ROOT, "build/ui-reference")
FONTS = os.path.join(ROOT, "4-apps/ui/engine/fonts")
DEFAULT_VIEWPORT = (640, 400)
GEOMETRY_ID = "__osnet_geometry"

# UI-Engine-Plan.md §8. Measured in U1.0 with Chromium 158 headless: only --disable-font-subpixel-positioning changes
# the output (with it, text advances are fractional, unhinted, in 1/64 px, as the engine lays them out; without it they
# snap to whole pixels). Headless already renders unhinted grayscale text in sRGB, so the others change nothing; they
# stay to pin that down should a later Chromium differ.
FLAGS = ["--headless=new", "--no-sandbox", "--disable-gpu", "--hide-scrollbars", "--no-first-run", "--disable-extensions",
         "--font-render-hinting=none", "--disable-font-subpixel-positioning", "--disable-lcd-text",
         "--force-device-scale-factor=1", "--force-color-profile=srgb"]

# The longhands of the engine's registry: Chromium's computed value of each is dumped for every element (U1.3's oracle).
PROPERTIES = os.path.join(ROOT, "4-apps/ui/engine/OsNet.Ui/css/properties.txt")


def longhands():
    names = []
    with open(PROPERTIES) as f:
        for line in f:
            line = line.strip()
            if line and not line.startswith("#") and not line.startswith("keywords:") and "|" in line and "=" not in line.split("|")[0]:
                names += line.split("|")[0].split()
    return names


# Walks the document in tree order. Elements: a path of tag:index among element siblings, the border box, and the
# computed value of every registry longhand. Text nodes with more than white space (not a style's, script's or title's):
# their text and one rectangle per line fragment. Written into a <script> element whose text the DOM dump carries back;
# it is added after measuring, so it moves nothing. It runs on load: images have their sizes by then. Boxes are layout's,
# untransformed: every element's computed style is read first, then transforms are switched off while boxes are measured
# (getBoundingClientRect would give a transformed box's bounds; the engine's geometry is its layout).
GEOMETRY_SCRIPT = """<script>
window.addEventListener("load", function () {
  const properties = %(properties)s;
  const out = [];
  const styles = [];
  const box = r => [r.x, r.y, r.width, r.height];
  const computedOf = new Map();
  for (const element of document.querySelectorAll("*")) {
    const computed = getComputedStyle(element);
    computedOf.set(element, Object.fromEntries(properties.map(p => [p, computed.getPropertyValue(p)])));
  }
  for (const element of document.querySelectorAll("*")) {
    if (computedOf.get(element).transform !== "none")
      element.style.setProperty("transform", "none", "important");
  }
  function walk(element, path) {
    out.push({ path: path, tag: element.localName, box: box(element.getBoundingClientRect()) });
    styles.push({ path: path, style: computedOf.get(element) });
    const counts = {};
    let text = 0;
    for (const child of element.childNodes) {
      if (child.nodeType === Node.ELEMENT_NODE) {
        if (child.id === "%(id)s" || child.localName === "script" && child.textContent.indexOf("%(id)s") >= 0) continue;
        const tag = child.localName;
        counts[tag] = (counts[tag] || 0) + 1;
        walk(child, path + ">" + tag + ":" + (counts[tag] - 1));
      } else if (child.nodeType === Node.TEXT_NODE && !["style", "script", "title"].includes(element.localName)) {
        const index = text++;
        if (!/\\S/.test(child.data)) continue;
        const range = document.createRange();
        range.selectNodeContents(child);
        out.push({ path: path + ">#text:" + index, text: child.data, lines: Array.from(range.getClientRects(), box) });
      }
    }
  }
  walk(document.documentElement, "html:0");
  const result = document.createElement("script");
  result.type = "application/json";
  result.id = "%(id)s";
  result.textContent = JSON.stringify({ viewport: [innerWidth, innerHeight], nodes: out, styles: styles });
  document.body.appendChild(result);
});
</script>
""" % {"id": GEOMETRY_ID, "properties": json.dumps(longhands())}


def chromium():
    for name in ("chromium-browser", "chromium", "google-chrome"):
        path = shutil.which(name)
        if path:
            return path
    return None


def version(browser):
    return subprocess.run([browser, "--version"], capture_output=True, text=True, timeout=30).stdout.strip()


def fonts_config(work):
    """
    A fontconfig file that offers Chromium the vendored fonts and nothing else, the generic families mapped to them, and
    renders them unhinted and greyscale as the engine does: Chromium takes hinting from fontconfig (whose default hints),
    not from --font-render-hinting.
    """
    path = os.path.join(work, "fonts.conf")
    with open(path, "w") as f:
        f.write(f"""<?xml version="1.0"?>
<!DOCTYPE fontconfig SYSTEM "fonts.dtd">
<fontconfig>
  <dir>{FONTS}</dir>
  <cachedir>{os.path.join(work, "fontcache")}</cachedir>
  <alias><family>sans-serif</family><prefer><family>Liberation Sans</family></prefer></alias>
  <alias><family>serif</family><prefer><family>Liberation Sans</family></prefer></alias>
  <alias><family>monospace</family><prefer><family>Liberation Mono</family></prefer></alias>
  <alias><family>system-ui</family><prefer><family>Liberation Sans</family></prefer></alias>
  <match target="pattern">
    <edit name="hinting" mode="assign"><bool>false</bool></edit>
    <edit name="hintstyle" mode="assign"><const>hintnone</const></edit>
    <edit name="antialias" mode="assign"><bool>true</bool></edit>
    <edit name="rgba" mode="assign"><const>none</const></edit>
  </match>
</fontconfig>
""")
    return path


def font_digests():
    return {os.path.basename(p): hashlib.sha256(open(p, "rb").read()).hexdigest() for p in sorted(glob.glob(os.path.join(FONTS, "*.ttf")))}


STATE_ATTRIBUTES = {"hover": "data-osnet-hover", "active": "data-osnet-active", "focus-visible": "data-osnet-focus-visible",
                    "focus": "data-osnet-focus"}


def states(html):
    """The page's osnet-state variants: [(name, [state...], id, scroll)], scroll an (x, y) for "scroll TARGET X Y"."""
    found = []
    for content in re.findall(r'<meta\s+name="osnet-state"\s+content="([^"]+)"', html):
        name, wanted, target, *rest = content.split()
        if wanted == "check":
            if rest or not target.startswith("#"):
                raise ValueError(f"osnet-state {content!r}: a check is 'NAME check #ID'")
            found.append((name, ["check"], target[1:], None))
            continue
        if wanted == "scroll":
            if len(rest) != 2 or not (target.startswith("#") or target == "viewport"):
                raise ValueError(f"osnet-state {content!r}: a scroll is 'NAME scroll #ID|viewport X Y'")
            found.append((name, [], target.lstrip("#"), (int(rest[0]), int(rest[1]))))
            continue
        unknown = [w for w in wanted.split(",") if w not in STATE_ATTRIBUTES]
        if unknown or not target.startswith("#") or rest:
            raise ValueError(f"osnet-state {content!r}: STATES are {', '.join(STATE_ATTRIBUTES)} and the target an #id")
        found.append((name, wanted.split(","), target[1:], None))
    return found


def state_variant(html, wanted, target, scroll=None):
    """
    The page as it looks in a state: its state pseudo-classes as attributes, set on the target and its ancestors; or the
    target (the viewport) scrolled, once the page is laid out.
    """
    if wanted == ["check"]:
        return html.replace("</body>", f'<script>document.getElementById("{target}").checked = true;</script></body>', 1)
    if scroll is not None:
        if target == "viewport":
            # Headless --screenshot paints nothing after window.scrollTo. Moving the root relatively gives the same
            # picture: the document moves, fixed boxes and the canvas stay, and layout does not change.
            script = (f'<script>const r = document.documentElement.style; r.position = "relative"; '
                      f'r.left = "{-scroll[0]}px"; r.top = "{-scroll[1]}px";</script>')
        else:
            script = f'<script>document.getElementById("{target}").scrollTo({scroll[0]}, {scroll[1]});</script>'
        return html.replace("</body>", script + "</body>", 1)
    def rewrite(match):
        css = match.group(2)
        for state, attribute in STATE_ATTRIBUTES.items():
            css = re.sub(r":%s(?![\w-])" % state, f"[{attribute}]", css)
        return match.group(1) + css + match.group(3)
    html = re.sub(r"(<style[^>]*>)(.*?)(</style>)", rewrite, html, flags=re.S)
    # :hover and :active reach the ancestors; :focus and :focus-visible are the element's alone.
    chain = "".join(f'e.setAttribute("{STATE_ATTRIBUTES[s]}", "");' for s in wanted if s in ("hover", "active"))
    own = "".join(f't.setAttribute("{STATE_ATTRIBUTES[s]}", "");' for s in wanted if s.startswith("focus"))
    script = (f'<script>const t = document.getElementById("{target}"); {own}'
              f'for (let e = t; e; e = e.parentElement) {{ {chain} }}</script>')
    return html.replace("</body>", script + "</body>", 1)


def viewport(html):
    match = re.search(r'<meta\s+name="osnet-viewport"\s+content="(\d+)x(\d+)"', html)
    return (int(match.group(1)), int(match.group(2))) if match else DEFAULT_VIEWPORT


# Chromium's font preferences, set to the engine's defaults: unstyled text is Liberation Sans, and monospace text has
# the same 16 px default as any other (Chromium's own 13 px "fixed" default is a legacy the engine does not copy).
PREFERENCES = {"webkit": {"webprefs": {
    "fonts": {"standard": {"Zyyy": "Liberation Sans"}, "sansserif": {"Zyyy": "Liberation Sans"}, "serif": {"Zyyy": "Liberation Sans"},
              "fixed": {"Zyyy": "Liberation Mono"}},
    "default_font_size": 16, "default_fixed_font_size": 16}}}


def run(browser, work, size, arguments):
    env = dict(os.environ, FONTCONFIG_FILE=fonts_config(work))
    os.makedirs(os.path.join(work, "profile", "Default"), exist_ok=True)
    with open(os.path.join(work, "profile", "Default", "Preferences"), "w") as f:
        json.dump(PREFERENCES, f)
    command = [browser, *FLAGS, f"--user-data-dir={os.path.join(work, 'profile')}", f"--window-size={size[0]},{size[1]}", *arguments]
    return subprocess.run(command, capture_output=True, text=True, timeout=120, env=env)


_chrome_height = None


def chrome_height(browser, work):
    """
    How much of a window's height headless Chromium keeps for its own chrome when dumping the DOM (143 px in Chromium
    158), measured once: --screenshot renders the whole window, so --dump-dom needs a taller one for the same viewport.
    """
    global _chrome_height
    if _chrome_height is None:
        probe = os.path.join(work, "viewport-probe.html")
        with open(probe, "w") as f:
            f.write('<!DOCTYPE html><html><body><script>document.body.appendChild(Object.assign(document.createElement("pre"), '
                    '{id: "h", textContent: String(innerHeight)}));</script></body></html>')
        result = run(browser, work, DEFAULT_VIEWPORT, ["--dump-dom", "file://" + probe])
        _chrome_height = DEFAULT_VIEWPORT[1] - int(re.search(r'<pre id="h">(\d+)</pre>', result.stdout).group(1))
    return _chrome_height


def render(browser, name, out_dir, work):
    """Writes NAME.png and NAME.json into out_dir; returns the manifest entry, or raises with what went wrong."""
    source = os.path.join(PAGES, name + ".html")
    with open(source) as f:
        html = f.read()
    size = viewport(html)
    # The geometry run reads a copy beside the pages' copies, so relative links still resolve.
    pages_copy = os.path.join(work, "pages")
    shutil.rmtree(pages_copy, ignore_errors=True)
    shutil.copytree(PAGES, pages_copy)
    if "</body>" not in html:
        raise ValueError(f"{name}: no </body> to put the geometry script before")
    instrumented = os.path.join(pages_copy, name + ".html")
    with open(instrumented, "w") as f:
        f.write(html.replace("</body>", GEOMETRY_SCRIPT + "</body>", 1))

    shot = os.path.join(out_dir, name + ".png")
    result = run(browser, work, size, [f"--screenshot={shot}", "file://" + source])
    if not os.path.exists(shot):
        raise RuntimeError(f"{name}: no screenshot: {result.stderr[-500:]}")
    window = (size[0], size[1] + chrome_height(browser, work))
    result = run(browser, work, window, ["--dump-dom", "file://" + instrumented])
    match = re.search(r'<script type="application/json" id="%s">(.*?)</script>' % GEOMETRY_ID, result.stdout, re.S)
    if not match:
        raise RuntimeError(f"{name}: the DOM dump has no geometry: {result.stderr[-500:]}")
    dumped = json.loads(match.group(1))                # a script's text is serialised raw, unescaped
    if dumped["viewport"] != list(size):
        raise RuntimeError(f"{name}: the DOM dump's viewport is {dumped['viewport']}, not {list(size)}: the screenshot and the geometry would disagree")
    variants = {}
    for state_name, wanted, target, scroll in states(html):
        variant = os.path.join(pages_copy, f"{name}.{state_name}.html")
        with open(variant, "w") as f:
            f.write(state_variant(html, wanted, target, scroll))
        variant_shot = os.path.join(out_dir, f"{name}.{state_name}.png")
        result = run(browser, work, size, [f"--screenshot={variant_shot}", "file://" + variant])
        if not os.path.exists(variant_shot):
            raise RuntimeError(f"{name}.{state_name}: no screenshot: {result.stderr[-500:]}")
        variants[state_name] = hashlib.sha256(open(variant_shot, "rb").read()).hexdigest()
    nodes, styles = dumped["nodes"], dumped["styles"]
    off_grid = [n["path"] for n in nodes for v in (n.get("box") or [c for line in n.get("lines", []) for c in line]) if v * 64 != int(v * 64)]
    if off_grid:
        raise ValueError(f"{name}: values off the 1/64 px grid at {off_grid[:5]}")
    geometry = {"page": name, "viewport": list(size), "nodes": nodes}
    with open(os.path.join(out_dir, name + ".json"), "w") as f:
        # One node per line: diffs of a reference name the nodes that moved.
        f.write("{\n" + f'  "page": {json.dumps(name)},\n  "viewport": {json.dumps(list(size))},\n  "nodes": [\n')
        f.write(",\n".join("    " + json.dumps(n, ensure_ascii=False) for n in nodes))
        f.write("\n  ]\n}\n")
    with open(os.path.join(out_dir, name + ".style.json"), "w") as f:
        f.write("{\n" + f'  "page": {json.dumps(name)},\n  "elements": [\n')
        f.write(",\n".join("    " + json.dumps(s, ensure_ascii=False) for s in styles))
        f.write("\n  ]\n}\n")
    return {"viewport": list(size), "nodes": len(nodes), "png_sha256": hashlib.sha256(open(shot, "rb").read()).hexdigest(),
            "geometry_sha256": hashlib.sha256(json.dumps(geometry, sort_keys=True).encode()).hexdigest(),
            "style_sha256": hashlib.sha256(json.dumps(styles, sort_keys=True).encode()).hexdigest(),
            **({"states_sha256": variants} if variants else {})}


def page_names(names):
    found = sorted(os.path.splitext(os.path.basename(p))[0] for p in glob.glob(os.path.join(PAGES, "*.html")))
    unknown = [n for n in names if n not in found]
    if unknown:
        raise SystemExit(f"ui-reference: no page {', '.join(unknown)} in {os.path.relpath(PAGES, ROOT)}")
    return names or found


def render_all(names, out_dir):
    browser = chromium()
    if browser is None:
        print("ui-reference: no Chromium on the host (chromium-browser, chromium, google-chrome)")
        return None, None
    os.makedirs(out_dir, exist_ok=True)
    os.makedirs(WORK, exist_ok=True)
    entries = {}
    for name in names:
        entries[name] = render(browser, name, out_dir, WORK)
        print(f"ui-reference: {name}: {entries[name]['viewport'][0]}x{entries[name]['viewport'][1]}, {entries[name]['nodes']} nodes")
    return browser, entries


def references(names):
    browser, entries = render_all(names, REFERENCES)
    if entries is None:
        return 1
    manifest_path = os.path.join(REFERENCES, "references.json")
    manifest = {"pages": {}}
    if os.path.exists(manifest_path):
        with open(manifest_path) as f:
            manifest = json.load(f)
    manifest.update({"chromium": version(browser), "flags": FLAGS, "preferences": PREFERENCES, "fonts": font_digests()})
    manifest["pages"].update(entries)
    with open(manifest_path, "w") as f:
        json.dump(manifest, f, indent=2, sort_keys=True)
        f.write("\n")
    print("ui-reference: look at the screenshots before committing them")
    return 0


def check(names):
    with open(os.path.join(REFERENCES, "references.json")) as f:
        manifest = json.load(f)
    _, entries = render_all(names, os.path.join(WORK, "check"))
    if entries is None:
        return 0                                # no Chromium: nothing to check against, as the GPU harness skips
    differing = []
    for name, entry in entries.items():
        reference = manifest["pages"].get(name)
        what = [key.split("_")[0] for key in ("geometry_sha256", "style_sha256", "png_sha256", "states_sha256")
                if reference is None or reference.get(key) != entry.get(key)]
        if what:
            differing.append(name)
            print(f"ui-reference: {name}: {' and '.join(what)} differ from the reference")
    fonts_differ = manifest.get("fonts") != font_digests()
    if fonts_differ:
        print("ui-reference: the vendored fonts differ from the ones the references were rendered with")
    print(f"ui-reference: {len(entries) - len(differing)} of {len(entries)} pages match the references ({manifest.get('chromium')}; now {version(chromium())})")
    return 1 if differing or fonts_differ else 0


def main():
    parser = argparse.ArgumentParser(description="The UI engine's Chromium references")
    parser.add_argument("command", choices=["references", "check"])
    parser.add_argument("names", nargs="*")
    args = parser.parse_args()
    names = page_names(args.names)
    return references(names) if args.command == "references" else check(names)


if __name__ == "__main__":
    sys.exit(main())
