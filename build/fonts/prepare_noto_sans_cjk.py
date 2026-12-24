"""Limit the pinned variable Noto Sans CJK fonts to the weights Beutl uses, with Regular as their default.

Requires fontTools 4.60.1. Upstream starts at Thin, which is the weight that a font stack without support for the axis
draws. No glyph, character or OpenType feature changes.
"""

import argparse
import hashlib
from pathlib import Path

from fontTools.ttLib import TTFont
from fontTools.varLib import instancer


# The files of https://github.com/google/fonts/tree/ba5b6e57f9ba58c967fbe54dafb5eaa12fcc77c9/ofl
SOURCE_SHA256 = {
    "NotoSansJP": "c2f3b4d463500a2ddcd3849cded1fceeb9fd6d1c32e6cbecd568453ba50fc68f",
    "NotoSansKR": "194018e6b2b293a7964f037b25c0249ce1418bc9ab3c971060a03aa57861e252",
    "NotoSansSC": "a3041811a78c361b1de50f953c805e0244951c21c5bd412f7232ef0d899af0da",
}
REGULAR, BOLD = 400, 700


def prepare(source: Path, destination: Path) -> None:
    family = destination.name.split("-")[0]
    if hashlib.sha256(source.read_bytes()).hexdigest() != SOURCE_SHA256[family]:
        raise ValueError(f"Expected the pinned {family}[wght].ttf")

    font = TTFont(source, recalcTimestamp=False)
    instancer.instantiateVariableFont(font, {"wght": (REGULAR, REGULAR, BOLD)}, inplace=True, updateFontNames=True)
    font.save(destination)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path, help="for example NotoSansJP-Variable.ttf")
    args = parser.parse_args()
    prepare(args.source, args.destination)
