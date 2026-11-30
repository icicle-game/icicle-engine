# /// script
# requires-python = ">=3.11"
# dependencies = ["fonttools==4.68.0", "picosvg==0.23.0", "skia-pathops==0.9.2"]
# ///
"""Builds the Editor's icon font and its typed name table from packages/ui/assets/icons/icons.toml.

Usage: SOURCE_DATE_EPOCH=0 uv run packages/ui/scripts/build-icon-font.py [--sync]

--sync first downloads lucide-static at the manifest's version, checks its integrity, copies the
SVGs the manifest names into assets/icons/lucide/ (deleting the rest) and writes its LICENSE next
to them and to packages/text/LICENSES/Lucide-ISC.txt. Without it the build reads only checked-in
files, so it runs offline and gives the same bytes every time.

Writes packages/text/fonts/icicle-icons.ttf, its sha256 and size in packages/text/fonts/fonts.json,
and packages/ui/src/icons/icon-names.generated.ts.
"""

import base64
import hashlib
import io
import itertools
import math
import re
import sys
import tarfile
import tomllib
import urllib.request
import xml.etree.ElementTree as ET
from pathlib import Path

import pathops
from fontTools.fontBuilder import FontBuilder
from fontTools.pens.areaPen import AreaPen
from fontTools.pens.cu2quPen import Cu2QuPen
from fontTools.pens.recordingPen import RecordingPen
from fontTools.pens.reverseContourPen import ReverseContourPen
from fontTools.pens.transformPen import TransformPen
from fontTools.pens.ttGlyphPen import TTGlyphPen
from picosvg.svg import SVG
from picosvg.svg_pathops import skia_path, union

UI = Path(__file__).resolve().parent.parent
TEXT = UI.parent / "text"
ICONS = UI / "assets" / "icons"
FONT = TEXT / "fonts" / "icicle-icons.ttf"
FONTS_JSON = TEXT / "fonts" / "fonts.json"
NAMES_TS = UI / "src" / "icons" / "icon-names.generated.ts"
LICENSES = (ICONS / "lucide" / "LICENSE", TEXT / "LICENSES" / "Lucide-ISC.txt")

UPM = 1920
UNIT = UPM / 24
CODEPOINT_BASE = 0xF0000
SIZE_STRIDE = 0x1000
# Size tier (px) -> stroke width in logical px; the stroke stays this many px whatever the tier.
STROKES = {12: 1.25, 14: 1.25, 16: 1.5, 20: 1.5, 32: 2.0}
COPYRIGHT = "Icons from Lucide (ISC/MIT, see LICENSES/Lucide-ISC.txt) and Icicle Engine"

SVG_NS = "{http://www.w3.org/2000/svg}"
ET.register_namespace("", SVG_NS[1:-1])
ROOT_ATTRS = {
    "viewBox": "0 0 24 24",
    "fill": "none",
    "stroke": "currentColor",
    "stroke-width": "2",
    "stroke-linecap": "round",
    "stroke-linejoin": "round",
}
CUSTOM_SHAPES = {"path", "circle", "ellipse", "rect", "line", "polyline"}
CUSTOM_GEOMETRY = {"d", "x", "y", "width", "height", "rx", "ry", "cx", "cy", "r"}
CUSTOM_GEOMETRY |= {"x1", "y1", "x2", "y2", "points"}


def fail(message: str) -> None:
    sys.exit(f"build-icon-font: {message}")


