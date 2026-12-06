# Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
# See the LICENCE file in the repository root for full licence text.

"""Generate ColourGlyphTest.ttf from synthetic geometry, without external assets.

Run this script with Python and fontTools==4.62.1 to regenerate the checked-in
fixture byte for byte. Neither is required to build or run the tests.
"""

from pathlib import Path

from fontTools.fontBuilder import FontBuilder
from fontTools.pens.ttGlyphPen import TTGlyphPen

FONT_NAME = "ColourGlyphTest"
OUTPUT = Path(__file__).resolve().parents[2] / "Resources" / "Fonts" / FONT_NAME / f"{FONT_NAME}.ttf"
TIMESTAMP = 3_786_912_000  # 2024-01-01 in the OpenType epoch.


def rectangle(bounds):
    pen = TTGlyphPen(None)
    if bounds is not None:
        left, bottom, right, top = bounds
        pen.moveTo((left, bottom))
        pen.lineTo((left, top))
        pen.lineTo((right, top))
        pen.lineTo((right, bottom))
        pen.closePath()
    return pen.glyph()


def generate():
    full_bounds = (100, 100, 900, 700)
    glyphs = {
        ".notdef": None,
        "colourBase": full_bounds,
        "translucentBase": full_bounds,
        "leftLayer": (100, 100, 400, 700),
        "rightLayer": (600, 100, 900, 700),
        "fullLayer": full_bounds,
    }

    builder = FontBuilder(1000, isTTF=True)
    builder.setupGlyphOrder(list(glyphs))
    builder.setupCharacterMap({0xE000: "colourBase", 0xE001: "translucentBase"})
    builder.setupGlyf({name: rectangle(bounds) for name, bounds in glyphs.items()})
    builder.setupHorizontalMetrics({name: (1000, bounds[0] if bounds else 0) for name, bounds in glyphs.items()})
    builder.setupHorizontalHeader(ascent=800, descent=-200)
    builder.setupNameTable({
        "familyName": FONT_NAME,
        "styleName": "Regular",
        "uniqueFontIdentifier": f"{FONT_NAME} Regular 1.0",
        "fullName": f"{FONT_NAME} Regular",
        "psName": f"{FONT_NAME}-Regular",
        "version": "Version 1.0",
    })
    builder.setupOS2(sTypoAscender=800, sTypoDescender=-200, usWinAscent=800, usWinDescent=200, fsSelection=0x40)
    builder.setupPost()

    # U+E000 has a clear gap between two opaque colours only with COLR rendering.
    # U+E001 has a constant CPAL alpha for isolating blending from edge coverage.
    builder.setupCPAL([[(1, 0, 0, 1), (0, 1, 1, 1), (1, 0, 0, 128 / 255)]])
    builder.setupCOLR({
        "colourBase": [("leftLayer", 0), ("rightLayer", 1)],
        "translucentBase": [("fullLayer", 2)],
    }, version=0)

    builder.font["head"].created = TIMESTAMP
    builder.font["head"].modified = TIMESTAMP
    builder.font.recalcTimestamp = False
    OUTPUT.parent.mkdir(parents=True, exist_ok=True)
    builder.save(OUTPUT)


if __name__ == "__main__":
    generate()
