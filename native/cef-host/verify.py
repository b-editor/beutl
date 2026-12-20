#!/usr/bin/env python3
"""Check the committed native helpers against their manifests.

    python3 native/cef-host/verify.py

Fails when a helper's source changed without new binaries, when a binary is not the one its manifest names, or when it is
not a program of the architecture its folder says (or is not executable, which a package would carry on).
"""
import hashlib
import json
import os
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT.parents[1] / 'build'))
from verify_native_architecture import identify

# What each runtime folder holds: the file, the format and the architecture it must have.
EXPECTED = {
    'linux-x64': ('Beutl.CefWorker.Helper', 'ELF', 'x64'),
    'linux-arm64': ('Beutl.CefWorker.Helper', 'ELF', 'arm64'),
}


def sha256(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def verify(runtimes=ROOT / 'runtimes'):
    problems = []
    for rid, (name, file_format, architecture) in EXPECTED.items():
        folder = runtimes / rid / 'native'
        binary = folder / name
        manifest_path = folder / 'manifest.json'
        if not binary.is_file() or not manifest_path.is_file():
            problems.append(f'{rid}: {name} or its manifest is missing')
            continue

        manifest = json.loads(manifest_path.read_text(encoding='utf-8'))
        if manifest['sha256'] != sha256(binary):
            problems.append(f'{rid}: {name} is not the file its manifest hashes (rebuild with build.py --rid {rid})')
        source = ROOT / manifest['source']['file']
        if manifest['source']['sha256'] != sha256(source):
            problems.append(f'{rid}: {manifest["source"]["file"]} changed after the binary was built (rebuild with build.py --rid {rid})')
        found = identify(binary.read_bytes()[:65536])
        if found != (file_format, {architecture}):
            problems.append(f'{rid}: {name} is {found}, expected {file_format} for {architecture}')
        if manifest['architectures'] != [architecture]:
            problems.append(f'{rid}: the manifest names {manifest["architectures"]}, expected {[architecture]}')
        if os.name != 'nt' and not os.access(binary, os.X_OK):
            problems.append(f'{rid}: {name} is not executable')
    return problems


def main():
    problems = verify()
    for problem in problems:
        print('error:', problem, file=sys.stderr)
    if not problems:
        print(f'native/cef-host: {len(EXPECTED)} runtimes verified')
    return 1 if problems else 0


if __name__ == '__main__':
    sys.exit(main())
