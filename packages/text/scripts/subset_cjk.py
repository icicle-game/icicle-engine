"""Subsets Noto Sans SC to GB2312 plus the CJK punctuation and fullwidth blocks, then limits wght.

Usage: python -I subset_cjk.py <NotoSansSC[wght].ttf> <out.ttf>
Run with SOURCE_DATE_EPOCH=0 so head.modified, and with it the output bytes, are reproducible.
"""

import sys

from fontTools import subset
from fontTools.ttLib import TTFont
from fontTools.varLib import instancer


def gb2312_code_points() -> set[int]:
    points = set()
    for lead in range(0xA1, 0xFF):
        for trail in range(0xA1, 0xFF):
            try:
                points.add(ord(bytes((lead, trail)).decode("gb2312")))
            except UnicodeDecodeError:
                pass
    return points


def main(source: str, out: str) -> None:
    code_points = gb2312_code_points() | set(range(0x3000, 0x3040)) | set(range(0xFF00, 0xFFF0))
    font = TTFont(source)
    options = subset.Options()
    options.layout_features = ["*"]
    options.name_IDs = ["*"]
    options.name_languages = ["*"]
    options.notdef_outline = True
    subsetter = subset.Subsetter(options)
    subsetter.populate(unicodes=code_points)
    subsetter.subset(font)
    # Limiting wght before subsetting fails in fontTools 4.68, so the axis is limited last.
    font = instancer.instantiateVariableFont(font, {"wght": (400, 600)})
    font.save(out)


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])
