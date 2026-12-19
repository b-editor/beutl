#!/usr/bin/env python3
"""Generates the C# declarations of the CEF C API structs that the worker uses.

Input is clang's JSON AST of the CEF `include/capi` headers (see regenerate.sh); output is one C# file
holding `unsafe struct` declarations whose layout is the one clang computes for the platform it ran on.
Function pointers keep their full signature, so the call sites need no casts.
"""
import json
import re
import sys

ast_path, out_path, namespace = sys.argv[1], sys.argv[2], sys.argv[3]
roots = [r.strip() for r in open(sys.argv[4]).read().split() if r.strip()]
header = sys.argv[5] if len(sys.argv) > 5 else ""

ast = json.load(open(ast_path))

typedefs = {}      # name -> qualType
records = {}       # record tag name (e.g. _cef_app_t) -> list of (field name, qualType)
enums = set()      # enum tag names
typedef_to_record = {}  # typedef name -> record tag
record_to_typedef = {}  # record tag -> typedef name


def collect(node):
    for item in node.get("inner", []):
        kind = item.get("kind")
        if kind == "TypedefDecl":
            typedefs[item["name"]] = item["type"]["qualType"]
        elif kind == "RecordDecl" and item.get("completeDefinition") and "name" in item:
            fields = []
            for f in item.get("inner", []):
                if f.get("kind") == "FieldDecl":
                    fields.append((f["name"], f["type"]["qualType"]))
                elif f.get("kind") in ("RecordDecl", "EnumDecl"):
                    pass
            records[item["name"]] = fields
        elif kind == "EnumDecl" and "name" in item:
            enums.add(item["name"])


collect(ast)
def chase(name):
    seen = 0
    q = typedefs.get(name)
    while q is not None and seen < 20:
        m = re.match(r"^struct (\w+)$", q)
        if m:
            return m.group(1)
        q = typedefs.get(q)
        seen += 1
    return None


for name in typedefs:
    rec = chase(name)
    if rec:
        typedef_to_record[name] = rec
for name in roots:
    if name in typedef_to_record:
        record_to_typedef[typedef_to_record[name]] = name
for name, rec in typedef_to_record.items():
    record_to_typedef.setdefault(rec, name)

BUILTIN = {
    "void": "void",
    "char": "byte",
    "signed char": "sbyte",
    "unsigned char": "byte",
    "short": "short",
    "unsigned short": "ushort",
    "int": "int",
    "unsigned int": "uint",
    "long": "nint",
    "unsigned long": "nuint",
    "long long": "long",
    "unsigned long long": "ulong",
    "float": "float",
    "double": "double",
    "size_t": "nuint",
    # The fixed-width types are named before their aliases are followed: a C library makes int64_t a long (glibc does), which is
    # nint here, and CEF's callbacks are written with long.
    "int64_t": "long",
    "uint64_t": "ulong",
    "char16_t": "char",
    "wchar_t": "int",
    "_Bool": "byte",
    "bool": "byte",
}


def resolve_chain(q):
    return q

def split_params(s):
    out, depth, cur = [], 0, ""
    for ch in s:
        if ch == "(":
            depth += 1
        elif ch == ")":
            depth -= 1
        if ch == "," and depth == 0:
            out.append(cur.strip())
            cur = ""
        else:
            cur += ch
    if cur.strip():
        out.append(cur.strip())
    return out


typed = set()       # structs whose pointers are typed in the output
by_value = set()    # structs embedded by value in a selected struct


