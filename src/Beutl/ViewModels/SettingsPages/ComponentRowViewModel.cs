using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Extensibility;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Beutl.Services;
using FluentIcons.Common;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels.SettingsPages;

internal enum ComponentRowState
{
    // Not looked up yet.
    Unknown,
    Missing,
    Installed,

    // Installed by something else than Beutl or a package manager it uses.
    External,
    Outdated,
    Failed,
    Unsupported,

    // Left by an extension that is uninstalled.
    Unused,
}

// What a row of the components page shows while nothing is under way.
internal sealed record ComponentRowDisplay(ComponentRowState State, string Detail)
{
    // Why the last thing the user asked for failed.
    public string? Message { get; init; }

    // What the installed files take, where they are Beutl's own.
    public long Size { get; init; }

    public string? ActionToolTip { get; init; }

    public bool IsAccent { get; init; }

    public bool CanReinstall { get; init; }

    public bool CanOpenFolder { get; init; }

    public bool CanUninstall { get; init; }

    public bool HasMenu => CanReinstall || CanOpenFolder || CanUninstall;

    public bool HasMessage => Message is not null;

    public string? Label =>
        State switch
        {
            ComponentRowState.Installed => ComponentStrings.Installed,
            ComponentRowState.External => ComponentStrings.FromSystem,
            ComponentRowState.Outdated => ComponentStrings.UpdateAvailable,
            ComponentRowState.Failed => ComponentStrings.Failed,
            ComponentRowState.Unsupported => ComponentStrings.Unsupported,
            ComponentRowState.Unused => ComponentStrings.Unused,
            _ => null,
        };

    public bool HasLabel => Label is not null;

    public bool HasDot => State != ComponentRowState.Unsupported;

    public bool IsGood => State is ComponentRowState.Installed or ComponentRowState.External;

    public bool IsOutdated => State == ComponentRowState.Outdated;

    public bool IsFailed => State == ComponentRowState.Failed;

    public string? Action =>
        State switch
        {
            ComponentRowState.Missing => ExtensionsStrings.Install,
            ComponentRowState.Outdated => ExtensionsStrings.Update,
            ComponentRowState.Failed => ComponentStrings.Retry,
            ComponentRowState.Unused => Strings.Delete,
            _ => null,
        };

    // The action stands beside the menu, and in its place in a row that has none.
    public bool HasInnerAction => Action is not null && HasMenu;

    public bool HasOuterAction => Action is not null && !HasMenu;
}

