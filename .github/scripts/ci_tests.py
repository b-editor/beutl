"""Run exhaustive, disjoint CI shards against the shared Debug build.

A shard is one runner. It starts HOSTS test hosts side by side, and each host takes a share of one test assembly.
plan() makes the shares about equally long, by the seconds that test_seconds.json holds for the names of the tests.
"""

import argparse
from collections import Counter, defaultdict
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import re
import shlex
from statistics import mean
import subprocess
import sys
import threading
import time
from typing import NamedTuple
import xml.etree.ElementTree as ET

# A standard runner has four cores, and a test mostly keeps one of them busy.
HOSTS = 4
# The test assemblies that are shared between hosts, and the runners each gets.
FAMILIES = {
    "unit": ("Beutl.UnitTests", 4),
    "ui": ("Beutl.HeadlessUITests", 7),
    "graphics3d": ("Beutl.Graphics3DTests", 2),
    "toolkit": ("Beutl.AgentToolkit.Tests", 1),
}
# Every unit and Graphics3D test runs a second time under Vulkan validation, without coverage.
VALIDATION_RUNNERS = {"unit": 2, "graphics3d": 2}
# Written by --measure. A stale file only makes the shards less even: a name that it does not list goes to the
# host that has the longest listed beginning of it.
SECONDS_FILE = Path(__file__).with_name("test_seconds.json")
# The job that runs the Graphics3D tests on an ARM64 runner of its own, with its own build.
LINUX_ARM64 = "linux-arm64"
SHARD_NAME = re.compile(rf"((?:validation-)?(?:{'|'.join(FAMILIES)}))-\d+")


class Shard(NamedTuple):
    family: str
    # The archive of the compile job that holds the assemblies.
    binaries: str
    # None for the shard of every assembly without a family.
    assembly: str | None
    index: int = 0
    runners: int = 1
    validation: bool = False


def shards():
    """Returns the shards by name."""
    result = {}
    for binaries, (assembly, runners) in FAMILIES.items():
        for index in range(runners):
            result[f"{binaries}-{index + 1}"] = Shard(binaries, binaries, assembly, index, runners)
    result["other"] = Shard("other", "other", None)
    for binaries, runners in VALIDATION_RUNNERS.items():
        for index in range(runners):
            family = f"validation-{binaries}"
            result[f"{family}-{index + 1}"] = Shard(
                family, binaries, FAMILIES[binaries][0], index, runners, validation=True)
    result[LINUX_ARM64] = Shard("graphics3d", "graphics3d", FAMILIES["graphics3d"][0])
    return result


def matrix():
    """Returns the shards that share the build of the compile job. The workflow has no list of its own to forget one in."""
    return {"include": [{"suite": name, "binaries": shard.binaries, "validation": shard.validation,
                         # These assemblies may start the FFmpeg worker, which needs the FFmpeg 8 libraries.
                         "ffmpeg": shard.family in {"toolkit", "other"}}
                        for name, shard in shards().items() if name != LINUX_ARM64]}


def listed_seconds(family):
    """Returns the seconds of the names that test_seconds.json lists for a family.

    Whatever the file holds, they include the empty beginning of a class, and that of a method in each class that is cut
    into methods. Those catch the tests that the file does not know.
    """
    table = json.loads(SECONDS_FILE.read_text(encoding="utf-8")).get(family, {})
    return {"": 0} | {name.partition("::")[0] + "::": 0 for name in table if "::" in name} | table


def balance(seconds, parts):
    """Deals the names out to parts, longest first, each to the part with the least work so far."""
    result = [{} for _ in range(parts)]
    for name in sorted(seconds, key=lambda name: (-seconds[name], name)):
        # The floor spreads names without a time of their own, where new tests will land.
        min(result, key=lambda part: sum(part.values()))[name] = max(seconds[name], 0.5)
    return result


def plan(seconds, runners):
    """Returns the names of each host of each runner. "Class::Method" stands for a part of a long class."""
    return [[sorted(host) for host in balance(runner, HOSTS) if host] for runner in balance(seconds, runners)]


def literal(text):
    # Without backslashes, which NUnit's filter language would take for its own escapes.
    return re.sub(r"\W", lambda match: f"[{match[0]}]", text)


def name_pattern(owned, listed):
    """Returns a regex for the names whose longest beginning in listed is one of owned."""
    alternatives = []
    for start in sorted(owned):
        others = [name for name in listed if name not in owned and name.startswith(start)]
        # The shortest of them also rule out the longer ones.
        others = [name for name in others if not any(name != other and name.startswith(other) for other in others)]
        ends = "|".join(literal(name[len(start):]) for name in sorted(others))
        alternatives.append(literal(start) + (f"(?!{ends})" if ends else ""))
    return f"(?:{'|'.join(alternatives)})"