def load_manifest() -> tuple[dict, dict[str, dict]]:
    manifest = tomllib.loads((ICONS / "icons.toml").read_text())
    icons = dict(sorted(manifest["icons"].items()))
    for name, icon in icons.items():
        if not re.fullmatch(r"[a-z][a-z0-9]*(-[a-z0-9]+)*", name):
            fail(f"Icon Name {name!r} is not kebab-case.")
        if len({"lucide", "custom"} & icon.keys()) != 1 or not icon.keys() <= {"lucide", "custom", "fill"}:
            fail(f"{name} needs exactly one of `lucide` or `custom`, and optionally `fill`.")
    for kind in ("lucide", "custom"):
        sources = [i[kind] for i in icons.values() if kind in i]
        for source, count in ((s, sources.count(s)) for s in set(sources)):
            if count > 1:
                fail(f"{kind} icon {source!r} backs more than one Icon Name.")
    return manifest["lucide"], icons


def sync(lucide: dict, icons: dict[str, dict]) -> None:
    version = lucide["version"]
    url = f"https://registry.npmjs.org/lucide-static/-/lucide-static-{version}.tgz"
    with urllib.request.urlopen(url) as response:
        tarball = response.read()
    algorithm, digest = lucide["integrity"].split("-", 1)
    if base64.b64encode(hashlib.new(algorithm, tarball).digest()).decode() != digest:
        fail(f"{url} does not match the manifest's integrity.")
    wanted = {i["lucide"] for i in icons.values() if "lucide" in i}
    files: dict[str, bytes] = {}
    with tarfile.open(fileobj=io.BytesIO(tarball), mode="r:gz") as tar:
        for member in tar.getmembers():
            match = re.fullmatch(r"package/icons/([a-z0-9-]+)\.svg", member.name)
            if (match and match[1] in wanted) or member.name == "package/LICENSE":
                files[member.name] = tar.extractfile(member).read()
    missing = sorted(n for n in wanted if f"package/icons/{n}.svg" not in files)
    if missing:
        fail(f"lucide-static {version} has no icon {', '.join(missing)}.")
    lucide_dir = ICONS / "lucide"
    lucide_dir.mkdir(parents=True, exist_ok=True)
    for old in lucide_dir.glob("*.svg"):
        if old.stem not in wanted:
            old.unlink()
    for name in wanted:
        (lucide_dir / f"{name}.svg").write_bytes(files[f"package/icons/{name}.svg"])
    for target in LICENSES:
        target.write_bytes(files["package/LICENSE"])


def svg_source(icon: dict) -> Path:
    kind = "lucide" if "lucide" in icon else "custom"
    return ICONS / kind / f"{icon[kind]}.svg"


def check_root(path: Path, root: ET.Element) -> None:
    for key, value in ROOT_ATTRS.items():
        if root.get(key) != value:
            fail(f"{path.name}: the root needs {key}={value!r}.")
    for el in root.iter():
        if el is not root and "stroke-width" in el.attrib:
            fail(f"{path.name}: stroke-width belongs on the root only.")


def outline(svg_text: str, stroke_width: float, fill: bool) -> pathops.Path:
    """The icon's strokes (and with `fill`, interiors) expanded and merged into one shape."""
    root = ET.fromstring(svg_text)
    root.set("stroke-width", f"{stroke_width:.6f}")
    root.set("stroke", "#000")
    if fill:
        root.set("fill", "#000")
    for circle in root.iter(f"{SVG_NS}circle"):
        r = float(circle.get("r"))
        # Skia strokes a circle narrower than its stroke as a ring with a hairline hole; the true
        # stroke is a disc.
        if r < stroke_width / 2:
            circle.attrib.update(r=f"{r + stroke_width / 2:.6f}", fill="#000", stroke="none")
    text = ET.tostring(root, encoding="unicode").replace("currentColor", "#000")
    shapes = SVG.fromstring(text).topicosvg(ndigits=4).shapes()
    merged = union([s.as_cmd_seq() for s in shapes], ["nonzero"] * len(shapes))
    return skia_path(list(merged), "nonzero")


def numbers(text: str) -> list[float]:
    return [float(n) for n in re.findall(r"-?(?:\d+\.?\d*|\.\d+)(?:e-?\d+)?", text)]


