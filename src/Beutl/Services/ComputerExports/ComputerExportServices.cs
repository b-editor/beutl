using System.Runtime.Loader;
using System.Text.Json;
using Beutl.Api.Services;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg.Decoding;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.RemoteControl;
using Beutl.RuntimeComponents;
using Beutl.Serialization;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.Services.ComputerExports;

// An extension of this computer. File is the package that it was installed from, and null when it was not.
internal sealed record PackagedExtension(string Name, string Version, string? File);

// What the exports for other computers and those on them need of the app. showOutput lists a running export in every window until
// the result is disposed, and installExtension installs the package of an extension.
internal sealed class ComputerExportServices(
    ExtensionProvider extensions, FontManager fonts, DecoderRegistry decoders, RuntimeComponentManager? components,
    Func<IRunningOutput, IDisposable> showOutput, PackageManager? packages = null,
    Func<string, Task<RemoteComputerExportInstallResult>>? installExtension = null)
{
    public const string FFmpegId = "ffmpeg";

    public FontManager Fonts => fonts;

    public DecoderRegistry Decoders => decoders;

    public IDisposable ShowOutput(IRunningOutput output) => showOutput(output);

    // Tells of one that ended while no queue followed it, as its project was closed. From any thread.
    public Action<OutputResult, string>? TellEnded { get; init; }

    // The extension that brings a type, or null for a type of Beutl.
    public Func<string, PackagedExtension?> FindExtension
    {
        get => field ?? (type => TypeFormat.ToType(type) is { } found ? FindExtensionOf(found) : null);
        init;
    }

    private PackagedExtension? FindExtensionOf(Type type)
    {
        if (type.GetGenericArguments().Select(FindExtensionOf).FirstOrDefault(extension => extension is not null) is { } inner) return inner;

        AssemblyLoadContext? context = AssemblyLoadContext.GetLoadContext(type.Assembly);
        LocalPackage? package = packages?.LoadedPackage.FirstOrDefault(package => packages.GetLoadContext(package) is { } own && own == context);
        return package is null ? null : new PackagedExtension(PackageDisplayNames.Default.GetName(package), package.Version, FindFile(package));
    }

    private static string? FindFile(LocalPackage package) => package.SideLoad
        ? null
        : Helper.PackagePathResolver.GetInstalledPackageFilePath(new PackageIdentity(package.Name, NuGetVersion.Parse(package.Version)));

    // Everything that can be told before the project and its files are here.
    public async Task<IReadOnlyList<RemoteComputerExportProblem>> FindProblemsAsync(RemoteComputerExportNeeds needs, CancellationToken cancellationToken)
    {
        if (FileFormat.Compare(needs.MinAppVersion, BeutlApplication.Version) is null or > 0)
            return [new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Outdated)];

        var problems = new List<RemoteComputerExportProblem>();
        string[] unknown = [.. needs.Types.Where(type => TypeFormat.ToType(type) is null)];
        if (unknown.Length > 0) problems.Add(new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Types, unknown));

        bool hasFFmpeg = await HasFFmpegAsync(cancellationToken).ConfigureAwait(false);
        bool needsFFmpeg = false;
        if (Choose(needs.Format, null, null, hasFFmpeg, ref needsFFmpeg) is null && !needsFFmpeg)
            problems.Add(new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Format));
        needsFFmpeg |= !hasFFmpeg && needs.MediaTypes.Any(type => !CanDecodeWithoutFFmpeg("media" + type));
        if (needsFFmpeg) problems.Add(new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Component, [FFmpegId]));
        return problems;
    }

    // ---- what is missing here. It goes on when nobody waits for it any more.

    public async Task<RemoteComputerExportInstallResult> InstallComponentAsync(string id)
    {
        bool isInstalled = components?.Find(id) is { } installer
            && (await installer.InstallAsync(reinstall: false, CancellationToken.None).ConfigureAwait(false)).IsInstalled;
        return new RemoteComputerExportInstallResult(
            isInstalled ? RemoteComputerExportInstallState.Installed : RemoteComputerExportInstallState.Failed);
    }

    public Task<RemoteComputerExportInstallResult> InstallExtensionAsync(string package) => installExtension is null
        ? Task.FromResult(new RemoteComputerExportInstallResult(RemoteComputerExportInstallState.Failed))
        : installExtension(package);

    private bool CanDecodeWithoutFFmpeg(string file) => decoders.GuessDecoder(file).Any(decoder => decoder is not FFmpegDecoderInfo);

    public async Task<ChosenEncoder> ChooseEncoderAsync(
        RemoteComputerExportFormat format, JsonElement? video, JsonElement? audio, CancellationToken cancellationToken)
    {
        bool needsFFmpeg = false;
        return Choose(format, video, audio, await HasFFmpegAsync(cancellationToken).ConfigureAwait(false), ref needsFFmpeg)
            ?? throw new ComputerExportException(needsFFmpeg
                ? new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Component, [FFmpegId])
                : new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Format));
    }

    private ChosenEncoder? Choose(RemoteComputerExportFormat format, JsonElement? video, JsonElement? audio, bool hasFFmpeg, ref bool needsFFmpeg)
    {
        ChosenEncoder? chosen = ComputerExportFormats.Choose(
            extensions.GetExtensions<ControllableEncodingExtension>(), format, video, audio, hasFFmpeg, out bool needs);
        needsFFmpeg |= needs;
        return chosen;
    }

    private async Task<bool> HasFFmpegAsync(CancellationToken cancellationToken)
        => components?.Find(FFmpegId) is not { } installer
           || await installer.FindInstalledAsync().WaitAsync(cancellationToken).ConfigureAwait(false) is not null;
}
