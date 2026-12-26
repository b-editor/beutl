using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Nuke.Common.Tools.InnoSetup;
using static Nuke.Common.Tools.InnoSetup.InnoSetupTasks;

class Build : NukeBuild
{
    public static int Main() => Execute<Build>(x => x.Compile);

    [Parameter]
    Configuration Configuration = Configuration.Release;

    [Parameter]
    RuntimeIdentifier Runtime = null;

    [Parameter]
    bool SelfContained = false;

    [Parameter]
    string Version = "1.0.0";

    [Parameter]
    string AssemblyVersion = "1.0.0.0";

    [Parameter]
    string InformationalVersion = "1.0.0.0";

    AbsolutePath SourceDirectory => RootDirectory / "src";
    AbsolutePath TestsDirectory => RootDirectory / "tests";
    AbsolutePath OutputDirectory => RootDirectory / "output";
    AbsolutePath ArtifactsDirectory => RootDirectory / "artifacts";

    // The programs that ship beside Beutl, most of which it starts itself.
    private static readonly (string Name, bool HasWindowsTarget, bool HasPrivateFiles)[] s_helpers =
    [
        ("Beutl.ExceptionHandler", true, false),
        ("Beutl.PackageTools.UI", true, false),
        ("Beutl.FFmpegWorker", true, true),
        ("Beutl.CefWorker", false, false),
        ("Beutl.AgentToolkit.Mcp", false, true),
        ("Beutl.Agents.Worker", false, true),
    ];

    // The Dock tile plug-in in Beutl.app/Contents/PlugIns, which the app's Info.plist names.
    private const string DockTilePlugInName = "BeutlDockTile.docktileplugin";

    Target Clean =>
        _ =>
            _.Executes(() =>
            {
                SourceDirectory.GlobDirectories("**/bin", "**/obj").ForEach(p => p.DeleteDirectory());
                TestsDirectory.GlobDirectories("**/bin", "**/obj").ForEach(p => p.DeleteDirectory());
                OutputDirectory.CreateOrCleanDirectory();
                ArtifactsDirectory.CreateOrCleanDirectory();
            });

    Target Restore =>
        _ =>
            _.DependsOn(Clean)
                .Executes(() =>
                {
                    // Forward the RID so the assets file gains the runtime-specific target the
                    // subsequent --no-restore publish needs; without it publish fails with NETSDK1047.
                    // The configuration selects the packages: a restore without it takes the developer tools of Debug.
                    DotNetRestore(s =>
                        s.SetProperty("Configuration", Configuration)
                            .When(_ => Runtime != null, s => s.SetRuntime(Runtime))
                    );
                });

    Target Compile =>
        _ =>
            _.DependsOn(Restore)
                .Executes(() =>
                {
                    DotNetBuild(s =>
                        s.SetConfiguration(Configuration)
                            .SetVersions(Version, AssemblyVersion, InformationalVersion)
                            .EnableNoRestore()
                    );
                });

    Target Dev =>
        _ =>
            _.Description("Run Beutl in Debug configuration for the current platform")
                .Executes(() =>
                {
                    string tfm = GetTFM();

                    DotNetRun(s =>
                        s.SetConfiguration(Configuration.Debug)
                            .SetFramework(OperatingSystem.IsWindows() ? $"{tfm}-windows" : tfm)
                            .SetProjectFile(SourceDirectory / "Beutl" / "Beutl.csproj")
                    );
                });

    private string GetTFM()
    {
        AbsolutePath mainProj = SourceDirectory / "Beutl" / "Beutl.csproj";
        using IProcess proc = StartProcess(DotNetPath, $"msbuild --getProperty:TargetFrameworks {mainProj}");
        proc.AssertZeroExitCode();
        return proc.Output.First().Text.Split(';')[0];
    }

