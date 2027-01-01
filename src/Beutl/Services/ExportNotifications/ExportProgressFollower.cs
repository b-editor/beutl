using System.Collections.Immutable;
using System.Runtime.Versioning;
using Beutl.Editor.Components.OutputTab;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;

namespace Beutl.Services.ExportNotifications;

// Where the system shows how far the exports are while Beutl is behind other windows. Used on the UI thread.
internal interface IExportProgressDisplay
{
    void Show(double ratio);

    void Clear();
}

// Shows how far the running exports are, as the export button does: their mean when there are several. Used on the UI thread.
internal sealed class ExportProgressFollower(IExportProgressDisplay display)
{
    private readonly ILogger _logger = Log.CreateLogger<ExportProgressFollower>();
    // Those of each window. One that no window started is in all of them.
    private readonly List<ImmutableArray<IRunningOutput>[]> _windows = [];
    private readonly SerialDisposable _progress = new();
    private ImmutableArray<IRunningOutput> _followed = [];
    private int? _shown;

    // Follows the exports of one window until the result is disposed.
    public IDisposable Follow(IObservable<ImmutableArray<IRunningOutput>> outputs)
    {
        ImmutableArray<IRunningOutput>[] own = [[]];
        _windows.Add(own);
        // One on another computer that loses its connection leaves the list on a thread of its own.
        IDisposable subscription = outputs.ObserveOnUIDispatcher().Subscribe(running =>
        {
            own[0] = running;
            Update();
        });
        return Disposable.Create(() =>
        {
            subscription.Dispose();
            _windows.Remove(own);
            Update();
        });
    }

    private void Update()
    {
        ImmutableArray<IRunningOutput> running = [.. _windows.SelectMany(own => own[0]).Distinct()];
        if (running.SequenceEqual(_followed)) return;

        _followed = running;
        if (running.IsEmpty)
        {
            _progress.Disposable = null;
            Show(null);
            return;
        }

        _progress.Disposable = running.Select(output => output.Progress.Select(progress => progress.Ratio ?? 0).DistinctUntilChanged())
            .CombineLatest(ratios => (int)(ratios.Average() * 100))
            .DistinctUntilChanged()
            .ObserveOnUIDispatcher()
            .Subscribe(percent => Show(percent));
    }

    private void Show(int? percent)
    {
        if (_shown == percent || (percent is not null && _followed.IsEmpty)) return;

        _shown = percent;
        try
        {
            if (percent is { } value) display.Show(value / 100d);
            else display.Clear();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The system does not show how far the exports are.");
        }
    }
}

internal static class ExportProgressDisplays
{
    // Follows the exports of a window for as long as it is open. The Dock and the like have one icon for Beutl, and Windows has
    // a button for each window.
    public static Func<Avalonia.Controls.Window, IObservable<ImmutableArray<IRunningOutput>>, IDisposable> ForCurrentOS()
    {
        if (OperatingSystem.IsWindows()) return FollowInTaskbar;

        IExportProgressDisplay? display = OperatingSystem.IsMacOS() ? new MacOSDockProgress()
            : OperatingSystem.IsLinux() ? new LinuxLauncherProgress()
            : null;
        if (display is null) return static (_, _) => Disposable.Empty;

        var follower = new ExportProgressFollower(display);
        return (_, outputs) => follower.Follow(outputs);
    }

    [SupportedOSPlatform("windows")]
    private static IDisposable FollowInTaskbar(Avalonia.Controls.Window window, IObservable<ImmutableArray<IRunningOutput>> outputs)
        => new ExportProgressFollower(new WindowsTaskbarProgress(window)).Follow(outputs);
}
