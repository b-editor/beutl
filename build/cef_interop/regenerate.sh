#!/bin/sh
# Regenerates src/Beutl.CefWorker/Interop/CefStructs.g.cs from the C API headers of the CEF build that the worker is pinned to
# (src/Beutl.Html/CefPin.cs).
#
#   build/cef_interop/regenerate.sh <folder that holds include/capi> [output file]
#
# The folder is a CEF distribution or checkout of the pinned version. Needs clang and python3. The layout is the one clang
# computes for the machine it runs on; the structs used here have the same layout on every 64-bit platform the worker
# supports, so any of them will do. The version is part of the header comment, so a bump of the pin shows in the diff.
set -eu

here=$(cd "$(dirname "$0")" && pwd)
cef=${1:?usage: regenerate.sh <folder that holds include/capi> [output file]}
out=${2:-"$here/../../src/Beutl.CefWorker/Interop/CefStructs.g.cs"}
version=$(sed -n 's/.*const string Version *= *"\([^"]*\)".*/\1/p' "$here/../../src/Beutl.Html/CefPin.cs" | head -n 1)
api=$(sed -n 's/.*const int ApiVersion *= *\([0-9][0-9]*\).*/\1/p' "$here/../../src/Beutl.Html/CefPin.cs" | head -n 1)

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

sed 's|^\(.*\)$|#include "include/capi/\1"|' "$here/headers.txt" > "$tmp/all.c"
clang -Xclang -ast-dump=json -fsyntax-only -DCEF_API_VERSION="$api" -I "$cef" "$tmp/all.c" > "$tmp/ast.json"
python3 "$here/gen.py" "$tmp/ast.json" "$out" Beutl.CefWorker.Interop "$here/roots.txt" \
    "CEF ${version%%+*}, CEF_API_VERSION $api, clang layout on $(uname -s) $(uname -m)"