    // The projects marked BeutlPublicLibrary, each with the framework it builds for (build/BeutlLibraries.proj).
    private (AbsolutePath Project, string Framework)[] GetPublicLibraries()
    {
        using IProcess proc = StartProcess(
            DotNetPath,
            $"msbuild {RootDirectory / "build" / "BeutlLibraries.proj"} -t:CollectBeutlLibraries -getItem:BeutlLibrary",
            logOutput: false
        );
        proc.AssertZeroExitCode();
        using JsonDocument document = JsonDocument.Parse(
            string.Join('\n', proc.Output.Where(line => line.Type == OutputType.Std).Select(line => line.Text))
        );
        return
        [
            .. document
                .RootElement.GetProperty("Items")
                .GetProperty("BeutlLibrary")
                .EnumerateArray()
                .Where(item => item.GetProperty("Kind").GetString() == "Public")
                .Select(item =>
                    (
                        (AbsolutePath)item.GetProperty("ProjectPath").GetString(),
                        item.GetProperty("TargetFramework").GetString()!
                    )
                ),
        ];
    }

    private void CopyDistributionLicenses(AbsolutePath destination)
    {
        ReleaseLegalFiles.CopyTo(RootDirectory.ToString(), destination.ToString());
    }

    // Every target that ships Beutl adds the helpers here, so that none of them goes out without one. A helper with files
    // the app lacks, such as the agent worker's bridge, is merged whole with FileSkip. Of the others only their own files
    // are taken: the crash dialog would bring the symbols of the SkiaSharp that Beutl replaces.
    private void AddHelpers(AbsolutePath appDirectory, string tfm, bool selfContained, bool noRestore)
    {
        foreach ((string name, bool hasWindowsTarget, bool hasPrivateFiles) in s_helpers)
        {
            // Clean the output first so stale artifacts from an earlier RID or configuration stay out.
            AbsolutePath output = OutputDirectory / name;
            output.CreateOrCleanDirectory();
            DotNetPublish(s =>
                s.When(_ => Runtime != null, s => s.SetRuntime(Runtime).SetSelfContained(selfContained))
                    .SetFramework(hasWindowsTarget && Runtime?.IsWindows == true ? $"{tfm}-windows" : tfm)
                    .SetNoRestore(noRestore)
                    .SetConfiguration(Configuration)
                    .SetVersions(Version, AssemblyVersion, InformationalVersion)
                    .SetProject(SourceDirectory / name / $"{name}.csproj")
                    .SetOutput(output)
            );

            output
                .GlobFiles(hasPrivateFiles ? "**/*" : $"**/{name}*")
                .Select(p => (Source: p, Target: appDirectory / output.GetRelativePathTo(p)))
                .ForEach(t => t.Source.Copy(t.Target, ExistsPolicy.FileSkip));
        }
    }

    private void TrimUnusedFiles(AbsolutePath appDirectory)
    {
        // Without a RID the output has the native libraries of every platform, and is not shipped.
        if (Runtime == null)
            return;

        string[] removed = DistributionTrimmer.Trim(appDirectory, Runtime.ToString());
        Serilog.Log.Information("Left out {Count} files that nothing loads: {Files}", removed.Length, removed.Order());
    }

    Target Publish =>
        _ =>
            _.DependsOn(Restore)
                .Executes(() =>
                {
                    AbsolutePath mainProj = SourceDirectory / "Beutl" / "Beutl.csproj";
                    AbsolutePath mainOutput = OutputDirectory / "Beutl";

                    string tfm = GetTFM();

                    DotNetPublish(s =>
                        s.EnableNoRestore()
                            .When(_ => Runtime != null, s => s.SetRuntime(Runtime).SetSelfContained(SelfContained))
                            .When(_ => Runtime?.IsWindows == true, s => s.SetFramework($"{tfm}-windows"))
                            .When(_ => Runtime?.IsWindows != true, s => s.SetFramework(tfm))
                            .SetConfiguration(Configuration)
                            .SetVersions(Version, AssemblyVersion, InformationalVersion)
                            .SetProject(mainProj)
                            .SetOutput(mainOutput)
                            .SetProperty("NukePublish", true)
                    );

                    AddHelpers(mainOutput, tfm, SelfContained, noRestore: true);
                    TrimUnusedFiles(mainOutput);
                    CopyDistributionLicenses(mainOutput);
                });

