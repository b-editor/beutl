import contextlib
import io
import json
import os
import re
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import unittest
from unittest.mock import patch
from xml.sax.saxutils import escape

import ci_tests
import archive_ci


def selects(expression, class_name, method):
    # A host's filter joins terms on the class, some of which also look at the method, with "or".
    patterns = re.findall(r"class =~ '([^']+)'(?: and method =~ '([^']+)')?", expression)
    return any(re.search(in_class, class_name) and (not in_method or re.search(in_method, method))
               for in_class, in_method in patterns)


class CiTestsTests(unittest.TestCase):
    def setUp(self):
        # The compile job runs these tests. Keep crafted reports out of its annotations and job summary, and
        # keep the capabilities a job declares from changing the results.
        environment = patch.dict(os.environ)
        environment.start()
        self.addCleanup(environment.stop)
        for variable in ("GITHUB_STEP_SUMMARY", *ci_tests.REQUIREMENTS):
            os.environ.pop(variable, None)
        self.output = io.StringIO()
        redirect = contextlib.redirect_stdout(self.output)
        redirect.__enter__()
        self.addCleanup(redirect.__exit__, None, None, None)

    def test_hosts_overlap_and_a_failure_is_not_hidden(self):
        barrier = threading.Barrier(ci_tests.HOSTS)
        labels = []

        def host(root, label, command, results):
            labels.append(label)
            barrier.wait(timeout=2)
            return None if label.endswith("host 2") else 3

        with patch.object(ci_tests, "run_host", side_effect=host):
            self.assertEqual(ci_tests.run_hosts(Path("/repo"), "ui-1", Path("Beutl.HeadlessUITests.dll")), 1)
        self.assertEqual(sorted(labels), [f"ui-1/Beutl.HeadlessUITests host {number}"
                                          for number in range(1, ci_tests.HOSTS + 1)])

    def test_a_host_may_be_empty_but_a_shard_may_not(self):
        for counts, expected in [([0, 5, 0, 0], 0), ([0, 0, 0, 0], 1)]:
            with self.subTest(counts=counts), patch.object(ci_tests, "run_host", side_effect=counts):
                self.assertEqual(ci_tests.run_hosts(Path("/repo"), "unit-1", Path("Beutl.UnitTests.dll")), expected)

    def test_every_test_belongs_to_exactly_one_host(self):
        tables = json.loads(ci_tests.SECONDS_FILE.read_text(encoding="utf-8"))
        families = {shard.family: shard for name, shard in ci_tests.shards().items()
                    if shard.assembly and name != ci_tests.LINUX_ARM64}
        self.assertEqual(set(tables), set(families))
        for family, shard in families.items():
            listed = ci_tests.listed_seconds(family)
            filters = [ci_tests.where(host, listed)
                       for runner in ci_tests.plan(listed, shard.runners) for host in runner]
            names = {(f"{shard.assembly}.NewTests", "New"), (f"{shard.assembly}.Some.New.Namespace.Tests", "New"),
                     (f"{shard.assembly}.ProjectSetUp", "New"), ("Outside.Tests", "New")}
            for name in listed:
                class_name, _, method = name.partition("::")
                # What the name itself selects, longer names that begin like it but were never measured, and a method
                # of the same class that begins like none.
                names |= {(class_name + end, start) for end in ("", "Zz9Tests", "+Nested", ".Zz9Tests")
                          for start in (method + "X", "Zz9_new")}
            for class_name, method in names:
                with self.subTest(family=family, name=class_name, method=method):
                    self.assertEqual(sum(selects(filter_, class_name, method) for filter_ in filters), 1)
            # NUnit selects the whole namespace of a SetUpFixture that a filter matches.
            self.assertFalse(any(selects(filter_, f"{shard.assembly}.AssemblySetUp", "") for filter_ in filters))
            self.assertFalse(any("\\" in filter_ for filter_ in filters))

    def test_tests_that_the_file_does_not_know_are_caught(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "test_seconds.json"
            path.write_text('{"ui": {"N.Long::Do": 5.0}}', encoding="utf-8")
            with patch.object(ci_tests, "SECONDS_FILE", path):
                self.assertEqual(ci_tests.listed_seconds("ui"), {"": 0, "N.Long::": 0, "N.Long::Do": 5.0})
                self.assertEqual(ci_tests.listed_seconds("unit"), {"": 0})

    def test_the_longest_listed_beginning_decides(self):
        listed = ["", "N.A", "N.AbTests", "N.Long::", "N.Long::Do"]
        self.assertEqual(ci_tests.where(["N.A", "N.Long::Do"], listed),
                         "class =~ '^(?!.*[.]AssemblySetUp$)(?:N[.]A(?!bTests))' or "
                         "(class =~ '^(?!.*[.]AssemblySetUp$)(?:N[.]Long)' and method =~ '^(?:Do)')")
        self.assertEqual(ci_tests.where([""], listed), "class =~ '^(?!.*[.]AssemblySetUp$)(?:(?!N[.]A|N[.]Long))'")
        self.assertTrue(selects(ci_tests.where(["N.Long::"], listed), "N.Long", "Other"))
        self.assertFalse(selects(ci_tests.where(["N.Long::"], listed), "N.Long", "Do_it"))

    def test_hosts_get_about_the_same_work(self):
        for shard in ci_tests.shards().values():
            if shard.assembly:
                listed = ci_tests.listed_seconds(shard.family)
                hosts = [sum(listed[name] for name in host)
                         for runner in ci_tests.plan(listed, shard.runners) for host in runner]
                with self.subTest(family=shard.family):
                    self.assertEqual(len(hosts), shard.runners * ci_tests.HOSTS)
                    self.assertLess(max(hosts), sum(hosts) / len(hosts) * 1.25)

    def test_measured_seconds_become_beginnings_of_names(self):
        seconds = {"N.AaTests": 1.0, "N.AbTests": 1.0, "N.B.CTests": 30.0, "N.B.DTests": 2.0, "N.E.FTests": 12.0}
        listed = ci_tests.beginnings(seconds, grain=10)
        self.assertEqual(sum(listed.values()), sum(seconds.values()))
        self.assertEqual(listed, {"": 2.0, "N.B": 2.0, "N.B.CTests": 30.0, "N.E.FTests": 12.0})

    def test_measuring_takes_the_mean_of_the_runs_that_have_a_test(self):
        def write(directory, seconds):
            results = directory / "TestDiagnostics-ui-1" / "ui-1" / "Beutl.HeadlessUITests" / "1"
            results.mkdir(parents=True)
            (results / "host.trx").write_text("<TestRun>" + "".join(
                f'<UnitTest id="{name}"><TestMethod className="N.{name}Tests" name="Works(1)" /></UnitTest>'
                f'<UnitTestResult testId="{name}" duration="00:00:{value}.5" />'
                for name, value in seconds.items()) + "</TestRun>", encoding="utf-8")

        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            write(root / "older", {"Kept": 10, "Deleted": 30})
            write(root / "newer", {"Kept": 20, "Added": 15})
            with patch.object(ci_tests, "SECONDS_FILE", root / "test_seconds.json"):
                ci_tests.measure([root / "older", root / "newer"])
                table = json.loads(ci_tests.SECONDS_FILE.read_text(encoding="utf-8"))
        self.assertEqual(table, {"ui": {"": 0.0, "N.AddedTests::Works": 15.5, "N.KeptTests::Works": 15.5}})

    def test_the_workflow_runs_every_shard_with_the_binaries_it_needs(self):
        entries = {entry["suite"]: entry for entry in ci_tests.matrix()["include"]}
        self.assertEqual(set(entries), set(ci_tests.shards()) - {ci_tests.LINUX_ARM64})
        archives = {*ci_tests.FAMILIES, "other"}
        self.assertEqual({entry["binaries"] for entry in entries.values()}, archives)
        for family, runners in ci_tests.VALIDATION_RUNNERS.items():
            self.assertEqual([name for name in entries if name.startswith(f"validation-{family}-")],
                             [f"validation-{family}-{number}" for number in range(1, runners + 1)])
        workflow = (Path(__file__).resolve().parents[1] / "workflows/dotnet.yml").read_text(encoding="utf-8")
        self.assertIn("matrix: ${{ fromJSON(needs.compile.outputs.shards) }}", workflow)
        for archive in archives:
            # Once beside the other uploads, and again on its own if that failed.
            self.assertEqual(workflow.count(f"path: ${{{{ runner.temp }}}}/TestBinaries-{archive}.tar.zst"), 2, archive)
            self.assertIn(f"if: steps.share-{archive}.outcome != 'success'", workflow)

    def test_runtime_graph_keeps_all_compatible_fallbacks(self):
        graph = {
            "linux-x64": {"#import": ["linux", "unix-x64"]},
            "linux": {"#import": ["unix"]},
            "unix-x64": {"#import": ["unix"]},
            "unix": {"#import": ["any"]},
            "any": {},
        }
        self.assertEqual(archive_ci.compatible_rids(graph, "linux-x64"), set(graph))
        with self.assertRaises(KeyError):
            archive_ci.compatible_rids(graph, "unknown-rid")

    def test_archive_keeps_host_assets_and_nested_worker_assets(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / ".ci-tools").mkdir()
            project = root / "tests" / "ExampleTests" / "ExampleTests.csproj"
            output = project.parent / "bin" / "Debug" / "net11.0"
            for subdir in ["runtimes", "FFmpegWorker/runtimes"]:
                for rid in ["linux-x64", "unix", "win-x64", "linux-arm64"]:
                    (output / subdir / rid / "native").mkdir(parents=True)
            with patch.object(archive_ci, "test_projects", return_value=[project]):
                self.assertEqual(archive_ci.prepare_outputs(root, {"linux-x64", "unix"}, "other"),
                                 [root / ".ci-tools", output])
            for subdir in ["runtimes", "FFmpegWorker/runtimes"]:
                self.assertEqual({path.name for path in (output / subdir).iterdir()}, {"linux-x64", "unix"})

    def test_archives_hold_the_outputs_of_every_shard_and_no_others(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            tools = root / ".ci-tools"
            tools.mkdir()
            names = [*(assembly for assembly, _ in ci_tests.FAMILIES.values()), "NewTests", "SourceGeneratorTest"]
            projects = {name: root / "tests" / name / f"{name}.csproj" for name in [*names, "Benchmarks"]}
            for name, project in projects.items():
                (project.parent / "bin/Debug/net11.0").mkdir(parents=True)
                project.write_text(f"<Project><PropertyGroup><IsTestProject>{name in names}</IsTestProject></PropertyGroup></Project>")
            paths = "".join(f'<Project Path="tests\\{name}\\{name}.csproj" />' for name in projects)
            (root / "Beutl.slnx").write_text(f"<Solution>{paths}</Solution>")
            for name, shard in ci_tests.shards().items():
                with self.subTest(shard=name):
                    self.assertEqual(set(archive_ci.prepare_outputs(root, {"linux-x64"}, shard.binaries)),
                                     {tools, *(assembly.parent for assembly in ci_tests.assemblies(root, shard))})
            self.assertEqual([path.stem for path in ci_tests.assemblies(root, ci_tests.shards()["other"])],
                             ["NewTests", "SourceGeneratorTest"])

    def test_archive_fails_when_a_selected_output_is_missing(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            project = root / "tests/Beutl.UnitTests/Beutl.UnitTests.csproj"
            with patch.object(archive_ci, "test_projects", return_value=[project]):
                with self.assertRaises(FileNotFoundError):
                    archive_ci.prepare_outputs(root, {"linux-x64"}, "unit")
                (root / ".ci-tools").mkdir()
                with self.assertRaises(FileNotFoundError):
                    archive_ci.prepare_outputs(root, {"linux-x64"}, "unit")

    def test_coverage_instruments_once_around_the_hosts(self):
        root = Path(__file__).resolve().parents[2]
        assembly = root / "tests/Beutl.UnitTests/bin/Debug/net11.0/Beutl.UnitTests.dll"
        with patch.object(ci_tests, "assemblies", return_value=[assembly]), \
                patch.object(Path, "is_file", return_value=True), \
                patch.object(ci_tests, "leave_out_methods") as leave_out_methods, \
                patch.object(ci_tests.subprocess, "run", return_value=subprocess_result(0)) as process:
            self.assertEqual(ci_tests.run(root, "unit-2"), 0)
            leave_out_methods.assert_called_once_with(root / "TestResults/unit-2/Beutl.UnitTests/coverage.cobertura.xml")
            command = process.call_args_list[-1].args[0]
            self.assertEqual(process.call_args_list[-1].kwargs["env"]["VSTEST_TESTHOST_SHUTDOWN_TIMEOUT"], "60000")
        self.assertIn(str(root / ".ci-tools/coverlet/coverlet.console.dll"), command)
        self.assertEqual(command[command.index("--target") + 1], sys.executable)
        self.assertEqual(command[command.index("--targetargs") + 1],
                         f"{ci_tests.__file__} unit-2 --assembly {assembly}")
        # The settings that a local run with coverlet.runsettings uses.
        self.assertIn("--single-hit", command)
        self.assertIn("--include-test-assembly", command)
        self.assertIn("**/tests/**/*.cs", command)

    def test_a_report_keeps_the_lines_of_each_class_once(self):
        line = '<line number="8" hits="1" branch="False" />'
        with tempfile.TemporaryDirectory() as temporary:
            report = Path(temporary) / "coverage.cobertura.xml"
            report.write_text(f"""<classes>
  <class name="A">
    <methods>
      <method name="M"><lines>{line}</lines></method>
    </methods>
    <lines>{line}</lines>
  </class>
  <class name="B">
    <methods />
    <lines>{line}</lines>
  </class>
</classes>""")
            ci_tests.leave_out_methods(report)
            self.assertEqual(report.read_text(), f"""<classes>
  <class name="A">
    <lines>{line}</lines>
  </class>
  <class name="B">
    <methods />
    <lines>{line}</lines>
  </class>
</classes>""")

    def test_validation_hosts_run_without_coverage(self):
        assembly = Path("/repo/tests/Beutl.UnitTests/bin/Debug/net11.0/Beutl.UnitTests.dll")
        with patch.object(ci_tests, "assemblies", return_value=[assembly]), \
                patch.object(Path, "is_file", return_value=True), \
                patch.object(ci_tests.subprocess, "run") as process, \
                patch.object(ci_tests, "run_hosts", return_value=0) as hosts:
            self.assertEqual(ci_tests.run(Path("/repo"), "validation-unit-1"), 0)
        self.assertEqual([call.args[0] for call in process.call_args_list], [["dotnet", "help"]])
        hosts.assert_called_once_with(Path("/repo"), "validation-unit-1", assembly)

    def test_host_command_runs_the_assembly_directly(self):
        command = ci_tests.host_command(Path("/repo/Beutl.UnitTests.dll"), Path("/results"), "class =~ 'X'")
        self.assertEqual(command[:3], ["dotnet", "test", str(Path("/repo/Beutl.UnitTests.dll"))])
        self.assertEqual(command[-3:], ["NUnit.Where=class =~ 'X'", "NUnit.ExplicitMode=None",
                                        "NUnit.AssemblySelectLimit=2147483647"])
        self.assertIn("--blame-hang", command)
        self.assertNotIn("--", ci_tests.host_command(Path("X.dll"), Path("/results"), None))

    def test_a_host_reports_how_many_tests_it_found(self):
        with tempfile.TemporaryDirectory() as temporary:
            results = Path(temporary) / "results"
            for total, returncode, expected in [(None, 0, 0), (0, 0, 0), (2, 0, 2), (2, 1, None)]:
                with self.subTest(total=total, returncode=returncode), \
                        patch.object(ci_tests.subprocess, "run", return_value=subprocess_result(returncode)):
                    if total is not None:
                        results.mkdir(exist_ok=True)
                        (results / "test.trx").write_text(trx([("Test", "Passed", "")] * total))
                    self.assertEqual(ci_tests.run_host(results, "unit-1", ["dotnet"], results), expected)

    def test_other_assemblies_still_run_after_one_fails(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            paths = [root / "FirstTests.dll", root / "SecondTests.dll"]
            for path in paths:
                path.touch()
            with patch.object(ci_tests, "assemblies", return_value=paths), \
                    patch.object(ci_tests, "coverage_command", side_effect=lambda root, assembly, *_: [assembly.stem]), \
                    patch.object(ci_tests.subprocess, "run",
                                 side_effect=lambda command, **_: subprocess_result(int(command[0] == "FirstTests"))) as process:
                self.assertEqual(ci_tests.run(root, "other"), 1)
            self.assertEqual({call.args[0][0] for call in process.call_args_list}, {"dotnet", "FirstTests", "SecondTests"})

    def test_skips_are_counted_by_reason(self):
        results = [
            ("Gpu", "NotExecuted", "No GPU device: GraphicsContextFactory.GetOrCreateShared returned null."),
            ("GpuFixture", "NotExecuted", "OneTimeSetUp: SetUp : No GPU device: the shared Vulkan context cannot render 3D."),
            ("Parity", "NotExecuted", "Needs a hardware GPU: SwiftShader Device (Subzero) is a Cpu device. InnerShadow: ..."),
            ("Scaled", "NotExecuted", "Needs a hardware GPU: SwiftShader Device (Subzero) is a Cpu device. FlatShadow: ..."),
            ("Worker", "NotExecuted", "SetUp : FFmpeg worker binary not present in the test output; skipping."),
            ("Mac", "NotExecuted", "Only supported on MacOSX"),
            ("MacFixture", "NotExecuted", "OneTimeSetUp: Only supported on MacOSX"),
            ("Lines", "NotExecuted", "First   line\nsecond line"),
            ("Long", "NotExecuted", "x" * 200),
            ("Silent", "NotExecuted", None),
            ("Ran", "Passed", ""),
            ("Broke", "Failed", "No GPU device: a failure is not a skip."),
        ]
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "test.trx"
            path.write_text(trx(results))
            self.assertTrue(ci_tests.report_skips("unit-rendering/Beutl.UnitTests", [path]))
        self.assertEqual(self.output.getvalue().splitlines(), [
            "unit-rendering/Beutl.UnitTests: 10 of 12 tests not executed",
            "      2  Needs a hardware GPU",
            "      2  No GPU device",
            "      2  Only supported on MacOSX",
            "      1  (no reason given)",
            "      1  FFmpeg is missing",
            "      1  First line",
            "      1  " + "x" * 159 + "\u2026",
        ])

    def test_the_job_summary_gets_the_counts_but_no_markup_from_a_reason(self):
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            summary = directory / "summary.md"
            summary.write_text("earlier steps\n")
            skipped = directory / "skipped.trx"
            skipped.write_text(trx([("Odd", "NotExecuted", "Needs <b>x</b> | `y` *z* [a](b) & c_d"), ("Ran", "Passed", "")]))
            ran = directory / "ran.trx"
            ran.write_text(trx([("Ran", "Passed", "")]))
            with patch.dict(os.environ, {"GITHUB_STEP_SUMMARY": str(summary)}):
                ci_tests.report_skips("other/Beutl.AgentToolkit.Tests", [skipped])
                ci_tests.report_skips("other/Beutl.FFmpegIpc.Tests", [ran])
            self.assertEqual(summary.read_text(), (
                "earlier steps\n"
                "**other/Beutl.AgentToolkit.Tests**: 1 of 2 tests not executed\n\n"
                "| Tests | Reason |\n| ---: | --- |\n"
                "| 1 | Needs \\<b\\>x\\</b\\> \\| \\`y\\` \\*z\\* \\[a\\](b) \\& c\\_d |\n\n"
                "**other/Beutl.FFmpegIpc.Tests**: 0 of 1 tests not executed\n\n"))

    def test_only_a_skip_for_the_missing_capability_counts_against_it(self):
        cases = {
            "BEUTL_REQUIRE_FFMPEG": ("FFmpeg is missing", [
                ("Fixture", "NotExecuted", "OneTimeSetUp: FFmpeg native libraries are not available."),
                ("SetUp", "NotExecuted", "SetUp : FFmpeg worker binary not present in the test output; skipping."),
                ("Worker", "NotExecuted", "FFmpeg natives unavailable (FFmpeg worker exited because the FFmpeg "
                                          "libraries could not be found.); skipping the process-level contract test."),
                ("Shared", "NotExecuted", "FFmpeg shared libraries unavailable; skipping the native-dependent assertion."),
                ("Codec", "NotExecuted", "libx264 is not available."),
                ("Platform", "NotExecuted", "Exercises Linux library discovery."),
                ("Present", "NotExecuted", "An FFmpeg worker is available; missing-libraries path is unreachable."),
                ("Failed", "Failed", "FFmpeg native libraries are not available."),
            ], ["Fixture", "SetUp", "Worker", "Shared"]),
            "BEUTL_REQUIRE_GPU": ("no GPU device was available", [
                ("Device", "NotExecuted", "No GPU device: GraphicsContextFactory.GetOrCreateShared returned null."),
                ("Fixture", "NotExecuted", "OneTimeSetUp: No GPU device: initializing the shared graphics context threw."),
                ("Nested", "NotExecuted", "OneTimeSetUp: SetUp : No GPU device: the shared Vulkan context cannot render 3D."),
                ("Hardware", "NotExecuted", "Needs a hardware GPU: SwiftShader Device (Subzero) is a Cpu device. ..."),
                ("Available", "NotExecuted", "A graphics context is available; the Unavailable path is not exercised here."),
                ("Quoted", "NotExecuted", "Validation was not requested, so a later No GPU device: skip is not this one."),
                ("Metal", "NotExecuted", "Skia renders through Metal on the composite backend, which already wraps textures."),
                ("Failed", "Failed", "No GPU device: a failure is reported as a failure."),
            ], ["Device", "Fixture", "Nested"]),
        }
        for variable, (description, results, names) in cases.items():
            with self.subTest(variable), tempfile.TemporaryDirectory() as temporary, \
                    patch.dict(os.environ, {variable: "1"}):
                path = Path(temporary) / "test.trx"
                path.write_text(trx(results))
                self.output.seek(0)
                self.output.truncate()
                self.assertFalse(ci_tests.report_skips("other/Example", [path]))
                self.assertEqual(self.output.getvalue().splitlines()[-1],
                                 f"::error::{variable} is set, but {len(names)} other/Example tests skipped "
                                 f"because {description}: {', '.join(names)}")

    def test_a_skip_fails_only_for_a_capability_the_job_declares(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            cases = [
                ("FFmpeg native libraries are not available.", "BEUTL_REQUIRE_FFMPEG", [("1", 1), ("true", 1), ("0", 0), ("", 0)]),
                ("No GPU device: GraphicsContextFactory.GetOrCreateShared returned null.", "BEUTL_REQUIRE_GPU",
                 [("1", 1), ("TRUE", 1), ("0", 0), ("", 0)]),
                # CI provides SwiftShader, so a hardware-only expectation is skipped there by design.
                ("Needs a hardware GPU: SwiftShader Device (Subzero) is a Cpu device. ...", "BEUTL_REQUIRE_GPU", [("1", 0)]),
                # Each declaration covers its own capability only.
                ("No GPU device: GraphicsContextFactory.GetOrCreateShared returned null.", "BEUTL_REQUIRE_FFMPEG", [("1", 0)]),
                ("FFmpeg native libraries are not available.", "BEUTL_REQUIRE_GPU", [("1", 0)]),
            ]
            for message, variable, values in cases:
                (root / "test.trx").write_text(trx([("Skipped", "NotExecuted", message), ("Ran", "Passed", "")]))
                for value, expected in values:
                    with self.subTest(message=message, **{variable: value}), \
                            patch.dict(os.environ, {variable: value}), \
                            patch.object(ci_tests.subprocess, "run", return_value=subprocess_result(0)):
                        count = ci_tests.run_host(root, "other/Example", ["dotnet"], root)
                        self.assertEqual(count, None if expected else 2)

    def test_results_of_a_run_without_the_script_are_checked_per_assembly(self):
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            missing = directory / "missing"
            missing.mkdir()
            (directory / "a.trx").write_text(trx(
                [("Render", "NotExecuted", "No GPU device: GraphicsContextFactory.GetOrCreateShared returned null."),
                 ("Ran", "Passed", "")], assembly="Beutl.UnitTests"))
            (directory / "b.trx").write_text(trx([("Ran", "Passed", "")], assembly="Beutl.Graphics3DTests"))
            self.assertEqual(ci_tests.check_results(directory), 0)
            self.assertEqual(self.output.getvalue().splitlines(), [
                "Beutl.UnitTests: 1 of 2 tests not executed",
                "      1  No GPU device",
                "Beutl.Graphics3DTests: 0 of 1 tests not executed",
            ])
            with patch.dict(os.environ, {"BEUTL_REQUIRE_GPU": "1"}):
                self.assertEqual(ci_tests.check_results(directory), 1)
                # The same check through the command line that the Linux ARM64 job runs.
                command = [sys.executable, ci_tests.__file__, "--check-results", str(directory)]
                result = subprocess.run(command, capture_output=True, text=True, check=False)
            self.assertEqual(result.returncode, 1)
            self.assertIn("::error::BEUTL_REQUIRE_GPU is set, but 1 Beutl.UnitTests tests skipped", result.stdout)
            self.assertEqual(ci_tests.check_results(missing), 1)
            self.assertIn(f"::error::No test results in {missing}", self.output.getvalue())
            (missing / "truncated.trx").write_text("<TestRun><Results>")
            self.assertEqual(ci_tests.check_results(missing), 1)
            self.assertIn("::error::Could not read the test results of truncated", self.output.getvalue())

    def test_a_run_without_the_script_that_found_no_tests_fails(self):
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            (directory / "a.trx").write_text(trx([("Ran", "Passed", "")], assembly="Beutl.UnitTests"))
            # dotnet test exits with 0 for a run that finds no tests; its TRX has no test definitions.
            empty = directory / "_runner_2026-10-12_03_10_08_net11.0.trx"
            empty.write_text(trx([]))
            self.assertEqual(ci_tests.check_results(directory), 1)
            self.assertIn(f"::error::No tests ran for {empty.stem}", self.output.getvalue())
            self.assertNotIn("No tests ran for Beutl.UnitTests", self.output.getvalue())
            empty.unlink()
            self.assertEqual(ci_tests.check_results(directory), 0)


def trx(results, assembly=None):
    rows = "".join(
        f'<UnitTestResult testName="{name}" outcome="{outcome}" />' if message is None else
        f'<UnitTestResult testName="{name}" outcome="{outcome}"><Output><StdOut>{escape(message)}</StdOut>'
        f'<ErrorInfo><Message>{escape(message)}</Message></ErrorInfo></Output></UnitTestResult>'
        for name, outcome, message in results)
    # VSTest lowercases the storage path; the code base keeps the assembly's spelling.
    definitions = "" if assembly is None else (
        f'<TestDefinitions><UnitTest name="Test" storage="/repo/bin/{assembly.lower()}.dll">'
        f'<TestMethod codeBase="/repo/bin/{assembly}.dll" className="Fixture" name="Test" /></UnitTest></TestDefinitions>')
    return ('<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
            f'{definitions}<Results>{rows}</Results><ResultSummary><Counters total="{len(results)}" /></ResultSummary>'
            '</TestRun>')


def subprocess_result(returncode):
    from subprocess import CompletedProcess
    return CompletedProcess([], returncode)
