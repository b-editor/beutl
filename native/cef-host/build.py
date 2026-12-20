#!/usr/bin/env python3
"""Build the native helpers the HTML worker starts Chromium's sandbox with, and write their manifests.

    python3 native/cef-host/build.py --rid linux-x64
    python3 native/cef-host/build.py --rid win-x64      # in a Visual Studio developer shell for x64

Build on a machine of the operating system of the RID (the workflow does), with the compiler of the architecture in the
path: the Linux helpers do not cross-compile, the Windows DLLs do between x64 and arm64 (a developer shell for arm64). The
output is runtimes/<rid>/native/<file> and manifest.json beside it, which verify.py checks.
"""
import argparse
import base64
import hashlib
import io
import json
import os
import platform
import shutil
import subprocess
import sys
import tempfile
import urllib.request
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT.parents[1] / 'build'))
from verify_native_architecture import identify

LINUX_SOURCE = 'linux/beutl-cef-helper.c'
LINUX_OUTPUT = 'Beutl.CefWorker.Helper'
WINDOWS_SOURCE = 'windows/beutl-cef-host.cpp'
WINDOWS_OUTPUT = 'Beutl.CefWorker.Host.dll'

# The operating system, the architecture, the machines that can build a Linux one, the source and the file it makes.
TARGETS = {
    'linux-x64': ('Linux', 'x64', {'x86_64', 'amd64'}, LINUX_SOURCE, LINUX_OUTPUT, 'ELF'),
    'linux-arm64': ('Linux', 'arm64', {'aarch64', 'arm64'}, LINUX_SOURCE, LINUX_OUTPUT, 'ELF'),
    'win-x64': ('Windows', 'x64', None, WINDOWS_SOURCE, WINDOWS_OUTPUT, 'PE'),
    'win-arm64': ('Windows', 'arm64', None, WINDOWS_SOURCE, WINDOWS_OUTPUT, 'PE'),
}

# The headers and the static library of nethost, which the Windows DLL uses to find hostfxr as an application host does. They
# come from the apphost pack of NuGet, pinned by version and hash in windows/nethost.json.
NETHOST_FILES = ['nethost.h', 'hostfxr.h', 'coreclr_delegates.h', 'host_error_codes.h', 'libnethost.lib']