    Target Zip =>
        _ =>
            _.DependsOn(Publish)
                .Executes(() =>
                {
                    AbsolutePath mainOutput = OutputDirectory / "Beutl";

                    // Eg: Beutl-0.0.0+0000.zip
                    var fileName = new StringBuilder();
                    fileName.Append("Beutl");
                    if (Runtime != null)
                    {
                        fileName.Append('-');
                        fileName.Append(Runtime.ToString());
                    }

                    if (SelfContained && Runtime != null)
                    {
                        fileName.Append("-standalone");
                    }

                    fileName.Append('-');
                    fileName.Append(Version);
                    fileName.Append(".zip");

                    mainOutput.ZipTo(
                        ArtifactsDirectory / fileName.ToString(),
                        compressionLevel: CompressionLevel.SmallestSize
                    );
                });

    Target BuildInstaller =>
        _ =>
            _.DependsOn(Publish)
                .Executes(() =>
                {
                    // win-arm64 installers get an "-arm64" suffix and the arm64 Inno Setup
                    // architecture flags; win-x64 keeps its historical, suffix-less filename.
                    bool isArm64 = Runtime == RuntimeIdentifier.win_arm64;
                    string archSuffix = isArm64 ? "-arm64" : "";
                    string architectures = isArm64 ? "arm64" : "x64compatible";

                    InnoSetup(c =>
                        c.SetKeyValueDefinition("MyAppVersion", AssemblyVersion)
                            .SetKeyValueDefinition("MyOutputDir", ArtifactsDirectory)
                            .SetKeyValueDefinition("MyLicenseFile", RootDirectory / "LICENSE")
                            .SetKeyValueDefinition("MyGPLLicenseFile", RootDirectory / "LICENSE.GPL")
                            .SetKeyValueDefinition("MySetupIconFile", RootDirectory / "assets/logos/logo.ico")
                            .SetKeyValueDefinition("MySource", OutputDirectory / "Beutl")
                            .SetKeyValueDefinition(
                                "MyOutputBaseFilename",
                                $"beutl{(SelfContained ? "-standalone" : "")}{archSuffix}-setup"
                            )
                            .SetKeyValueDefinition("MyArchitecturesAllowed", architectures)
                            .SetKeyValueDefinition("MyArchitecturesInstallIn64BitMode", architectures)
                            .SetScriptFile(RootDirectory / "nukebuild/beutl-setup.iss")
                    );
                });

    Target BundleApp =>
        _ =>
            _.Executes(() =>
            {
                AbsolutePath directory = SourceDirectory / "Beutl";
                AbsolutePath output = OutputDirectory / "AppBundle";
                string tfm = GetTFM();
                // The helpers are merged with FileSkip, which would keep those of an earlier bundle.
                output.CreateOrCleanDirectory();
                DotNetRestore(s =>
                    s.SetProperty("Configuration", Configuration).SetProjectFile(directory / "Beutl.csproj")
                );
                DotNetMSBuild(s =>
                    s.SetProcessWorkingDirectory(directory)
                        .SetTargets("BundleApp")
                        .SetConfiguration(Configuration)
                        .SetVersions(Version, AssemblyVersion, InformationalVersion)
                        .SetProperty("PublishDir", output)
                        .SetProperty("CFBundleVersion", AssemblyVersion)
                        .SetProperty("CFBundleShortVersionString", AssemblyVersion)
                        .SetProperty("RuntimeIdentifier", Runtime.ToString())
                        .SetProperty("TargetFramework", tfm)
                        .SetProperty("UseAppHost", true)
                        .SetProperty("NukePublish", true)
                        .SetProperty("SelfContained", true)
                );

                // Dotnet.Bundle 0.9.13 does not forward CFBundleURLTypes to its plist writer.
                // Register the protocol in the generated bundle before it is signed.
                AbsolutePath plistPath = output / "Beutl.app" / "Contents" / "Info.plist";
                XDocument plist = XDocument.Load(plistPath);
                plist
                    .Root!.Element("dict")!
                    .Add(
                        new XElement("key", "CFBundleURLTypes"),
                        new XElement(
                            "array",
                            new XElement(
                                "dict",
                                new XElement("key", "CFBundleURLName"),
                                new XElement("string", "net.beditor.beutl"),
                                new XElement("key", "CFBundleURLSchemes"),
                                new XElement("array", new XElement("string", "beutl"))
                            )
                        ),
                        // macOS asks for access to removable and network volumes through TCC. The
                        // descriptions are the text of that consent prompt; without them recent
                        // macOS versions deny the access without showing one (27.2 does).
                        new XElement("key", "NSRemovableVolumesUsageDescription"),
                        new XElement("string", "Beutl needs access to project and media files on removable volumes."),
                        new XElement("key", "NSNetworkVolumesUsageDescription"),
                        new XElement("string", "Beutl needs access to project and media files on network volumes."),
                        new XElement("key", "NSDockTilePlugIn"),
                        new XElement("string", DockTilePlugInName)
                    );
                // XDocument emits an empty [] internal subset when re-serializing
                // this DTD, which makes the bundle's Info.plist invalid to plutil.
                plist.DocumentType?.Remove();
                plist.Save(plistPath);

                AddHelpers(output / "Beutl.app" / "Contents" / "MacOS", tfm, selfContained: true, noRestore: false);
                TrimUnusedFiles(output / "Beutl.app" / "Contents" / "MacOS");
                CopyDistributionLicenses(output / "Beutl.app" / "Contents" / "Resources");
                BuildDockTilePlugIn(output / "Beutl.app" / "Contents" / "PlugIns" / DockTilePlugInName);
            });

