using Beutl.UnitTests.Api;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests;

internal static class TestWorkerProgram
{
    public const string PackageInstallWorkerArgument = "--package-install-worker";
    public const string BitmapSaveWorkerArgument = "--bitmap-save-worker";
    public const string BitmapImageReleaseWorkerArgument = "--bitmap-image-release-worker";
    public const string ProjectFontWorkerArgument = "--project-font-worker";
    public const string XAudioLifetimeWorkerArgument = "--xaudio-lifetime-worker";
    public const string FFmpegLifetimeWorkerArgument = "--ffmpeg-lifetime-worker";
    public const string SwiftShaderLifetimeWorkerArgument = "--swiftshader-lifetime-worker";
    public const string LiveMcpTokenWorkerArgument = "--live-mcp-token-worker";
    public const string ConfigurationInitializationWorkerArgument = "--configuration-initialization-worker";
    public const string DefaultFontWorkerArgument = "--default-font-worker";
    public const string PackageLinkBrokerWorkerArgument = "--package-link-broker-worker";

    private static async Task<int> Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case [ConfigurationInitializationWorkerArgument, var explicitInitialization]:
                    Configuration.ConfigurationOwnershipTests.RunInitializationWorker(
                        bool.Parse(explicitInitialization)
                    );
                    break;
                case [DefaultFontWorkerArgument, var familyFirst, var expectedFont, var calls]
                    when OperatingSystem.IsLinux():
                    Engine.Media.LinuxDefaultFontTests.RunWorker(bool.Parse(familyFirst), expectedFont, calls);
                    break;
                case [LiveMcpTokenWorkerArgument, var directory, var legacyToken, var readyPath, var resultPath]:
                    Configuration.LiveMcpTokenStoreTests.RunWorker(directory, legacyToken, readyPath, resultPath);
                    break;
                case [PackageInstallWorkerArgument]:
                    PackageInstallerCrashRecoveryTests.RunCrashWorker();
                    break;
                case [PackageLinkBrokerWorkerArgument]:
                    await Services.PackageLinkBrokerLongTemporaryFolderTests.RunWorkerAsync();
                    break;
                case [BitmapSaveWorkerArgument, var linear]:
                    Engine.BitmapTests.RunSaveFailureWorker(bool.Parse(linear));
                    break;
                case [BitmapImageReleaseWorkerArgument]:
                    Engine.BitmapTests.RunImageReleaseFailureWorker();
                    break;
                case [ProjectFontWorkerArgument, var package, var destination]:
                    await Editor.ProjectPackageFontTests.RunImportWorker(package, destination);
                    break;
                case [XAudioLifetimeWorkerArgument, var action]:
                    Engine.Audio.XAudioLifetimeTests.RunWorker(action);
                    break;
                case [SwiftShaderLifetimeWorkerArgument, var action]:
                    Engine.Graphics.Backend.SwiftShaderLifetimeTests.RunWorker(action);
                    break;
                case [FFmpegLifetimeWorkerArgument, "--test", var testAction]:
                    await Extensions.FFmpeg.FFmpegWorkerProcessLifetimeTests.RunHostAsync(testAction);
                    break;
                case [FFmpegLifetimeWorkerArgument, .. var workerArguments]:
                    await Extensions.FFmpeg.FFmpegWorkerProcessLifetimeTests.RunWorkerAsync(workerArguments);
                    break;
                default:
                    Console.Error.WriteLine(
                        "Run tests with dotnet test. Direct execution requires a supported worker argument."
                    );
                    return 2;
            }
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    internal static Task RunAsync(params string[] arguments) => RunAsync(null, arguments);

    internal static Task RunAsync(
        Action<System.Diagnostics.ProcessStartInfo>? configureStartInfo,
        params string[] arguments
    ) => RunAsync(configureStartInfo, expectSuccess: true, TimeSpan.FromSeconds(30), arguments);

    // Returns the worker's output. A worker that is expected to fail, or to be killed, must exit non-zero.
    internal static async Task<string> RunAsync(
        Action<System.Diagnostics.ProcessStartInfo>? configureStartInfo,
        bool expectSuccess,
        TimeSpan timeout,
        params string[] arguments
    )
    {
        var start = new System.Diagnostics.ProcessStartInfo("dotnet");
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add(typeof(TestWorkerProgram).Assembly.Location);
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        configureStartInfo?.Invoke(start);
        (int exitCode, string stdout, string stderr) = await TestProcesses.RunAsync(start, timeout);
        string output = stdout + stderr;
        if (expectSuccess)
            Assert.That(exitCode, Is.Zero, output);
        else
            Assert.That(exitCode, Is.Not.Zero, "The worker should have failed. " + output);
        return output;
    }
}
