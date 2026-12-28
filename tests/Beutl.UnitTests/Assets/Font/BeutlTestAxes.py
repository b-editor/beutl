"""Makes BeutlTestAxes.ttf ("Beutl Test Axes") beside this script: python3 BeutlTestAxes.py (needs fontTools).

A unit is 1/1000 em. The font has the axes wght 100..400..900, wdth 50..100..200, and GRAD 0..0..100, which is hidden.

I     A bar 700 high. Its stem is 120 wide, and its advance 320. wght takes the stem to 40 and 400 and the advance along, and
      wdth takes the advance to 220 and 520.
0, 1  Advance 600 and 300; with tnum both have 600. With ss01, "Round" and in Japanese "maru", 0 becomes a glyph 700 wide.
a     A square of 400 in the middle of an em of 1000; palt takes the advance of a row to 500, vpal that of a column to 600.
"""
import os

from fontTools.feaLib.builder import addOpenTypeFeaturesFromString
from fontTools.fontBuilder import FontBuilder
from fontTools.pens.ttGlyphPen import TTGlyphPen
from fontTools.ttLib.tables.TupleVariation import TupleVariation

FEATURES = """
languagesystem DFLT dflt; languagesystem latn dflt; languagesystem kana dflt;
feature tnum { sub one by one.tnum; } tnum;
feature ss01 {
  featureNames { name 3 1 0x409 "Round"; name 3 1 0x411 "\\4E38"; };
  sub zero by zero.ss01;
} ss01;
feature liga { sub f i by f_i; } liga;
feature palt { pos a <-250 0 -500 0>; } palt;
feature vpal { pos a <0 200 0 -400>; } vpal;
"""


def bar(left, width, bottom=0, top=700):
    pen = TTGlyphPen(None)
    pen.moveTo((left, bottom))
    pen.lineTo((left, top))
    pen.lineTo((left + width, top))
    pen.lineTo((left + width, bottom))
    pen.closePath()
    return pen.glyph()


glyphs = {
    ".notdef": (bar(50, 400), 500), "space": (TTGlyphPen(None).glyph(), 250), "I": (bar(100, 120), 320),
    "f": (bar(50, 200), 300), "i": (bar(50, 100), 200), "f_i": (bar(50, 300), 400),
    "zero": (bar(50, 500), 600), "zero.ss01": (bar(50, 600), 700), "one": (bar(100, 100), 300),
    "one.tnum": (bar(250, 100), 600), "a": (bar(300, 400, 180, 580), 1000),
}
fb = FontBuilder(1000, isTTF=True)
fb.setupGlyphOrder(list(glyphs))
fb.setupCharacterMap({0x20: "space", ord("I"): "I", ord("f"): "f", ord("i"): "i", ord("0"): "zero", ord("1"): "one", 0x3042: "a"})
fb.setupGlyf({name: glyph for name, (glyph, _) in glyphs.items()})
fb.setupHorizontalMetrics({name: (advance, fb.font["glyf"][name].xMin if glyph.numberOfContours else 0)
                           for name, (glyph, advance) in glyphs.items()})
fb.setupHorizontalHeader(ascent=880, descent=-120)
fb.setupVerticalMetrics({name: (1000, 0) for name in glyphs})
fb.setupVerticalHeader(ascent=500, descent=-500)
fb.setupNameTable({"familyName": "Beutl Test Axes", "styleName": "Regular", "psName": "BeutlTestAxes-Regular"}, mac=False)
fb.setupOS2(sTypoAscender=880, sTypoDescender=-120, usWinAscent=880, usWinDescent=120, usWeightClass=400)
fb.setupPost()
fb.setupFvar([
    ("wght", 100, 400, 900, "Weight"),
    ("wdth", 50, 100, 200, {"en": "Width", "ja": "幅"}),
    ("GRAD", 0, 0, 100, "Grade"),
], [])
fb.font["fvar"].axes[2].flags = 1


def deltas(stem, advance):
    # The four corners of the bar, then the four phantom points, of which the second is the advance.
    return [(0, 0), (0, 0), (stem, 0), (stem, 0), (0, 0), (advance, 0), (0, 0), (0, 0)]


fb.setupGvar({"I": [
    TupleVariation({"wght": (-1, -1, 0)}, deltas(-80, -80)),
    TupleVariation({"wght": (0, 1, 1)}, deltas(280, 280)),
    TupleVariation({"wdth": (-1, -1, 0)}, deltas(0, -100)),
    TupleVariation({"wdth": (0, 1, 1)}, deltas(0, 200)),
]})
addOpenTypeFeaturesFromString(fb.font, FEATURES)
fb.font["head"].created = fb.font["head"].modified = 0
fb.font.recalcTimestamp = False
fb.save(os.path.join(os.path.dirname(os.path.abspath(__file__)), "BeutlTestAxes.ttf"))
