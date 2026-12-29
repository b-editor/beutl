using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.Api.Objects;
using Beutl.Configuration;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Models;
using Beutl.Pages;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

public sealed class TitleBarStatusViewModel : IDisposable
{
    private static readonly TimeSpan s_refreshInterval = TimeSpan.FromSeconds(1);
    private readonly ILogger _logger = Log.CreateLogger<TitleBarStatusViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly RunningOutputRows _runningOutputs = new();
    private readonly BackgroundRemovalRows _backgroundRemovals;
    private readonly ObservableCollection<RuntimeInstallationViewModel> _installations = [];
    private readonly EditorService _editorService;
    private readonly AgentHostEndpoint _agentHostEndpoint;
    private readonly Action? _openAppUpdate;
    private readonly Func<SettingsDialogViewModel>? _createSettings;
    private DispatcherTimer? _refreshTimer;
    private bool _graphicsRequested;
    private bool _isSamplingFrameCache;

    internal TitleBarStatusViewModel(
        IObservable<bool> isRunningStartupTasks,
        EditorService editorService,
        AgentHostEndpoint agentHostEndpoint,
        IObservable<AuthenticatedUser?> authenticatedUser,
        IObservable<AppUpdateStatus>? appUpdateStatus = null,
        Action? openAppUpdate = null,
        IObservable<int>? runningAgentCount = null,
        RuntimeComponentManager? components = null,
        Func<SettingsDialogViewModel>? createSettings = null,
        IObservable<bool>? hasExportPanel = null)
    {
        _openAppUpdate = openAppUpdate;
        _createSettings = createSettings;
        _editorService = editorService;
        _agentHostEndpoint = agentHostEndpoint;
        Installations = new(_installations);

        // The sources publish from background threads, so every one is moved to the UI thread here.
        IsRunningStartupTasks = isRunningStartupTasks
            .ObserveOnUIDispatcher()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        RunningAgentCount = (runningAgentCount ?? Observable.Return(0))
            .ObserveOnUIDispatcher()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        _runningOutputs.DisposeWith(_disposables);
        editorService.RunningOutputs
            .ObserveOnUIDispatcher()
            .Subscribe(outputs => _runningOutputs.Show(outputs))
            .DisposeWith(_disposables);

        RunningOutputCount = editorService.RunningOutputs
            .Select(outputs => outputs.Length)
            .ObserveOnUIDispatcher()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        // The mean of those that tell how far they are. The rows and the export panel subscribe to the same progress, which
        // takes one subscription at a time, so this one is made on the UI thread too.
        OutputProgress = editorService.RunningOutputs
            .ObserveOnUIDispatcher()
            .Select(outputs => outputs.IsEmpty
                ? Observable.Return<double?>(null)
                : outputs.Select(output => output.Progress).CombineLatest(all => all.Average(progress => progress.Ratio)))
            .Switch()
            .ObserveOnUIDispatcher()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        AppUpdate = (appUpdateStatus ?? Observable.Return(AppUpdateStatus.Idle))
            .ObserveOnUIDispatcher()
            .ToReadOnlyReactivePropertySlim(AppUpdateStatus.Idle)
            .DisposeWith(_disposables);

        ReadOnlyReactivePropertySlim<Installation[]> installations =
            (components is null ? Observable.Never<Installation[]>() : ObserveInstallations(components))
            .ToReadOnlyReactivePropertySlim([])
            .DisposeWith(_disposables);
        installations.Subscribe(ShowInstallations).DisposeWith(_disposables);
        _backgroundRemovals = new BackgroundRemovalRows(editorService).DisposeWith(_disposables);
        BackgroundRemovalProgress = _backgroundRemovals.Progress;
        HasBackgroundRemovals = _backgroundRemovals.HasAny;

        Activities = IsRunningStartupTasks
            .CombineLatest(RunningAgentCount, RunningOutputCount, AppUpdate, installations, ListActivities)
            .CombineLatest(HasBackgroundRemovals, (activities, analyzing) => analyzing ? activities | TitleBarActivities.Analysis : activities)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        // The update's animation names the update, so its percentage shows even while other tasks take turns beside it.
        UpdateProgress = AppUpdate
            .Select(update => update.IsBusy ? update.Progress : null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        IsUpdateInstalling = AppUpdate
            .Select(update => update.IsInstalling)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        // The mean of those that download something of known size.
        InstallProgress = installations
            .Select(all => all.Average(installation => installation.Status.Progress.Fraction))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        ToolTip = IsRunningStartupTasks
            .CombineLatest(RunningAgentCount, RunningOutputCount, AppUpdate, installations, BuildToolTip)
            // The rows change with every step of an analysis, which the progress and whether there are any follow.
            .CombineLatest(HasBackgroundRemovals, BackgroundRemovalProgress, (text, _, _) => string.Join(
                Environment.NewLine,
                [text, .. _backgroundRemovals.Items.Select(row => $"{row.Title.Value}: {row.Status.Value}")]))
            .ToReadOnlyReactivePropertySlim(StatusStrings.Title)
            .DisposeWith(_disposables);

        StartupText = IsRunningStartupTasks
            .Select(running => running ? StatusStrings.Running : StatusStrings.Done)
            .ToReadOnlyReactivePropertySlim(StatusStrings.Done)
            .DisposeWith(_disposables);

        OutputsText = RunningCountText(RunningOutputCount);
        AgentsText = RunningCountText(RunningAgentCount);

        HasInstallations = installations
            .Select(all => all.Length > 0)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        InstallationsText = installations
            .Select(all => all.Count(installation => installation.Status.IsBusy))
            .Select(count => count > 0 ? string.Format(StatusStrings.RunningCount, count) : ComponentStrings.Failed)
            .ToReadOnlyReactivePropertySlim("")
            .DisposeWith(_disposables);

        // The export panel lists them too, and there is none while no scene is open.
        HasRunningOutputs = RunningOutputCount
            .CombineLatest(hasExportPanel ?? Observable.Return(false), (count, hasPanel) => count > 0 && !hasPanel)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        // A profile refresh renames the user in place and then publishes a new response.
        AccountText = authenticatedUser
            .Select(user => user is null
                ? Observable.Return(StatusStrings.NotSignedIn)
                : user.Profile.Response.Select(_ => user.Profile.Name))
            .Switch()
            .ObserveOnUIDispatcher()
            .ToReadOnlyReactivePropertySlim(StatusStrings.NotSignedIn)
            .DisposeWith(_disposables);
    }

    public ReadOnlyReactivePropertySlim<AppUpdateStatus> AppUpdate { get; }

    // The software that is being installed or removed now, and that which could not be, in the order it was registered.
    internal ReadOnlyObservableCollection<RuntimeInstallationViewModel> Installations { get; }

    public ReadOnlyReactivePropertySlim<bool> HasInstallations { get; }

    public ReadOnlyReactivePropertySlim<string> InstallationsText { get; }

    public ReadOnlyReactivePropertySlim<double?> InstallProgress { get; }

    // The analyses of background removal in the open scenes, which run or wait.
    internal ReadOnlyObservableCollection<BackgroundRemovalRowViewModel> BackgroundRemovals => _backgroundRemovals.Items;

    public IReadOnlyReactiveProperty<bool> HasBackgroundRemovals { get; }

    public IReadOnlyReactiveProperty<double?> BackgroundRemovalProgress { get; }

    public ReadOnlyReactivePropertySlim<TitleBarActivities> Activities { get; }

    public ReadOnlyReactivePropertySlim<double?> UpdateProgress { get; }

    public ReadOnlyReactivePropertySlim<bool> IsUpdateInstalling { get; }

    public ReadOnlyReactivePropertySlim<string> ToolTip { get; }

    public ReadOnlyReactivePropertySlim<bool> IsRunningStartupTasks { get; }

    public ReadOnlyReactivePropertySlim<int> RunningAgentCount { get; }

    public ReadOnlyReactivePropertySlim<int> RunningOutputCount { get; }

    internal ReadOnlyObservableCollection<RunningOutputViewModel> RunningOutputs => _runningOutputs.Items;

    public ReadOnlyReactivePropertySlim<bool> HasRunningOutputs { get; }

    public ReadOnlyReactivePropertySlim<double?> OutputProgress { get; }

    public ReadOnlyReactivePropertySlim<string> StartupText { get; }

    public ReadOnlyReactivePropertySlim<string> OutputsText { get; }

    public ReadOnlyReactivePropertySlim<string> AgentsText { get; }

    public ReadOnlyReactivePropertySlim<string> AccountText { get; }

    public ReactivePropertySlim<string> GpuText { get; } = new(StatusStrings.Loading);

    public ReactivePropertySlim<string> GraphicsApiText { get; } = new(StatusStrings.Loading);

    public ReactivePropertySlim<string> VideoMemoryText { get; } = new(StatusStrings.Loading);

    public ReactivePropertySlim<string> Rendering3DText { get; } = new(StatusStrings.Loading);

    public ReactivePropertySlim<bool> IsRendering3DUnavailable { get; } = new();

    public ReactivePropertySlim<string> MaxRenderBufferSizeText { get; } = new(StatusStrings.Loading);

    public ReactivePropertySlim<bool> IsGraphicsUnavailable { get; } = new();

    public ReactivePropertySlim<string> ProcessMemoryText { get; } = new(StatusStrings.Loading);

    public ReactivePropertySlim<string> ManagedHeapText { get; } = new(StatusStrings.Loading);

    public ReactivePropertySlim<string> FrameCacheText { get; } = new(StatusStrings.Loading);

    public ReactivePropertySlim<string> LiveMcpText { get; } = new(StatusStrings.Stopped);

    public ReactivePropertySlim<string?> LiveMcpEndpoint { get; } = new();

    // Resource figures change continuously, so they are only sampled while the popup is open.
    public void OnPopupOpened()
    {
        RequestGraphicsStatus();
        RefreshSamples();

        if (_refreshTimer is null)
        {
            _refreshTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = s_refreshInterval };
            _refreshTimer.Tick += (_, _) => RefreshSamples();
        }

        _refreshTimer.Start();
    }

