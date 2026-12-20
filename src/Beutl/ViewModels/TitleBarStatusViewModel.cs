using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Models;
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
    private readonly EditorService _editorService;
    private readonly AgentHostEndpoint _agentHostEndpoint;
    private readonly Action _openAiJobCenter;
    private readonly Action? _openAppUpdate;
    private DispatcherTimer? _refreshTimer;
    private bool _graphicsRequested;
    private bool _isSamplingFrameCache;

    internal TitleBarStatusViewModel(
        IObservable<bool> isRunningStartupTasks,
        EditorService editorService,
        AgentHostEndpoint agentHostEndpoint,
        IObservable<AuthenticatedUser?> authenticatedUser,
        IObservable<AiJobMonitorSnapshot> aiJobs,
        IAiJobKindRegistry aiJobKinds,
        Action openAiJobCenter,
        IObservable<AppUpdateStatus>? appUpdateStatus = null,
        Action? openAppUpdate = null,
        IObservable<int>? runningAgentCount = null,
        IObservable<HtmlRendererStatus>? htmlRendererStatus = null)
    {
        _openAppUpdate = openAppUpdate;
        _editorService = editorService;
        _agentHostEndpoint = agentHostEndpoint;
        _openAiJobCenter = openAiJobCenter;

        // The sources publish from background threads, so every one is moved to the UI thread here.
        IsRunningStartupTasks = isRunningStartupTasks
            .ObserveOnUIDispatcher()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        RunningAiJobCount = aiJobs
            .Select(snapshot => CountRunningJobs(snapshot, aiJobKinds))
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

        // The mean of those that tell how far they are. The rows subscribe to the same progress, which takes one
        // subscription at a time, so this one is made on the UI thread too.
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

        HtmlRenderer = (htmlRendererStatus ?? Observable.Return(HtmlRendererStatus.Idle))
            .ObserveOnUIDispatcher()
            .ToReadOnlyReactivePropertySlim(HtmlRendererStatus.Idle)
            .DisposeWith(_disposables);

        Activities = IsRunningStartupTasks
            .CombineLatest(RunningAiJobCount, RunningAgentCount, RunningOutputCount, AppUpdate, HtmlRenderer, ListActivities)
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

        // The same for the download of the browser that draws HTML clips.
        RendererProgress = HtmlRenderer
            .Select(renderer => renderer.IsBusy ? renderer.Progress : null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        ToolTip = IsRunningStartupTasks
            .CombineLatest(RunningAiJobCount, RunningAgentCount, RunningOutputCount, AppUpdate, HtmlRenderer, BuildToolTip)
            .ToReadOnlyReactivePropertySlim(StatusStrings.Title)
            .DisposeWith(_disposables);

        StartupText = IsRunningStartupTasks
            .Select(running => running ? StatusStrings.Running : StatusStrings.Done)
            .ToReadOnlyReactivePropertySlim(StatusStrings.Done)
            .DisposeWith(_disposables);

        OutputsText = RunningCountText(RunningOutputCount);
        AiJobsText = RunningCountText(RunningAiJobCount);
        AgentsText = RunningCountText(RunningAgentCount);

        HasRunningOutputs = RunningOutputCount
            .Select(count => count > 0)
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

    /// <summary>The download of the browser that draws HTML clips, which starts by itself when a page needs it.</summary>
    public ReadOnlyReactivePropertySlim<HtmlRendererStatus> HtmlRenderer { get; }

    public ReadOnlyReactivePropertySlim<double?> RendererProgress { get; }

    public ReadOnlyReactivePropertySlim<TitleBarActivities> Activities { get; }

    public ReadOnlyReactivePropertySlim<double?> UpdateProgress { get; }

    public ReadOnlyReactivePropertySlim<bool> IsUpdateInstalling { get; }

    public ReadOnlyReactivePropertySlim<string> ToolTip { get; }

    public ReadOnlyReactivePropertySlim<bool> IsRunningStartupTasks { get; }

    public ReadOnlyReactivePropertySlim<int> RunningAiJobCount { get; }

    public ReadOnlyReactivePropertySlim<int> RunningAgentCount { get; }

    public ReadOnlyReactivePropertySlim<int> RunningOutputCount { get; }

    internal ReadOnlyObservableCollection<RunningOutputViewModel> RunningOutputs => _runningOutputs.Items;

    public ReadOnlyReactivePropertySlim<bool> HasRunningOutputs { get; }

    public ReadOnlyReactivePropertySlim<double?> OutputProgress { get; }

    public ReadOnlyReactivePropertySlim<string> StartupText { get; }

    public ReadOnlyReactivePropertySlim<string> OutputsText { get; }

    public ReadOnlyReactivePropertySlim<string> AiJobsText { get; }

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

    public void OpenAiJobCenter()
    {
        _openAiJobCenter();
    }

    public void OpenAppUpdate()
    {
        _openAppUpdate?.Invoke();
    }

    public void Dispose()
    {
        _refreshTimer?.Stop();
        _refreshTimer = null;
        _disposables.Dispose();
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
    private async Task SampleFrameCacheAsync()
    {
        EditorConfig config = _editorService.AppServices.GetRequiredService<GlobalConfiguration>().EditorConfig;
        if (!config.IsFrameCacheEnabled.Value)
        {
            FrameCacheText.Value = StatusStrings.Disabled;
            return;
        }

        if (_isSamplingFrameCache)
            return;

        FrameCacheManager[] caches = _editorService.TabItems
            .Select(item => item.Context.Value)
            .OfType<EditViewModel>()
            .Select(editor => editor.FrameCacheManager.Value)
            .OfType<FrameCacheManager>()
            .ToArray();
        string limit = StringFormats.ToHumanReadableSize(config.FrameCacheMaxSize.Value * 1024 * 1024);

        _isSamplingFrameCache = true;
        try
        {
            long used = await Task.Run(() => caches.Sum(cache => cache.CalculateByteCount(int.MinValue, int.MaxValue)));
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
        bool runningStartupTasks, int runningAiJobs, int runningAgents, int runningOutputs, AppUpdateStatus update,
        HtmlRendererStatus htmlRenderer)
    {
        List<string> lines = [StatusStrings.Title];
        if (runningStartupTasks)
            lines.Add(Strings.RunningStartupTasks);
        if (runningOutputs > 0)
            lines.Add($"{Strings.Output}: {string.Format(StatusStrings.RunningCount, runningOutputs)}");
        if (runningAiJobs > 0)
            lines.Add($"{Strings.AiJobCenter}: {string.Format(StatusStrings.RunningCount, runningAiJobs)}");
        if (runningAgents > 0)
            lines.Add($"{AgentStrings.Title}: {string.Format(StatusStrings.RunningCount, runningAgents)}");
        if (update.IsActive)
            lines.Add($"{Strings.Update}: {update.Text}");
        if (htmlRenderer.IsActive)
            lines.Add($"{Strings.HtmlRendererTitle}: {htmlRenderer.Text}");

        return string.Join(Environment.NewLine, lines);
    }

    private static TitleBarActivities ListActivities(
        bool runningStartupTasks, int runningAiJobs, int runningAgents, int runningOutputs, AppUpdateStatus update,
        HtmlRendererStatus htmlRenderer)
    {
        var activities = TitleBarActivities.None;
        if (runningStartupTasks)
            activities |= TitleBarActivities.Startup;
        if (runningOutputs > 0)
            activities |= TitleBarActivities.Output;
        if (runningAiJobs > 0 || runningAgents > 0)
            activities |= TitleBarActivities.AiJob;
        if (update.IsBusy)
            activities |= TitleBarActivities.Update;
        if (htmlRenderer.IsBusy)
            activities |= TitleBarActivities.HtmlRenderer;

        return activities;
    }

    private static int CountRunningJobs(AiJobMonitorSnapshot snapshot, IAiJobKindRegistry jobKinds)
    {
        return snapshot.Jobs.Count(job =>
        {
            try
            {
                return jobKinds.GetStatus(job).ShouldPoll;
            }
            catch
            {
                // A job whose status cannot be resolved is not known to be running.
                return false;
            }
        });
    }

    private sealed record GraphicsStatus(
        string? Device,
        string Api,
        string? VideoMemory,
        bool Supports3DRendering,
        string? MaxRenderBufferSize);
}