// A row of the components page. Used on the UI thread.
internal sealed class ComponentRowViewModel : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<ComponentRowViewModel>();

    private readonly CompositeDisposable _disposables = [];
    private readonly ReactivePropertySlim<Found?> _found = new();
    private readonly ReactivePropertySlim<string?> _uninstallFailure = new();
    private readonly HttpClient _httpClient;
    private readonly CancellationTokenSource _lifetime = new();
    private int _refreshes;

    public ComponentRowViewModel(RuntimeComponentInstaller installer, HttpClient httpClient)
    {
        _httpClient = httpClient;
        // Subscribed before Installation is, so that what was found earlier never shows once something has ended. IsBusy does not tell
        // that it has, as something quick ends before the UI thread sees it begin.
        Observable
            .FromEvent<RuntimeComponentStatus>(
                handler => installer.StatusChanged += handler,
                handler => installer.StatusChanged -= handler
            )
            .Where(status => !status.IsBusy)
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                _found.Value = null;
                Refresh();
            })
            .DisposeWith(_disposables);
        Installation = new RuntimeInstallationViewModel(installer).DisposeWith(_disposables);
        Icon = Enum.TryParse(Component.IconName, out Icon icon) ? icon : Icon.PuzzlePiece;
        Display = Installation
            .Status.CombineLatest(_found, _uninstallFailure, Describe)
            .ToReadOnlyReactivePropertySlim(Describe(installer.Status, null, null))
            .DisposeWith(_disposables);
        Refresh();
    }

    public RuntimeInstallationViewModel Installation { get; }

    public Icon Icon { get; }

    public ReadOnlyReactivePropertySlim<ComponentRowDisplay> Display { get; }

    // The last look at what is installed, for tests.
    internal Task Refreshing { get; private set; } = Task.CompletedTask;

    private RuntimeComponentInstaller Installer => Installation.Installer;

    private RuntimeComponent Component => Installer.Component;

    // Looks at what is installed and at what is new.
    public void Refresh() => Refreshing = RefreshAsync(++_refreshes, _lifetime.Token);

    // What the button of the row does: installs, updates or tries again, or removes what nothing uses.
    public void Act()
    {
        _uninstallFailure.Value = null;
        _ = Display.Value.State switch
        {
            ComponentRowState.Unused => Uninstall(),
            ComponentRowState.Failed => Installer.RetryAsync(),
            ComponentRowState state => Installer.InstallAsync(
                reinstall: state == ComponentRowState.Outdated,
                CancellationToken.None
            ),
        };
    }

    public void Reinstall()
    {
        _uninstallFailure.Value = null;
        _ = Installer.InstallAsync(reinstall: true, CancellationToken.None);
    }

    public async Task Uninstall()
    {
        _uninstallFailure.Value = null;
        try
        {
            await Installer.UninstallAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not uninstall {Component}.", Component.Id);
            _uninstallFailure.Value = RuntimeComponentText.DescribeFailure(RuntimeComponentFailure.From(ex));
        }
    }

    public async Task OpenFolder()
    {
        if (_found.Value?.Info?.Directory is not { } directory)
            return;
        try
        {
            await FileManagerLauncher.LaunchAsync(FileManagerLauncher.CreateStartInfo(directory, isDirectory: true));
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not open {Directory}.", directory);
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _disposables.Dispose();
        _lifetime.Dispose();
    }

    private async Task RefreshAsync(int refresh, CancellationToken token)
    {
        try
        {
            RuntimeComponentInfo? info = await Task.Run(Installer.FindInstalledAsync, token);
            long size = info is { Origin: RuntimeComponentOrigin.Beutl, Directory: { } directory }
                ? await Task.Run(() => Measure(directory), token)
                : 0;
            if (refresh != _refreshes)
                return;
            _found.Value = new Found(info, size, null);

            // A server is asked for this one, so what is known without it is shown first.
            RuntimeComponentRelease? release = await Task.Run(
                () => Component.FindReleaseAsync(info, _httpClient, token),
                token
            );
            if (refresh == _refreshes)
                _found.Value = new Found(info, size, release);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not find out what is new of {Component}.", Component.Id);
        }
    }

    private static long Measure(string directory)
    {
        try
        {
            return new DirectoryInfo(directory)
                .EnumerateFiles(
                    "*",
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                    }
                )
                .Sum(file => file.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another Beutl can replace the files meanwhile. The row then goes without their size, and keeps its buttons.
            s_logger.LogInformation(ex, "Could not find out how large {Directory} is.", directory);
            return 0;
        }
    }

    private ComponentRowDisplay Describe(RuntimeComponentStatus status, Found? found, string? uninstallFailure)
    {
        RuntimeComponentInfo? info = found?.Info;
        bool isUnsupported =
            info is null && Component.FindObstacle() is { Kind: RuntimeComponentFailureKind.Unsupported };
        ComponentRowState state = (status, found) switch
        {
            _ when isUnsupported => ComponentRowState.Unsupported,
            ({ Failure: not null }, _) => ComponentRowState.Failed,
            (_, null) => ComponentRowState.Unknown,
            (_, { Info: null }) => ComponentRowState.Missing,
            (_, { Info.IsUnused: true }) => ComponentRowState.Unused,
            (_, { Release.IsUpdate: true }) => ComponentRowState.Outdated,
            (_, { Info.Origin: RuntimeComponentOrigin.External }) => ComponentRowState.External,
            _ => ComponentRowState.Installed,
        };
        bool canInstall = info is { CanInstall: true, Origin: not RuntimeComponentOrigin.Bundled };
        return new ComponentRowDisplay(state, DescribeDetail(found, isUnsupported))
        {
            Message = uninstallFailure
                ?? (
                    status.Failure is { } failure && !isUnsupported
                        ? RuntimeComponentText.DescribeFailure(failure)
                        : null
                ),
            Size = found?.Size ?? 0,
            ActionToolTip =
                state == ComponentRowState.Outdated && found?.Release?.Version is { } version
                    ? string.Format(CultureInfo.CurrentCulture, ComponentStrings.UpdateTo, version)
                    : null,
            // One that does not come by itself when it is needed is missed until it is installed.
            IsAccent =
                state == ComponentRowState.Outdated
                || (
                    state == ComponentRowState.Missing
                    && Component.AutoInstall != RuntimeComponentAutoInstall.WhenNeeded
                ),
            CanReinstall = canInstall,
            CanOpenFolder = info is { Directory: not null, IsUnused: false },
            CanUninstall = info is { Origin: RuntimeComponentOrigin.Beutl, IsUnused: false },
        };
    }

    // What it is for, or the extension that uses it, and then what is installed or how much an installation downloads.
    private string DescribeDetail(Found? found, bool isUnsupported)
    {
        string? user = Component.Purpose ?? (Installer.Owner as Extension)?.DisplayName;
        string?[] parts = found switch
        {
            _ when isUnsupported => [user],
            { Info: { } info } =>
            [
                user,
                info.Version,
                info.Provider,
                found.Size > 0 ? RuntimeComponentText.FormatSize(found.Size) : null,
                info is { Origin: RuntimeComponentOrigin.External, Directory: { } directory }
                    ? HomePathDisplay.Shorten(directory)
                    : null,
            ],
            { Release.DownloadSize: { } size } =>
            [
                user,
                string.Format(
                    CultureInfo.CurrentCulture,
                    ComponentStrings.DownloadSize,
                    RuntimeComponentText.FormatSize(size)
                ),
            ],
            _ => [user],
        };
        return string.Join(" · ", parts.Where(part => !string.IsNullOrEmpty(part)));
    }

    private sealed record Found(RuntimeComponentInfo? Info, long Size, RuntimeComponentRelease? Release);
}