    public void OnPopupClosed()
    {
        _refreshTimer?.Stop();
    }

    public void OpenAppUpdate()
    {
        _openAppUpdate?.Invoke();
    }

    public Task OpenComponentsAsync(Window owner)
        => _createSettings is null
            ? Task.CompletedTask
            : SettingsDialog.ShowAsync(owner, _createSettings, static settings => settings.GoToComponentsSettingsPage());

    public void Dispose()
    {
        _refreshTimer?.Stop();
        _refreshTimer = null;
        _disposables.Dispose();
        ShowInstallations([]);
    }

    private static IObservable<Installation[]> ObserveInstallations(RuntimeComponentManager components)
        => Observable.FromEvent<RuntimeComponentInstaller>(
                handler => components.StatusChanged += handler,
                handler => components.StatusChanged -= handler)
            .Select(_ => System.Reactive.Unit.Default)
            .Merge(Observable.FromEvent(
                handler => components.InstallersChanged += handler,
                handler => components.InstallersChanged -= handler))
            .Merge(Observable.Return(System.Reactive.Unit.Default))
            .ObserveOnUIDispatcher()
            .Select(_ => components.Installers
                .Select(installer => new Installation(installer, installer.Status))
                .Where(installation => installation.Status.IsBusy || installation.Status.Failure is not null)
                .ToArray());

