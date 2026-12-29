using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Services.ComputerExports;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels.Export;

// What another computer lacks for the export can be installed there from here: FFmpeg, and the extensions of the project in the
// versions that this computer has.
internal sealed partial class ExportPanelViewModel
{
    // What is on its way, also while another computer is chosen or the panel is closed.
    private readonly HashSet<(RemotePublicKey Computer, RemoteComputerExportProblemKind Problem)> _installingThere = [];
    // What the chosen computer could not install, until it is asked again.
    private readonly Dictionary<RemoteComputerExportProblemKind, FailedInstallation> _notInstalledThere = [];

    // Extension is null for FFmpeg.
    private sealed record FailedInstallation(PackagedExtension? Extension, RemoteComputerExportInstallResult Result);

    private ExportNoticeViewModel DescribeFFmpeg(RemoteComputer computer)
    {
        const RemoteComputerExportProblemKind problem = RemoteComputerExportProblemKind.Component;
        if (_notInstalledThere.ContainsKey(problem))
        {
            return new ExportNoticeViewModel(Text(ExportStrings.Computer_FFmpegNotInstalled, computer), ExportStrings.Retry, Install)
            {
                Detail = ExportStrings.Computer_NoFFmpeg_Detail,
            };
        }

        bool isInstalling = _installingThere.Contains((computer.Key, problem));
        return new ExportNoticeViewModel(
            Text(ExportStrings.Computer_NoFFmpeg, computer), isInstalling ? ExportStrings.Installing : ExportStrings.Install, Install)
        {
            // It comes from Homebrew there, which may have to be installed first.
            Detail = isInstalling && computer.Platform.StartsWith("macOS", StringComparison.Ordinal)
                ? Text(ExportStrings.Computer_AsksForPassword, computer)
                : null,
        };

        void Install() => InstallThere(computer, problem, [null]);
    }

    private ExportNoticeViewModel DescribeExtensions(RemoteComputer computer, PackagedExtension[] extensions)
    {
        const RemoteComputerExportProblemKind problem = RemoteComputerExportProblemKind.Types;
        string missing = string.Format(ExportStrings.Computer_NoExtension, computer.Name, ComputerExportText.JoinNames(extensions));
        // One that is still being developed has no package.
        if (extensions.Any(extension => extension.File is null))
            return new ExportNoticeViewModel(missing) { Detail = ExportStrings.Computer_NoExtension_Detail };

        // The scene may do without it by now.
        if (_notInstalledThere.GetValueOrDefault(problem) is { Extension: { } failed, Result: var result } && extensions.Contains(failed))
        {
            return result.State switch
            {
                // The other computer tells when its Beutl is there again.
                RemoteComputerExportInstallState.Restart
                    => new ExportNoticeViewModel(string.Format(ExportStrings.Computer_RestartForExtension, computer.Name, failed.Name)),
                RemoteComputerExportInstallState.OtherVersion
                    => new ExportNoticeViewModel(string.Format(ExportStrings.Computer_OtherVersion, computer.Name, failed.Name), ExportStrings.Retry, Install)
                    {
                        Detail = result.Version is { } version
                            ? string.Format(ExportStrings.Computer_OtherVersion_Detail, computer.Name, version, failed.Version)
                            : null,
                    },
                _ => new ExportNoticeViewModel(string.Format(ExportStrings.Computer_ExtensionNotInstalled, computer.Name, failed.Name), ExportStrings.Retry, Install)
                {
                    Detail = result.State == RemoteComputerExportInstallState.Outdated
                        ? string.Format(ExportStrings.Computer_Update, computer.Name, BeutlApplication.Version)
                        : ExportStrings.Computer_NoExtension_Detail,
                },
            };
        }

        return new ExportNoticeViewModel(
            missing, _installingThere.Contains((computer.Key, problem)) ? ExportStrings.Installing : ExportStrings.Install, Install)
        {
            Detail = ExportStrings.Computer_NoExtension_Install,
        };

        void Install() => InstallThere(computer, problem, extensions);
    }

    private async void InstallThere(RemoteComputer computer, RemoteComputerExportProblemKind problem, IReadOnlyList<PackagedExtension?> missing)
    {
        if (!_installingThere.Add((computer.Key, problem))) return;

        _notInstalledThere.Remove(problem);
        Check(atOnce: true);
        FailedInstallation? failed = null;
        foreach (PackagedExtension? extension in missing)
        {
            RemoteComputerExportInstallResult result = await InstallAsync(extension);
            if (result.State == RemoteComputerExportInstallState.Installed) continue;

            failed = new FailedInstallation(extension, result);
            break;
        }

        _installingThere.Remove((computer.Key, problem));
        // Another computer is asked when it is chosen.
        if (_isDisposed || !computer.Key.Equals(_computer?.Key)) return;

        // The notice stays as it is until the computer has said what it lacks now.
        _forecast = null;
        if (failed is not null) _notInstalledThere[problem] = failed;
        Check(atOnce: true);

        async Task<RemoteComputerExportInstallResult> InstallAsync(PackagedExtension? extension)
        {
            try
            {
                return await SentExports!.InstallAsync(computer.Key, extension?.File, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Another computer could not be asked to install {Extension}.", extension?.Name ?? ComputerExportServices.FFmpegId);
                return new RemoteComputerExportInstallResult(RemoteComputerExportInstallState.Failed);
            }
        }
    }
}