def where(names, listed):
    """Returns the NUnit filter that selects the tests of a host's names and leaves the other listed names out."""
    long_classes = {name.partition("::")[0] for name in listed if "::" in name}
    classes = {name for name in listed if "::" not in name} | long_classes

    def in_class(owned):
        # NUnit selects a whole namespace when the filter matches its SetUpFixture. All of ours have this name.
        return f"class =~ '^(?!.*[.]AssemblySetUp$){name_pattern(owned, classes)}'"

    owned = {name for name in names if "::" not in name}
    terms = [in_class(owned)] if owned else []
    for long_class in sorted(long_classes):
        methods, owned = ({name.partition("::")[2] for name in group if name.startswith(long_class + "::")}
                          for group in (listed, names))
        if owned:
            terms.append(f"({in_class({long_class})} and method =~ '^{name_pattern(owned, methods)}')")
    return " or ".join(terms)


# The skip reasons FFmpeg-backed tests give when the FFmpeg 8 libraries or the worker are missing,
# for example "FFmpeg native libraries are not available." or "FFmpeg natives unavailable (...)".
FFMPEG_MISSING = re.compile(
    r"\bFFmpeg (?:native|natives|shared librar|worker)\w*\b.*\b(?:unavailable|not available|not present)\b",
    re.IGNORECASE)
# NUnit puts the kind of fixture method before a reason raised in one, as in "OneTimeSetUp: " or "SetUp : ",
# and a setup that a one-time setup calls gets both: "OneTimeSetUp: SetUp : ".
FIXTURE_METHOD = r"^(?:(?:OneTime)?(?:SetUp|TearDown)\s*:\s*)*"
# tests/TestGpu.cs starts the reason of every GPU skip with one of these. A test that needs any Vulkan
# device, SwiftShader included, skips with the first when none can be created; a test that holds only on
# a hardware GPU skips with the second on SwiftShader or another CPU implementation.
GPU_MISSING = re.compile(FIXTURE_METHOD + r"No GPU device:")
HARDWARE_GPU_ONLY = re.compile(FIXTURE_METHOD + r"Needs a hardware GPU:")
# A job declares what it provides by setting one of these to 1 or true. There, a test that skipped
# because it is missing means broken provisioning, and the shard fails. Other skips are only counted.
REQUIREMENTS = {
    "BEUTL_REQUIRE_GPU": ("no GPU device was available", GPU_MISSING),
    "BEUTL_REQUIRE_FFMPEG": ("FFmpeg is missing", FFMPEG_MISSING),
}
# Skips counted under one reason, however each test words the details.
REASON_GROUPS = [
    ("No GPU device", GPU_MISSING),
    ("Needs a hardware GPU", HARDWARE_GPU_ONLY),
    ("FFmpeg is missing", FFMPEG_MISSING),
]
REASON_LENGTH = 160
# The hosts of a shard finish on their own threads; the output and the report of each are written in one piece.
REPORT_LOCK = threading.Lock()


def test_projects(root):
    # Follow the solution, including newly added test projects, and omit benchmarks/helpers.
    for item in ET.parse(root / "Beutl.slnx").iter("Project"):
        project = root / item.attrib["Path"].replace("\\", "/")
        if any((prop.text or "").strip().lower() == "true"
               for prop in ET.parse(project).iter("IsTestProject")):
            yield project


def assemblies(root, shard):
    names = [shard.assembly] if shard.assembly else [
        project.stem for project in test_projects(root)
        if project.stem not in {assembly for assembly, _ in FAMILIES.values()}]
    return [root / "tests" / name / "bin" / "Debug" / "net11.0" / f"{name}.dll" for name in names]


def host_command(assembly, results, expression):
    command = [
        "dotnet", "test", str(assembly), "--test-adapter-path", str(assembly.parent),
        "--logger", "trx", "--results-directory", str(results),
        "--blame-hang", "--blame-hang-timeout", "5m", "--blame-hang-dump-type", "mini",
        "--blame-crash", "--blame-crash-dump-type", "mini",
    ]
    if expression:
        # DLL execution can pass discovery's selected tests back as a VSTest list.
        # Disable the adapter's 2,000-case cutoff on that list as well, so large
        # shares stay filtered. Explicit/manual capture fixtures stay excluded.
        command.extend([
            "--", "NUnit.Where=" + expression, "NUnit.ExplicitMode=None",
            "NUnit.AssemblySelectLimit=2147483647",
        ])
    return command