def line_segments(shape) -> list[tuple[tuple[float, float], tuple[float, float]]]:
    segments = []
    start = pos = (0.0, 0.0)
    for cmd, args in shape.as_path().absolute().expand_shorthand().explicit_lines():
        if cmd == "M":
            start = pos = (args[0], args[1])
        elif cmd == "L":
            segments.append((pos, (args[0], args[1])))
            pos = (args[0], args[1])
        elif cmd == "Z":
            segments.append((pos, start))
            pos = start
        else:
            pos = (args[-2], args[-1])
    return [s for s in segments if s[0] != s[1]]


def check_parallel_gaps(path: Path, svg: SVG) -> None:
    """Parallel straight strokes stay at least 2 units apart edge to edge (4 between centrelines)."""
    segments = [seg for shape in svg.shapes() for seg in line_segments(shape)]
    for (a0, a1), (b0, b1) in itertools.combinations(segments, 2):
        dx, dy = a1[0] - a0[0], a1[1] - a0[1]
        length = math.hypot(dx, dy)
        ux, uy = dx / length, dy / length
        if abs(ux * (b1[1] - b0[1]) - uy * (b1[0] - b0[0])) > 1e-6:
            continue
        distance = abs(ux * (b0[1] - a0[1]) - uy * (b0[0] - a0[0]))
        along = sorted((ux * (p[0] - a0[0]) + uy * (p[1] - a0[1])) for p in (b0, b1))
        if 1e-6 < distance < 4 - 1e-6 and min(length, along[1]) - max(0, along[0]) > 1e-6:
            fail(f"{path.name}: parallel strokes {a0}-{a1} and {b0}-{b1} are closer than 2 units.")


def check_custom(path: Path, svg_text: str, root: ET.Element) -> None:
    for el in root:
        tag = el.tag.removeprefix(SVG_NS)
        if tag not in CUSTOM_SHAPES or len(el):
            fail(f"{path.name}: <{tag}> is not one of {sorted(CUSTOM_SHAPES)} without children.")
        extra = el.attrib.keys() - CUSTOM_GEOMETRY
        if extra:
            fail(f"{path.name}: <{tag}> may carry geometry only, not {sorted(extra)}.")
        for value in el.attrib.values():
            if any(n * 2 != round(n * 2) for n in numbers(value)):
                fail(f"{path.name}: {value!r} has a coordinate that is not a whole or half unit.")
    xmin, ymin, xmax, ymax = outline(svg_text, 2, False).bounds
    if xmin < 1 - 1e-3 or ymin < 1 - 1e-3 or xmax > 23 + 1e-3 or ymax > 23 + 1e-3:
        fail(f"{path.name}: the ink must stay within 1..23, it spans {xmin:g},{ymin:g}..{xmax:g},{ymax:g}.")
    check_parallel_gaps(path, SVG.fromstring(svg_text))


def glyph(path: pathops.Path) -> object:
    recording = RecordingPen()
    # SVG is y-down in 24 units; the font is y-up at 80 units per grid unit.
    path.draw(TransformPen(recording, (UNIT, 0, 0, -UNIT, 0, UPM)))
    area = AreaPen()
    recording.replay(area)
    tt = TTGlyphPen(None)
    # TrueType outer contours run clockwise, which AreaPen reports as negative.
    pen = Cu2QuPen(tt, max_err=1.0, reverse_direction=False, all_quadratic=True)
    recording.replay(ReverseContourPen(pen) if area.value > 0 else pen)
    return tt.glyph(dropImpliedOnCurves=True)


