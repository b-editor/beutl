import tempfile
import unittest
import xml.etree.ElementTree as ElementTree
import zipfile
from pathlib import Path

import check_extension_package as check


ROOT = Path(__file__).resolve().parent.parent
VERSION = "0.0.0-ci"
DLL = f"lib/net11.0/{check.NAME}.dll"


def nuspec(*dependencies):
    elements = "".join(f'<dependency id="{package_id}" version="{version}" />' for package_id, version in dependencies)
    return (
        '<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><dependencies>'
        f'<group targetFramework="net11.0">{elements}</group></dependencies></metadata></package>'
    )


class CheckPackageTests(unittest.TestCase):
    def setUp(self):
        self._directory = tempfile.TemporaryDirectory()
        self.directory = Path(self._directory.name)
        self.artifacts = self.directory / "artifacts"
        self.artifacts.mkdir()
        for name in ("Beutl.Extensibility", "Beutl.Api", "Beutl.Engine.SourceGenerators"):
            (self.artifacts / f"{name}.{VERSION}.nupkg").touch()

    def tearDown(self):
        self._directory.cleanup()

    def check(self, dependencies, files=(DLL,), assembly=b""):
        path = self.directory / f"{check.NAME}.1.0.0.nupkg"
        with zipfile.ZipFile(path, "w") as package:
            package.writestr(f"{check.NAME}.nuspec", nuspec(*dependencies))
            for file in files:
                package.writestr(file, assembly if file == DLL else b"")
        return check.check_package(path, self.artifacts, VERSION)

    def test_passes_a_package_of_the_extension_that_depends_on_packed_libraries(self):
        self.assertEqual(self.check([("Beutl.Extensibility", VERSION), ("beutl.api", VERSION)]), [])

    def test_reports_a_missing_or_other_version_of_the_extensibility_dependency(self):
        for dependencies in ([("Beutl.Api", VERSION)], [("Beutl.Extensibility", "1.0.0")]):
            with self.subTest(dependencies=dependencies):
                self.assertIn(
                    f"no dependency on Beutl.Extensibility {VERSION}, from which Beutl reads the target version",
                    self.check(dependencies))

    def test_reports_a_build_only_or_unpacked_dependency(self):
        problems = self.check([("Beutl.Extensibility", VERSION), ("Beutl.Engine.SourceGenerators", VERSION), ("Other", "1.0.0")])

        self.assertEqual(problems, [
            "a dependency on Beutl.Engine.SourceGenerators, which only runs at build time",
            "a dependency on Other 1.0.0, which is not a packed Beutl package",
        ])

    def test_reports_a_missing_extension_assembly_and_copies_of_host_libraries(self):
        problems = self.check([("Beutl.Extensibility", VERSION)], files=("lib/net11.0/Beutl.Engine.dll",))

        self.assertEqual(problems, [
            f"no lib/*/{check.NAME}.dll",
            "lib/net11.0/Beutl.Engine.dll, a copy of a library that the host provides",
        ])

    def test_reports_a_state_machine_that_runtime_async_would_have_removed(self):
        dependencies = [("Beutl.Extensibility", VERSION)]

        self.assertEqual(self.check(dependencies, assembly=b"\0Waits\0YieldAsync\0"), [])
        self.assertEqual(self.check(dependencies, assembly=b"\0Waits\0YieldAsync\0<YieldAsync>d__0\0"), [
            "a state machine for YieldAsync, so the SDK did not turn on runtime async",
        ])

    def test_check_sdk_host_packages_reports_non_host_packages(self):
        sdk_path = self.directory / f"Beutl.Extensibility.Sdk.{VERSION}.nupkg"
        targets = (
            "<Project><ItemGroup>"
            '<_BeutlHostPackage Include="FluentIcons.Avalonia.Fluent" />'
            '<_BeutlHostPackage Include="YamlDotNet" />'
            '<_BeutlHostPackage Include="Microsoft.JavaScript.LibNode" />'
            '<_BeutlHostPackage Include="Microsoft.JavaScript.NodeApi" />'
            "</ItemGroup></Project>"
        )
        with zipfile.ZipFile(sdk_path, "w") as package:
            package.writestr("Sdk/HostPackages.targets", targets)

        self.assertEqual(check.check_sdk_host_packages(sdk_path), [
            "HostPackages.targets lists Microsoft.JavaScript.LibNode, which is not shipped in Beutl's host runtime closure",
            "HostPackages.targets lists Microsoft.JavaScript.NodeApi, which is not shipped in Beutl's host runtime closure",
            "HostPackages.targets lists YamlDotNet, which is not shipped in Beutl's host runtime closure",
        ])

    def test_main_fails_when_sdk_package_is_missing(self):
        self.assertEqual(check.main([str(self.directory), "--version", VERSION]), 1)


class CommittedSdkHostPackagesTests(unittest.TestCase):
    def test_non_host_packages_are_excluded_and_aspnetcore_packages_remain(self):
        pins = {
            element.attrib["Include"]
            for element in ElementTree.parse(ROOT / "Directory.Packages.props").iter("PackageVersion")
        }
        excluded = {
            item.strip()
            for element in ElementTree.parse(
                ROOT / "sdk/Beutl.Extensibility.Sdk/Beutl.Extensibility.Sdk.csproj"
            ).iter("_NotABeutlHostPackage")
            for item in element.attrib.get("Include", "").split(";")
            if item.strip()
        }

        self.assertEqual(sorted(excluded - pins), [])
        for package in ("YamlDotNet", "Microsoft.JavaScript.LibNode", "Microsoft.JavaScript.NodeApi"):
            self.assertIn(package, excluded)
        for package in ("Microsoft.Extensions.Hosting", "Microsoft.Extensions.Logging.Console"):
            self.assertNotIn(package, excluded)


if __name__ == "__main__":
    unittest.main()