def coverage_command(root, assembly, report, target):
    """Returns the command that instruments the assemblies next to assembly once and runs target against them.

    The collector of "dotnet test" would do both for each host, in a copy of the output directory of its own.
    """
    # coverlet.console reads no settings file; keep the one that local runs use as the only place for the settings.
    settings = {item.tag: (item.text or "").strip()
                for item in ET.parse(root / "coverlet.runsettings").find(".//DataCollector/Configuration")}
    command = [
        "dotnet", "exec", "--roll-forward", "Major", str(root / ".ci-tools" / "coverlet" / "coverlet.console.dll"),
        str(assembly),
        "--format", "cobertura", "--output", str(report), "--verbosity", "minimal",
        "--target", target[0], "--targetargs", subprocess.list2cmdline(target[1:]),
    ]
    for option, flag in {"IncludeTestAssembly": "--include-test-assembly", "SingleHit": "--single-hit"}.items():
        if settings.pop(option, "false").lower() == "true":
            command.append(flag)
    for pattern in settings.pop("ExcludeByFile", "").split(","):
        if pattern:
            command.extend(["--exclude-by-file", pattern])
    if settings:
        raise ValueError(f"coverlet.runsettings has settings that this script does not pass on: {', '.join(settings)}")
    return command


def test_count(path):
    counters = ET.parse(path).find(".//{*}Counters")
    return 0 if counters is None else int(counters.attrib["total"])


def not_executed(paths):
    """Returns how many results the TRX files hold, and the name and skip message of each one not executed."""
    total, skipped = 0, []
    for path in paths:
        for result in ET.parse(path).iterfind(".//{*}UnitTestResult"):
            total += 1
            if result.attrib.get("outcome") == "NotExecuted":
                message = result.find("{*}Output/{*}ErrorInfo/{*}Message")
                skipped.append((result.attrib["testName"], "" if message is None else message.text or ""))
    return total, skipped


def skip_reason(message):
    """Returns the reason a skip is counted under, so that tests skipped for one reason are counted together."""
    for label, pattern in REASON_GROUPS:
        if pattern.search(message):
            return label
    lines = re.sub(FIXTURE_METHOD, "", message.strip()).splitlines()
    reason = " ".join(lines[0].split()) if lines else ""
    if len(reason) > REASON_LENGTH:
        reason = reason[:REASON_LENGTH - 1].rstrip() + "\u2026"
    return reason or "(no reason given)"


def markdown(text):
    # Reasons are test-authored text; keep them from adding table cells, markup or HTML to the summary.
    return re.sub(r"([\\`*_\[\]<>|~&])", r"\\\1", text)


def report_skips(label, paths):
    """Prints how many tests did not execute, by reason, and checks the capabilities the job declared.

    A skipped test still counts as a pass. The counts go to the log and, in GitHub Actions, to the job
    summary. Returns False when a test skipped because a capability the job declared was missing.
    """
    try:
        total, skipped = not_executed(paths)
    except ET.ParseError as error:
        # A test host that crashed can leave an incomplete file. Keep going with the other assemblies.
        print(f"::error::Could not read the test results of {label}: {error}", flush=True)
        return False
    counts = Counter(skip_reason(message) for _, message in skipped)
    rows = sorted(counts.items(), key=lambda row: (-row[1], row[0]))
    lines = [f"{label}: {len(skipped)} of {total} tests not executed"]
    lines += [f"{count:7}  {reason}" for reason, count in rows]
    errors = []
    for variable, (description, pattern) in REQUIREMENTS.items():
        if os.environ.get(variable, "").lower() not in {"1", "true"}:
            continue
        if names := [name for name, message in skipped if pattern.search(message)]:
            errors.append(f"::error::{variable} is set, but {len(names)} {label} tests skipped "
                          f"because {description}: {', '.join(names[:5])}")
    summary = [f"**{markdown(label)}**: {len(skipped)} of {total} tests not executed", ""]
    if rows:
        summary += ["| Tests | Reason |", "| ---: | --- |"]
        summary += [f"| {count} | {markdown(reason)} |" for reason, count in rows]
        summary.append("")
    with REPORT_LOCK:
        print("\n".join(lines + errors), flush=True)
        if path := os.environ.get("GITHUB_STEP_SUMMARY"):
            with open(path, "a", encoding="utf-8") as file:
                file.write("\n".join(summary) + "\n")
    return not errors


