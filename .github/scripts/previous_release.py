"""The release that the generated notes of a new one follow, from the tags of the published releases on stdin."""
import re
import sys

# "matting-models-2" is a release of this repository too, but not a version of Beutl.
VERSION = re.compile(r"v(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?")


def precedence(tag):
    """The order of Semantic Versioning, or None for a tag that is not a version."""
    match = VERSION.fullmatch(tag)
    if not match:
        return None
    *core, pre = match.groups()
    # Numbers come before words, and a preview before the version it leads to.
    parts = [(0, int(p), "") if p.isdecimal() else (1, 0, p) for p in pre.split(".")] if pre else []
    return [int(n) for n in core], not pre, parts


def previous(tag, published):
    """The highest version below `tag`, or "" if there is none."""
    new = precedence(tag)
    if new is None:
        return ""
    older = [t for t in published if precedence(t) is not None and precedence(t) < new]
    return max(older, key=precedence, default="")


if __name__ == "__main__":
    print(previous(sys.argv[1], sys.stdin.read().split()))