def map_type(q, context, collect_only=False):
    q = q.strip()
    # A calling convention that the target has (__stdcall of CEF_CALLBACK on 32-bit Windows) is printed after the function type;
    # every callback is called with the one convention the 64-bit targets have.
    q = re.sub(r"\s*__attribute__\(\(.*?\)\)\s*$", "", q)
    m = re.match(r"^(.*?)\s*\(\*\)\s*\((.*)\)$", q)
    if m:
        ret = map_type(m.group(1), context, collect_only)
        params_s = m.group(2).strip()
        params = [] if params_s in ("", "void") else [map_type(p, context, collect_only) for p in split_params(params_s)]
        return "delegate* unmanaged[Cdecl]<" + ", ".join(params + [ret]) + ">"
    if re.search(r"\[\d*\]$", q):
        raise Exception(f"array type {q} in {context}")
    q = re.sub(r"\b(const|volatile|restrict)\b", "", q)
    q = re.sub(r"\s+", " ", q).strip()
    stars = 0
    while q.endswith("*"):
        stars += 1
        q = q[:-1].strip()
    base = q
    if base.startswith("struct "):
        kind, name = "struct", base[7:]
    elif base.startswith("enum "):
        kind, name = "enum", base[5:]
    elif base in BUILTIN:
        kind, name = "builtin", base
    elif base in typedefs:
        if base in typedef_to_record:
            kind, name = "struct", typedef_to_record[base]
        else:
            return map_type(typedefs[base] + " *" * stars, context, collect_only)
    else:
        raise Exception(f"unknown type '{q}' in {context}")

    if kind == "builtin":
        mapped = BUILTIN[name]
    elif kind == "enum":
        mapped = "int"
    else:
        td = record_to_typedef.get(name, name)
        if stars == 0:
            by_value.add(td)
            return td
        mapped = td if (collect_only or td in typed) else "void"
    return mapped + "*" * stars


def fields_of(td):
    rec = typedef_to_record.get(td)
    if rec is None or rec not in records:
        raise Exception(f"no complete record for {td}")
    return records[rec]


# Pass 1: the closure of what is embedded by value.
typed.update(roots)
pending = list(roots)
seen = set()
while pending:
    td = pending.pop()
    if td in seen:
        continue
    seen.add(td)
    for fname, ftype in fields_of(td):
        before = set(by_value)
        map_type(ftype, f"{td}.{fname}", collect_only=True)
        for dep in by_value - before:
            typed.add(dep)
            pending.append(dep)
        for dep in by_value:
            if dep not in seen and dep not in pending:
                typed.add(dep)
                pending.append(dep)

out = []
out.append("// <auto-generated>")
out.append("// Generated from the CEF C API headers by build/cef_interop/gen.py; do not edit by hand.")
if header:
    out.append("// " + header)
out.append("// </auto-generated>")
out.append("#pragma warning disable CS0649, CS0169, IDE1006, CA1051, CA1815, SA1307, CS8981")
out.append("using System.Runtime.InteropServices;")
out.append("")
out.append(f"namespace {namespace};")
out.append("")

for td in sorted(seen):
    out.append("[StructLayout(LayoutKind.Sequential)]")
    out.append(f"internal unsafe struct {td}")
    out.append("{")
    for fname, ftype in fields_of(td):
        mapped = map_type(ftype, f"{td}.{fname}")
        safe = fname
        if safe in ("object", "string", "base", "event", "params", "ref", "out", "in", "lock", "checked", "fixed", "namespace", "operator", "default", "internal", "char", "int", "long", "short", "byte", "float", "double", "decimal", "bool", "this", "is", "as", "class", "struct", "enum", "void", "new", "null", "true", "false", "sizeof", "typeof", "unsafe", "delegate", "const", "static", "readonly", "virtual", "abstract", "override", "extern", "sealed", "volatile", "implicit", "explicit", "interface", "foreach", "switch", "case", "break", "continue", "goto", "return", "throw", "try", "catch", "finally", "while", "do", "for", "if", "else", "using", "uint", "ulong", "ushort", "sbyte", "object", "stackalloc"):
            safe = "@" + safe
        out.append(f"    public {mapped} {safe};")
    out.append("}")
    out.append("")

# A new .cs file of the repository starts with a byte order mark.
open(out_path, "w", encoding="utf-8-sig").write("\n".join(out) + "\n")
print(f"{len(seen)} structs", file=sys.stderr)