def trx_assembly(path):
    # The storage attribute is lowercased; the code base keeps the assembly's own spelling.
    try:
        method = ET.parse(path).find(".//{*}TestDefinitions/{*}UnitTest/{*}TestMethod")
    except ET.ParseError:
        method = None  # report_skips reports the unreadable file under the file's name.
    return Path(method.attrib["codeBase"]).stem if method is not None and "codeBase" in method.attrib else path.stem


def check_results(directory):
    """Reports and checks the TRX files that test runs made without this script wrote to directory."""
    paths = sorted(directory.glob("*.trx"))
    if not paths:
        print(f"::error::No test results in {directory}", flush=True)
        return 1
    failed = False
    # Each dotnet test run writes one TRX file, so each file holds one assembly.
    for path in paths:
        label = trx_assembly(path)
        if not report_skips(label, [path]):
            failed = True
        elif test_count(path) == 0:
            # As in run(): dotnet test succeeds for a run that discovered no tests. Without definitions the
            # label is the file name, which the "Results File" line of that run shows.
            print(f"::error::No tests ran for {label}", flush=True)
            failed = True
    return 1 if failed else 0


def leave_out_methods(report):
    """Drops the lines that a coverage report lists by method. It lists the same ones by class, which is what Codecov reads."""
    text = report.read_text(encoding="utf-8")
    report.write_text(re.sub(r"\s*<methods>.*?</methods>", "", text, flags=re.DOTALL), encoding="utf-8")


def run_host(root, label, command, results):
    """Runs one test host and reports it in one piece. Returns how many tests it found, or None when it failed."""
    results.mkdir(parents=True, exist_ok=True)
    log = results / "host.log"
    started = time.monotonic()
    with open(log, "wb") as output:
        returncode = subprocess.run(command, cwd=root, stdout=output, stderr=subprocess.STDOUT, check=False).returncode
    with REPORT_LOCK:
        print(f"::group::{label}: {time.monotonic() - started:.0f} s, exit code {returncode}", flush=True)
        print(shlex.join(command))
        print(log.read_text(encoding="utf-8", errors="replace"))
        print("::endgroup::", flush=True)
    paths = sorted(results.glob("*.trx"))
    passed = report_skips(label, paths) and returncode == 0
    if returncode != 0:
        print(f"::error::{label} failed", flush=True)
    return sum(map(test_count, paths)) if passed else None


def run_hosts(root, name, assembly):
    """Runs the shard's tests of one assembly, each host in its own process, Beutl home and GPU context."""
    shard = shards()[name]
    seconds = listed_seconds(shard.family)
    shares = plan(seconds, shard.runners)[shard.index]

    def run_share(number):
        label = f"{name}/{assembly.stem}" + (f" host {number + 1}" if len(shares) > 1 else "")
        results = root / "TestResults" / name / assembly.stem / str(number + 1)
        expression = where(shares[number], seconds) if len(seconds) > 1 else None
        return run_host(root, label, host_command(assembly, results, expression), results)

    with ThreadPoolExecutor(max_workers=HOSTS) as executor:
        counts = list(executor.map(run_share, range(len(shares))))
    if None in counts:
        return 1
    # VSTest can return success for a filter matching no tests. A renamed class may leave one host without any,
    # but a shard must actually discover tests.
    if sum(counts) == 0:
        print(f"::error::No tests ran for {name}: {assembly.stem}", flush=True)
        return 1
    return 0


def run(root, name):
    shard = shards()[name]
    selected = assemblies(root, shard)
    if not selected:
        raise RuntimeError(f"No test assemblies for {name}")
    for assembly in selected:
        if not assembly.is_file():
            raise FileNotFoundError(f"Shared build is missing {assembly}")
    # The first .NET CLI invocation migrates NuGet state under a named mutex.
    # Initialize it once before child processes race to create its shared memory.
    subprocess.run(["dotnet", "help"], cwd=root, check=True, stdout=subprocess.DEVNULL)

    def run_assembly(assembly):
        if shard.validation:
            return run_hosts(root, name, assembly)
        report = root / "TestResults" / name / assembly.stem / "coverage.cobertura.xml"
        command = coverage_command(root, assembly, report, [sys.executable, __file__, name, "--assembly", str(assembly)])
        # The hosts write their coverage when they exit, which VSTest allows 100 ms for by default.
        environment = os.environ | {"VSTEST_TESTHOST_SHUTDOWN_TIMEOUT": "60000"}
        returncode = subprocess.run(command, cwd=root, env=environment, check=False).returncode
        if report.is_file():
            leave_out_methods(report)
        return returncode

    with ThreadPoolExecutor(max_workers=HOSTS) as executor:
        results = list(executor.map(run_assembly, selected))
    return 1 if any(results) else 0


