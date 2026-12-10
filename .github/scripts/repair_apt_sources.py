"""Write the Ubuntu apt sources again when the runner image left them empty.

Some ubuntu-26.04 runners (image 20261207.23.1, on AWS machines) start with an empty
/etc/apt/sources.list.d/ubuntu.sources, so apt has no Ubuntu archive and `apt-get install` finds no
Ubuntu package (actions/runner-images#15501, #5517). The image's own file reads every suite from the
mirrors listed in /etc/apt/apt-mirrors.txt, and this writes that again. A file with content is left
alone, and so is an image that keeps its sources elsewhere and has no such file.

Run it as root before `apt-get update`: sudo python3 .github/scripts/repair_apt_sources.py
"""

from pathlib import Path
import sys

SOURCES = Path("/etc/apt/sources.list.d/ubuntu.sources")
MIRRORS = Path("/etc/apt/apt-mirrors.txt")
OS_RELEASE = Path("/etc/os-release")
ARCHIVE = "http://archive.ubuntu.com/ubuntu/"
KEYRING = "/usr/share/keyrings/ubuntu-archive-keyring.gpg"


def codename(os_release):
    for line in os_release.splitlines():
        key, _, value = line.partition("=")
        if key == "VERSION_CODENAME" and value.strip().strip('"'):
            return value.strip().strip('"')
    raise ValueError("os-release names no VERSION_CODENAME")


def render(codename, uris):
    suites = " ".join([codename, *(f"{codename}-{pocket}" for pocket in ("updates", "backports", "security"))])
    return (
        "Types: deb\n"
        f"URIs: {uris}\n"
        f"Suites: {suites}\n"
        "Components: main restricted universe multiverse\n"
        f"Signed-By: {KEYRING}\n"
    )


def repair(sources=SOURCES, mirrors=MIRRORS, os_release=OS_RELEASE):
    """Writes sources again when it is there and empty. Returns whether it did."""
    if not sources.is_file() or sources.stat().st_size > 0:
        return False
    # Without the image's mirror list, the main archive serves every suite.
    uris = f"mirror+file:{mirrors}" if mirrors.is_file() and mirrors.stat().st_size > 0 else ARCHIVE
    sources.write_text(render(codename(os_release.read_text()), uris))
    return True


def main():
    if repair():
        print(f"::notice::Wrote {SOURCES} again: the runner image left it empty (actions/runner-images#15501).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