    // A row stays the same for as long as its installation is shown, so that its button can be clicked while the text beside it changes.
    private void ShowInstallations(Installation[] installations)
    {
        for (int i = _installations.Count - 1; i >= 0; i--)
        {
            RuntimeInstallationViewModel row = _installations[i];
            if (installations.Any(installation => installation.Installer == row.Installer))
                continue;

            _installations.RemoveAt(i);
            row.Dispose();
        }

        for (int i = 0; i < installations.Length; i++)
        {
            if (i == _installations.Count || _installations[i].Installer != installations[i].Installer)
                _installations.Insert(i, new RuntimeInstallationViewModel(installations[i].Installer));
        }
    }

    private void RefreshSamples()
    {
        ProcessMemoryText.Value = StringFormats.ToHumanReadableSize(Environment.WorkingSet);
        ManagedHeapText.Value = StringFormats.ToHumanReadableSize(GC.GetTotalMemory(false));
        _ = SampleFrameCacheAsync();

        // The endpoint does not notify when it starts or stops, so it is sampled with the rest.
        Uri? endpoint = _agentHostEndpoint.IsRunning ? _agentHostEndpoint.EndpointUri : null;
        LiveMcpText.Value = endpoint is null ? StatusStrings.Stopped : StatusStrings.Running;
        LiveMcpEndpoint.Value = endpoint?.ToString();
    }

    // A cache is counted under the lock its frame conversions hold, so the count runs off the UI thread
    // to keep playback from stalling the popup.
    internal async Task SampleFrameCacheAsync()
    {
        EditorConfig config = _editorService.AppServices.GetRequiredService<GlobalConfiguration>().EditorConfig;
        if (!config.IsFrameCacheEnabled.Value)
        {
            FrameCacheText.Value = StatusStrings.Disabled;
            return;
        }

        if (_isSamplingFrameCache)
            return;

        FrameCacheBudget budget = _editorService.FrameCacheBudget;
        string limit = StringFormats.ToHumanReadableSize(config.FrameCacheMaxSize.Value * 1024 * 1024);

        _isSamplingFrameCache = true;
        try
        {
            long used = await Task.Run(() => budget.CalculateByteCount());
            FrameCacheText.Value = string.Format(StatusStrings.FrameCacheUsage, StringFormats.ToHumanReadableSize(used), limit);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to measure the frame cache.");
        }
        finally
        {
            _isSamplingFrameCache = false;
        }
    }