def build_font(icons: dict[str, dict]) -> bytes:
    sources = {}
    for name, icon in icons.items():
        path = svg_source(icon)
        if not path.exists():
            fail(f"{path} is missing; run with --sync to fetch Lucide icons.")
        text = path.read_text()
        root = ET.fromstring(text)
        check_root(path, root)
        if "custom" in icon:
            check_custom(path, text, root)
        sources[name] = text
    order = [".notdef"]
    glyphs = {".notdef": TTGlyphPen(None).glyph()}
    cmap = {}
    for tier, (size, px) in enumerate(STROKES.items()):
        for index, (name, icon) in enumerate(icons.items()):
            glyph_name = f"{name}.{size}"
            order.append(glyph_name)
            glyphs[glyph_name] = glyph(outline(sources[name], px * 24 / size, icon.get("fill", False)))
            cmap[CODEPOINT_BASE + tier * SIZE_STRIDE + index] = glyph_name
    fb = FontBuilder(UPM, isTTF=True)
    fb.setupGlyphOrder(order)
    fb.setupCharacterMap(cmap)
    fb.setupGlyf(glyphs)
    glyf = fb.font["glyf"]
    fb.setupHorizontalMetrics({g: (UPM, getattr(glyf[g], "xMin", 0)) for g in order})
    fb.setupHorizontalHeader(ascent=UPM, descent=0, lineGap=0)
    fb.setupNameTable(
        {
            "copyright": COPYRIGHT,
            "familyName": "Icicle Icons",
            "styleName": "Regular",
            "uniqueFontIdentifier": "Icicle Icons",
            "version": "Version 1.000",
            "psName": "IcicleIcons-Regular",
        }
    )
    fb.setupOS2(
        sTypoAscender=UPM, sTypoDescender=0, sTypoLineGap=0, usWinAscent=UPM, usWinDescent=0
    )
    fb.setupPost()
    fb.font["head"].created = fb.font["head"].modified = 0
    fb.font.recalcTimestamp = False
    out = io.BytesIO()
    fb.save(out)
    return out.getvalue()


def write_fonts_json(font: bytes) -> None:
    text = FONTS_JSON.read_text()
    entry = re.search(r'\{\s*"file": "icicle-icons\.ttf".*?\n    \}', text, re.S)
    if not entry:
        fail(f"{FONTS_JSON} has no icicle-icons.ttf entry.")
    updated = re.sub(r'"sha256": "[0-9a-f]*"', f'"sha256": "{hashlib.sha256(font).hexdigest()}"', entry[0])
    updated = re.sub(r'"bytes": \d+', f'"bytes": {len(font)}', updated)
    FONTS_JSON.write_text(text.replace(entry[0], updated))


def write_names(icons: dict[str, dict], font: bytes) -> None:
    names = "".join(f'  "{name}",\n' for name in icons)
    sizes = ", ".join(str(s) for s in STROKES)
    NAMES_TS.parent.mkdir(parents=True, exist_ok=True)
    NAMES_TS.write_text(
        "// Generated by packages/ui/scripts/build-icon-font.py from assets/icons/icons.toml. Do not edit.\n"
        f"export const ICON_NAMES = [\n{names}] as const;\n"
        "export type IconName = (typeof ICON_NAMES)[number];\n"
        f"export const ICON_SIZES = [{sizes}] as const;\n"
        "export type IconSize = (typeof ICON_SIZES)[number];\n"
        f"export const ICON_CODEPOINT_BASE = 0x{CODEPOINT_BASE:x};\n"
        f"export const ICON_SIZE_STRIDE = 0x{SIZE_STRIDE:x};\n"
        f'export const ICON_FONT_SHA256 = "{hashlib.sha256(font).hexdigest()}";\n'
    )


def main(args: list[str]) -> None:
    lucide, icons = load_manifest()
    if args == ["--sync"]:
        sync(lucide, icons)
    elif args:
        fail(f"unknown arguments {args}; the only option is --sync.")
    font = build_font(icons)
    FONT.write_bytes(font)
    write_fonts_json(font)
    write_names(icons, font)
    print(f"{FONT.name}: {len(icons)} icons x {len(STROKES)} sizes, {len(font)} bytes")


if __name__ == "__main__":
    main(sys.argv[1:])