def sha256(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def source_sha256(path):
    """The hash of a source file with its line ends as LF. A checkout on Windows may have CRLF (core.autocrlf), and the manifest has
    to name the same hash on every machine."""
    return hashlib.sha256(Path(path).read_bytes().replace(b'\r\n', b'\n')).hexdigest()


def fetch_nethost(rid):
    """The folder with the nethost files of the pinned apphost pack for the RID, downloaded once and checked against its hash."""
    pin = json.loads((ROOT / 'windows' / 'nethost.json').read_text(encoding='utf-8'))
    package = pin['packages'][rid]
    folder = ROOT / '.nethost' / f'{rid}-{pin["version"]}'
    if all((folder / name).is_file() for name in NETHOST_FILES):
        return folder

    url = f'https://api.nuget.org/v3-flatcontainer/{package["id"]}/{pin["version"]}/{package["id"]}.{pin["version"]}.nupkg'
    with urllib.request.urlopen(url, timeout=120) as response:
        data = response.read()
    digest = base64.b64encode(hashlib.sha512(data).digest()).decode()
    if digest != package['sha512']:
        raise SystemExit(f'{url} is not the package pinned in windows/nethost.json (sha512 {digest}).')

    folder.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        for name in NETHOST_FILES:
            (folder / name).write_bytes(archive.read(f'runtimes/{rid}/native/{name}'))
    return folder


def nethost_record(rid, override):
    """What a manifest says about the nethost files its DLL was linked against: the pinned package, or, for files that the command
    line supplied, that they were and the hash of the library. verify.py accepts only the pinned package, so a DLL built with
    other files cannot be checked in unnoticed."""
    if override:
        return {'override': True, 'libnethost.lib': sha256(Path(override) / 'libnethost.lib')}

    pin = json.loads((ROOT / 'windows' / 'nethost.json').read_text(encoding='utf-8'))
    return {'package': pin['packages'][rid]['id'], 'version': pin['version']}


def build_linux(rid, architecture, machines, output):
    if platform.system() != 'Linux' or platform.machine().lower() not in machines:
        raise SystemExit(f'{rid} has to be built on a Linux {architecture} machine, not {platform.system()} {platform.machine()}.')

    compiler = os.environ.get('CC') or shutil.which('gcc') or shutil.which('cc')
    if compiler is None:
        raise SystemExit('No C compiler: install gcc, or set CC.')

    # Hardened and reproducible: position independent, stack protector, relro and bind-now, no build paths in the file, and
    # stripped, as it is a program the sandbox's own processes are made from.
    subprocess.run([
        compiler, '-std=gnu11', '-O2', '-Wall', '-Wextra', '-Werror',
        '-fPIE', '-pie', '-fstack-protector-strong', '-D_FORTIFY_SOURCE=2',
        '-ffile-prefix-map=' + str(ROOT) + '=.',
        '-Wl,-z,relro,-z,now', '-Wl,--build-id=none', '-s',
        '-o', str(output), str(ROOT / LINUX_SOURCE),
    ], check=True)
    output.chmod(0o755)
    version = subprocess.run([compiler, '--version'], capture_output=True, text=True).stdout.splitlines()[0]
    return {'compiler': version}


def build_windows(rid, architecture, output, nethost):
    if platform.system() != 'Windows':
        raise SystemExit(f'{rid} has to be built on Windows, in a Visual Studio developer shell for {architecture}.')

    compiler = shutil.which('cl')
    if compiler is None:
        raise SystemExit(f'cl.exe is not on the path: run this in a Visual Studio developer shell for {architecture}.')
    target = os.environ.get('VSCMD_ARG_TGT_ARCH')
    if target is not None and target != architecture:
        raise SystemExit(f'The developer shell targets {target}, not {architecture}.')

    folder = Path(nethost) if nethost else fetch_nethost(rid)
    with tempfile.TemporaryDirectory(prefix='cef-host-') as work:
        # Position independent, control flow guard, no debug information (so no build path in the file) and a hash for the
        # time stamp: the same compiler makes the same file. The C runtime is linked in, so no redistributable is needed, and
        # the DLL imports nothing but kernel32 and advapi32 (the registry, where nethost looks for .NET), which every process
        # of a page has loaded anyway.
        subprocess.run([
            'cl', '/nologo', '/std:c++17', '/O2', '/Gy', '/MT', '/W4', '/WX', '/EHsc', '/GS', '/guard:cf',
            '/DUNICODE', '/D_UNICODE', f'/I{folder}', f'/Fo{work}\\', '/LD', str(ROOT / WINDOWS_SOURCE),
            f'/Fe{output}',
            '/link', '/nologo', f'/IMPLIB:{work}\\host.lib', '/DEBUG:NONE', '/Brepro', '/DYNAMICBASE', '/NXCOMPAT', '/HIGHENTROPYVA',
            '/guard:cf', '/OPT:REF', '/OPT:ICF',
            str(folder / 'libnethost.lib'), 'advapi32.lib',
        ], check=True)

    banner = subprocess.run(['cl'], capture_output=True, encoding='utf-8', errors='replace').stderr.splitlines()[0]
    return {'compiler': banner, 'nethost': nethost_record(rid, nethost)}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--rid', choices=sorted(TARGETS), required=True)
    parser.add_argument('--output', type=Path, default=ROOT / 'runtimes')
    parser.add_argument('--nethost', help='a folder with the nethost files, instead of the pinned package (Windows)')
    args = parser.parse_args()

    system, architecture, machines, source, name, file_format = TARGETS[args.rid]
    folder = args.output / args.rid / 'native'
    folder.mkdir(parents=True, exist_ok=True)
    output = folder / name
    if system == 'Linux':
        extra = build_linux(args.rid, architecture, machines, output)
    else:
        extra = build_windows(args.rid, architecture, output, args.nethost)

    found = identify(output.read_bytes()[:65536])
    if found != (file_format, {architecture}):
        raise SystemExit(f'{name} is {found}, not a {file_format} file for {architecture}.')

    manifest = {
        'sha256': sha256(output),
        'architectures': [architecture],
        'source': {'file': source, 'sha256': source_sha256(ROOT / source)},
        **extra,
    }
    # LF on every system: a manifest written on Windows would otherwise differ from the one in the repository.
    (folder / 'manifest.json').write_text(json.dumps(manifest, indent=2) + '\n', encoding='utf-8', newline='\n')
    print(f'{output}: {manifest["sha256"]} ({extra["compiler"]})')


if __name__ == '__main__':
    main()
