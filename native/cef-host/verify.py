#!/usr/bin/env python3
"""Check the committed native helpers against their manifests.

    python3 native/cef-host/verify.py

Fails when a helper's source changed without new binaries, when a binary is not the one its manifest names, or when it is
not a program of the architecture its folder says (or is not executable, which a package would carry on). A Windows DLL
also has to be the one built against the nethost package that windows/nethost.json pins.
"""
import hashlib
import json
import os
import struct
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT.parents[1] / 'build'))
from verify_native_architecture import identify

# What each runtime folder holds: the file, the format and the architecture it must have.
EXPECTED = {
    'linux-x64': ('Beutl.CefWorker.Helper', 'ELF', 'x64'),
    'linux-arm64': ('Beutl.CefWorker.Helper', 'ELF', 'arm64'),
    'win-x64': ('Beutl.CefWorker.Host.dll', 'PE', 'x64'),
    'win-arm64': ('Beutl.CefWorker.Host.dll', 'PE', 'arm64'),
}


# What a Windows DLL may import: it is loaded in every process of a page, the sandboxed ones included, so it takes nothing but
# what each of them has loaded anyway.
ALLOWED_PE_IMPORTS = {'kernel32.dll', 'advapi32.dll'}


def sha256(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def source_sha256(path):
    """The hash of a source file with its line ends as LF, as build.py records it, whatever the checkout has."""
    return hashlib.sha256(Path(path).read_bytes().replace(b'\r\n', b'\n')).hexdigest()


def pe_imports(data):
    """The names, in lower case, of the DLLs a PE file imports when it is loaded."""
    header = struct.unpack_from('<I', data, 0x3C)[0]
    count, = struct.unpack_from('<H', data, header + 6)
    optional_size, = struct.unpack_from('<H', data, header + 20)
    optional = header + 24
    magic, = struct.unpack_from('<H', data, optional)
    directories = optional + (112 if magic == 0x20B else 96)
    table, _ = struct.unpack_from('<II', data, directories + 8)  # the second directory is the import table
    if table == 0:
        return set()

    sections = optional + optional_size

    def offset(rva):
        for index in range(count):
            _, size, address, raw_size, raw = struct.unpack_from('<8sIIII', data, sections + 40 * index)
            if address <= rva < address + max(size, raw_size):
                return raw + rva - address
        raise ValueError(f'rva {rva:#x} is in no section')

    names = set()
    position = offset(table)
    while True:
        _, _, _, name, _ = struct.unpack_from('<IIIII', data, position)
        if name == 0:
            return names
        start = offset(name)
        names.add(data[start:data.index(b'\0', start)].decode('ascii').lower())
        position += 20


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
        if manifest['source']['sha256'] != source_sha256(source):
            problems.append(f'{rid}: {manifest["source"]["file"]} changed after the binary was built (rebuild with build.py --rid {rid})')
        found = identify(binary.read_bytes()[:65536])
        if found != (file_format, {architecture}):
            problems.append(f'{rid}: {name} is {found}, expected {file_format} for {architecture}')
        if manifest['architectures'] != [architecture]:
            problems.append(f'{rid}: the manifest names {manifest["architectures"]}, expected {[architecture]}')
        if file_format == 'ELF' and os.name != 'nt' and not os.access(binary, os.X_OK):
            problems.append(f'{rid}: {name} is not executable')
        if file_format == 'PE':
            extra = pe_imports(binary.read_bytes()) - ALLOWED_PE_IMPORTS
            if extra:
                problems.append(f'{rid}: {name} imports {sorted(extra)}, which a process of a page may not have to load (allowed: {sorted(ALLOWED_PE_IMPORTS)})')
            pin = json.loads((ROOT / 'windows' / 'nethost.json').read_text(encoding='utf-8'))
            built = manifest.get('nethost', {})
            if built.get('package') != pin['packages'][rid]['id'] or built.get('version') != pin['version']:
                problems.append(f'{rid}: {name} was built against {built}, windows/nethost.json pins {pin["packages"][rid]["id"]} {pin["version"]} (rebuild with build.py --rid {rid})')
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
