"""List the test outputs that the archive for one group of CI shards holds, for tar."""

import argparse
import json
from pathlib import Path
import shutil
import sys

from ci_tests import FAMILIES, test_projects


ARCHIVES = {assembly: family for family, (assembly, _) in FAMILIES.items()}


def archive_group(project):
    return ARCHIVES.get(project.stem, "other")


def compatible_rids(graph, rid):
    compatible = set()

    def visit(current):
        if current in compatible:
            return
        compatible.add(current)
        for parent in graph[current].get("#import", []):
            visit(parent)

    visit(rid)
    return compatible


def prepare_outputs(root, compatible, group):
    # The groups are archived side by side, so leave the tools that they share as they are.
    tools = root / ".ci-tools"
    outputs = [project.parent / "bin" / "Debug" / "net11.0" for project in test_projects(root)
               if archive_group(project) == group]
    for output in [tools, *outputs]:
        if not output.is_dir():
            raise FileNotFoundError(f"Shared build is missing {output}")
    for output in outputs:
        for runtimes in output.rglob("runtimes"):
            for runtime in runtimes.iterdir():
                if runtime.is_dir() and runtime.name not in compatible:
                    shutil.rmtree(runtime)
    return [tools, *outputs]


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runtime-graph", type=Path, required=True)
    parser.add_argument("--rid", required=True)
    parser.add_argument("--group", choices=[*FAMILIES, "other"], required=True)
    arguments = parser.parse_args()
    root = Path(__file__).resolve().parents[2]
    graph = json.loads(arguments.runtime_graph.read_text())["runtimes"]
    outputs = prepare_outputs(root, compatible_rids(graph, arguments.rid), arguments.group)
    for output in outputs:
        sys.stdout.buffer.write(str(output.relative_to(root)).encode() + b"\0")