def beginnings(seconds, grain, start=""):
    """Cuts names into groups with a common beginning that take about grain seconds at most."""
    if len(seconds) == 1:
        return dict(seconds)
    if sum(seconds.values()) <= grain:
        return {start: sum(seconds.values())}
    first, last = min(seconds), max(seconds)
    common = next(index for index, pair in enumerate(zip(first + "\0", last)) if pair[0] != pair[1])
    groups = defaultdict(dict)
    for name, value in seconds.items():
        groups[name[:common + 1]][name] = value
    result = {start: 0.0}
    for beginning, group in sorted(groups.items(), key=lambda item: sum(item[1].values())):
        # Leave the smallest groups together, which keeps the list short.
        if result[start] + sum(group.values()) <= grain / 2:
            result[start] += sum(group.values())
        else:
            result |= beginnings(group, grain, beginning)
    return result


def measured(directory):
    """Returns how many seconds each test method of one workflow run took, by family, class and name."""
    result = defaultdict(float)
    for path in sorted(directory.rglob("*.trx")):
        family = next((match[1] for part in path.parts if (match := SHARD_NAME.fullmatch(part))), None)
        if family is None:
            continue
        run_file = ET.parse(path)
        tests = {test.attrib["id"]: test.find("{*}TestMethod").attrib for test in run_file.iterfind(".//{*}UnitTest")}
        for test_result in run_file.iterfind(".//{*}UnitTestResult"):
            hours, minutes, seconds = test_result.attrib.get("duration", "0:0:0").split(":")
            test = tests[test_result.attrib["testId"]]
            result[family, test["className"], test["name"].partition("(")[0]] += (
                int(hours) * 3600 + int(minutes) * 60 + float(seconds))
    return result


def measure(directories):
    """Writes test_seconds.json from the TestDiagnostics artifacts of workflow runs, the newest run last.

    Some runners take half as long again as others for the same tests, which the mean of a few runs evens out.
    """
    runs = [measured(directory) for directory in directories]
    families = defaultdict(lambda: defaultdict(dict))
    # The tests that are left in the newest run.
    for test in runs[-1]:
        family, class_name, method = test
        families[family][class_name][method] = mean(run[test] for run in runs if test in run)
    table = {}
    for family, classes in sorted(families.items()):
        runners = next(shard.runners for shard in shards().values() if shard.family == family)
        totals = {name: sum(methods.values()) for name, methods in classes.items()}
        grain = sum(totals.values()) / (runners * HOSTS) / 4
        names = {}
        for name, seconds in beginnings(totals, grain).items():
            if name in classes and seconds > grain * 1.5:
                names |= {f"{name}::{method}": value
                          for method, value in beginnings(classes[name], grain).items()}
            else:
                names[name] = seconds
        table[family] = {name: round(seconds, 1) for name, seconds in sorted(names.items())}
        for number, hosts in enumerate(plan(table[family], runners), 1):
            print(f"{family}-{number}: " + ", ".join(
                f"{sum(table[family][name] for name in host):.0f} s" for host in hosts))
    SECONDS_FILE.write_text(json.dumps(table, indent=1) + "\n", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("shard", nargs="?", choices=[*shards()])
    parser.add_argument("--assembly", type=Path, help="run only the hosts of this assembly, without coverage")
    parser.add_argument("--matrix", action="store_true", help="print the shards as a workflow matrix")
    parser.add_argument("--measure", type=Path, nargs="+", metavar="DIRECTORY",
                        help="write test_seconds.json from the downloaded TestDiagnostics artifacts of runs, newest last")
    parser.add_argument("--check-results", type=Path, metavar="DIRECTORY",
                        help="report and check the TRX files of test runs made without this script")
    arguments = parser.parse_args()
    modes = [arguments.shard, arguments.matrix or None, arguments.measure, arguments.check_results]
    if sum(mode is not None for mode in modes) != 1:
        parser.error("give a shard, --matrix, --measure or --check-results")
    if arguments.matrix:
        print(json.dumps(matrix()))
    elif arguments.measure is not None:
        measure(arguments.measure)
    elif arguments.check_results is not None:
        raise SystemExit(check_results(arguments.check_results))
    else:
        repository = Path(__file__).resolve().parents[2]
        raise SystemExit(run_hosts(repository, arguments.shard, arguments.assembly) if arguments.assembly
                         else run(repository, arguments.shard))
