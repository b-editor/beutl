"""Check that the Avalonia packages published as one release are pinned to one version."""
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PINS = "Directory.Packages.props"
# AvaloniaUI/Avalonia publishes these together. Avalonia.Desktop brings in the platform backends, and a backend
# from one release can fail to load next to the core of another: under Avalonia 12.2.1, Avalonia.Native 12.2.0
# threw TypeLoadException on the first paint. Dependabot's grouped update has left Avalonia.Desktop and
# Avalonia.Themes.Fluent a release behind more than once, and the headless UI tests never load a backend.
# Avalonia.Controls.DataGrid, ItemsRepeater and WebView have versions of their own and are not listed.
CORE = "Avalonia"
RELEASED_TOGETHER = (CORE, "Avalonia.Controls.ColorPicker", "Avalonia.Desktop", "Avalonia.Headless",
                     "Avalonia.Headless.NUnit", "Avalonia.Skia", "Avalonia.Themes.Fluent")


def verify(root):
    pins = {p.attrib["Include"]: p.attrib["Version"] for p in ET.parse(root / PINS).iter("PackageVersion")}
    if CORE not in pins:
        return [f"{PINS} does not pin {CORE}"]
    return [f"{name} is pinned to {pins[name]}, but {CORE} is pinned to {pins[CORE]}"
            for name in RELEASED_TOGETHER if name in pins and pins[name] != pins[CORE]]


def main():
    problems = verify(ROOT)
    for problem in problems:
        print(problem, file=sys.stderr)
    if problems:
        return 1
    print(f"Every Avalonia package of one release is pinned to the version of {CORE}.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
