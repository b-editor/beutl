#!/usr/bin/env python3
"""Build the native helpers the HTML worker starts Chromium's sandbox with, and write their manifests.

    python3 native/cef-host/build.py --rid linux-x64

Build on a machine of the architecture of the RID (the workflow does); nothing here cross-compiles. The output is
runtimes/<rid>/native/<file> and manifest.json beside it, which verify.py checks.
"""
import argparse
import hashlib
import json
import os
import platform
import shutil
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT.parents[1] / 'build'))
from verify_native_architecture import identify

LINUX_SOURCE = 'linux/beutl-cef-helper.c'
LINUX_OUTPUT = 'Beutl.CefWorker.Helper'
ARCHITECTURES = {'linux-x64': ('x64', {'x86_64', 'amd64'}), 'linux-arm64': ('arm64', {'aarch64', 'arm64'})}


def sha256(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--rid', choices=sorted(ARCHITECTURES), required=True)
    parser.add_argument('--output', type=Path, default=ROOT / 'runtimes')
    args = parser.parse_args()

    architecture, machines = ARCHITECTURES[args.rid]
    if platform.system() != 'Linux' or platform.machine().lower() not in machines:
        raise SystemExit(f'{args.rid} has to be built on a Linux {architecture} machine, not {platform.system()} {platform.machine()}.')

    compiler = os.environ.get('CC') or shutil.which('gcc') or shutil.which('cc')
    if compiler is None:
        raise SystemExit('No C compiler: install gcc, or set CC.')

    folder = args.output / args.rid / 'native'
    folder.mkdir(parents=True, exist_ok=True)
    output = folder / LINUX_OUTPUT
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

    found = identify(output.read_bytes()[:65536])
    if found != ('ELF', {architecture}):
        raise SystemExit(f'The helper is {found}, not an ELF file for {architecture}.')

    version = subprocess.run([compiler, '--version'], capture_output=True, text=True).stdout.splitlines()[0]
    manifest = {
        'sha256': sha256(output),
        'architectures': [architecture],
        'source': {'file': LINUX_SOURCE, 'sha256': sha256(ROOT / LINUX_SOURCE)},
        'compiler': version,
    }
    (folder / 'manifest.json').write_text(json.dumps(manifest, indent=2) + '\n', encoding='utf-8')
    print(f'{output}: {manifest["sha256"]} ({version})')


if __name__ == '__main__':
    main()