    // The device does not change while the application runs, so it is read once, on the render thread
    // that owns the graphics context.
    private void RequestGraphicsStatus()
    {
        if (_graphicsRequested || Design.IsDesignMode)
            return;

        _graphicsRequested = true;
        RenderThread.Dispatcher.Dispatch(() =>
        {
            GraphicsStatus? status;
            try
            {
                status = ReadGraphicsStatus();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read the graphics status.");
                status = null;
            }

            Dispatcher.UIThread.Post(() => ApplyGraphicsStatus(status));
        }, Beutl.Threading.DispatchPriority.Low);
    }

    private static GraphicsStatus? ReadGraphicsStatus()
    {
        if (GraphicsContextFactory.GetOrCreateShared() is not { } context)
            return null;

        GraphicsDeviceInfo? device = GraphicsContextFactory.GetSelectedDevice();
        string api = context.Backend == GraphicsBackend.Vulkan
            ? $"Vulkan {device?.ApiVersion}"
            : $"{context.Backend} / Vulkan {device?.ApiVersion}";

        return new GraphicsStatus(
            device is null ? null : $"{device.Name} ({device.DeviceType})",
            api.TrimEnd(),
            device is { TotalMemoryMB: > 0 } ? StringFormats.ToHumanReadableSize(device.TotalMemoryMB * 1024d * 1024d) : null,
            context.Supports3DRendering,
            context.MaxAttachmentDimension > 0 ? $"{context.MaxAttachmentDimension} px" : null);
    }

    private void ApplyGraphicsStatus(GraphicsStatus? status)
    {
        IsGraphicsUnavailable.Value = status is null;
        GpuText.Value = status?.Device ?? "-";
        GraphicsApiText.Value = status?.Api ?? "-";
        VideoMemoryText.Value = status?.VideoMemory ?? "-";
        MaxRenderBufferSizeText.Value = status?.MaxRenderBufferSize ?? "-";
        bool supports3D = status?.Supports3DRendering ?? false;
        Rendering3DText.Value = supports3D ? StatusStrings.Available : StatusStrings.Unavailable;
        IsRendering3DUnavailable.Value = !supports3D;
    }

    private ReadOnlyReactivePropertySlim<string> RunningCountText(IObservable<int> counts)
        => counts
            .Select(count => count > 0 ? string.Format(StatusStrings.RunningCount, count) : StatusStrings.None)
            .ToReadOnlyReactivePropertySlim(StatusStrings.None)
            .DisposeWith(_disposables);

    private static string BuildToolTip(
        bool runningStartupTasks, int runningAgents, int runningOutputs, AppUpdateStatus update,
        Installation[] installations)
    {
        List<string> lines = [StatusStrings.Title];
        if (runningStartupTasks)
            lines.Add(Strings.RunningStartupTasks);
        if (runningOutputs > 0)
            lines.Add($"{Strings.Output}: {string.Format(StatusStrings.RunningCount, runningOutputs)}");
        if (runningAgents > 0)
            lines.Add($"{AgentStrings.Title}: {string.Format(StatusStrings.RunningCount, runningAgents)}");
        if (update.IsActive)
            lines.Add($"{Strings.Update}: {update.Text}");
        foreach (Installation installation in installations)
            lines.Add($"{installation.Installer.Component.DisplayName}: {RuntimeInstallationViewModel.Describe(installation.Status)}");

        return string.Join(Environment.NewLine, lines);
    }

    private static TitleBarActivities ListActivities(
        bool runningStartupTasks, int runningAgents, int runningOutputs, AppUpdateStatus update,
        Installation[] installations)
    {
        var activities = TitleBarActivities.None;
        if (runningStartupTasks)
            activities |= TitleBarActivities.Startup;
        if (runningOutputs > 0)
            activities |= TitleBarActivities.Output;
        if (runningAgents > 0)
            activities |= TitleBarActivities.Agent;
        if (update.IsBusy)
            activities |= TitleBarActivities.Update;
        if (installations.Any(installation => installation.Status.IsBusy))
            activities |= TitleBarActivities.Install;

        return activities;
    }

    private readonly record struct Installation(RuntimeComponentInstaller Installer, RuntimeComponentStatus Status);

    private sealed record GraphicsStatus(
        string? Device,
        string Api,
        string? VideoMemory,
        bool Supports3DRendering,
        string? MaxRenderBufferSize);
}