    // The plug-in that keeps the chosen app icon in the Dock while Beutl is quit (#5457). The Dock loads it into a
    // process of the Mac's own architecture, so it is universal, whichever RID the app is for.
    private void BuildDockTilePlugIn(AbsolutePath bundle)
    {
        AbsolutePath source = SourceDirectory / "Beutl" / "native" / "BeutlDockTile";
        AbsolutePath slices = TemporaryDirectory / "BeutlDockTile";
        AbsolutePath executable = bundle / "Contents" / "MacOS" / "BeutlDockTile";
        slices.CreateOrCleanDirectory();
        executable.Parent.CreateDirectory();

        string[] architectures = ["arm64", "x86_64"];
        foreach (string architecture in architectures)
        {
            // -Xlinker -bundle makes the MH_BUNDLE that NSBundle loads. 12.0 is Beutl's minimum macOS.
            string target = $"{architecture}-apple-macos12.0";
            using IProcess swiftc = StartProcess(
                "/usr/bin/xcrun",
                $"swiftc -parse-as-library -emit-library -Xlinker -bundle -O -swift-version 5 -module-name BeutlDockTile -target {target} -o {slices / architecture} {source / "BeutlDockTilePlugIn.swift"}"
            );
            swiftc.AssertZeroExitCode();
        }

        using IProcess lipo = StartProcess(
            "/usr/bin/xcrun",
            $"lipo -create -output {executable} {slices / architectures[0]} {slices / architectures[1]}"
        );
        lipo.AssertZeroExitCode();

        (source / "Info.plist").Copy(bundle / "Contents" / "Info.plist");
        (RootDirectory / "assets" / "logos" / "rounded-logo-light.png").Copy(
            bundle / "Contents" / "Resources" / "rounded-logo-light.png"
        );
    }

    Target NuGetPack =>
        _ =>
            _.DependsOn(Restore)
                .Executes(() =>
                {
                    foreach ((AbsolutePath project, string framework) in GetPublicLibraries())
                    {
                        // A library with several target frameworks reports none, and builds them all.
                        DotNetBuild(s =>
                            s.EnableNoRestore()
                                .When(_ => framework != "", s => s.SetFramework(framework))
                                .SetConfiguration(Configuration)
                                .SetVersions(Version, AssemblyVersion, InformationalVersion)
                                .SetProperty("BeutlNuGetPack", "true")
                                .SetProjectFile(project)
                        );

                        DotNetPack(s =>
                            s.EnableNoRestore()
                                .SetConfiguration(Configuration)
                                .SetVersions(Version, AssemblyVersion, InformationalVersion)
                                .SetProperty("BeutlNuGetPack", "true")
                                .SetOutputDirectory(ArtifactsDirectory)
                                .SetProject(project)
                        );
                    }

                    DotNetPack(s =>
                        s.EnableNoRestore()
                            .SetConfiguration(Configuration)
                            .SetVersions(Version, AssemblyVersion, InformationalVersion)
                            .SetOutputDirectory(ArtifactsDirectory)
                            .SetProject(
                                RootDirectory / "sdk" / "Beutl.Extensibility.Sdk" / "Beutl.Extensibility.Sdk.csproj"
                            )
                    );
                });
}
