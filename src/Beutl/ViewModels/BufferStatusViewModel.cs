using Avalonia.Threading;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Models;
using Beutl.Models;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public sealed class BufferStatusViewModel : IBufferStatus, IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly EditViewModel _editViewModel;
    private readonly object _blocksLock = new();
    private CancellationTokenSource? _cts;
    private FrameCacheManager? _lastBlocksManager;
    private long _lastBlocksVersion;

    public BufferStatusViewModel(EditViewModel editViewModel)
    {
        _editViewModel = editViewModel;
        var timelineOptionsProvider = editViewModel.GetRequiredService<ITimelineOptionsProvider>();

        Start = StartTime
            .CombineLatest(timelineOptionsProvider.Scale)
            .Select(v => v.First.TimeToPixel(v.Second))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        End = EndTime
            .CombineLatest(timelineOptionsProvider.Scale)
            .Select(v => v.First.TimeToPixel(v.Second))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        editViewModel
            .FrameCacheManager.Select(v =>
                Observable
                    .FromEvent<FrameCacheManager.BlocksUpdate>(
                        h => v.BlocksUpdatedWithVersion += h,
                        h => v.BlocksUpdatedWithVersion -= h
                    )
                    .Select(update => (Manager: v, Update: update))
            )
            .Switch()
            .Subscribe(tuple => OnFrameCacheManagerBlocksUpdated(tuple.Manager, tuple.Update))
            .DisposeWith(_disposables);
    }

    private void OnFrameCacheManagerBlocksUpdated(FrameCacheManager manager, FrameCacheManager.BlocksUpdate update)
    {
        CancellationTokenSource cts;
        lock (_blocksLock)
        {
            if (!ReferenceEquals(_lastBlocksManager, manager))
            {
                _lastBlocksManager = manager;
                _lastBlocksVersion = 0;
            }

            if (update.Version <= _lastBlocksVersion)
            {
                return;
            }

            _lastBlocksVersion = update.Version;
            _cts?.Cancel();
            _cts = cts = new CancellationTokenSource();
        }

        Dispatcher.UIThread.InvokeAsync(
            () =>
            {
                if (cts.IsCancellationRequested)
                    return;

                CacheBlocks.Value = update
                    .Blocks.Select(v => new CacheBlock(
                        _editViewModel.Player.GetFrameRate(),
                        v.Start,
                        v.Length,
                        v.IsLocked
                    ))
                    .ToArray();
            },
            DispatcherPriority.Background,
            cts.Token
        );
    }

    public ReactivePropertySlim<MediaTime> StartTime { get; } = new();

    public ReactivePropertySlim<MediaTime> EndTime { get; } = new();

    public ReadOnlyReactivePropertySlim<double> Start { get; }

    IReadOnlyReactiveProperty<double> IBufferStatus.Start => Start;

    public ReadOnlyReactivePropertySlim<double> End { get; }

    IReadOnlyReactiveProperty<double> IBufferStatus.End => End;

    public ReactivePropertySlim<CacheBlock[]> CacheBlocks { get; } = new([]);

    IReadOnlyReactiveProperty<CacheBlock[]> IBufferStatus.CacheBlocks => CacheBlocks;

    public void UpdateBlocks()
    {
        _editViewModel.FrameCacheManager.Value?.UpdateBlocks();
    }

    public void ClearCache()
    {
        _editViewModel.FrameCacheManager.Value?.Clear();
    }

    public void LockCache(int startFrame, int endFrame)
    {
        _editViewModel.FrameCacheManager.Value?.Lock(startFrame, endFrame);
    }

    public void UnlockCache(int startFrame, int endFrame)
    {
        _editViewModel.FrameCacheManager.Value?.Unlock(startFrame, endFrame);
    }

    public void DeleteCache(int startFrame, int endFrame)
    {
        _editViewModel.FrameCacheManager.Value?.DeleteAndUpdateBlocks([(startFrame, endFrame)]);
    }

    public long CalculateCacheByteCount(int startFrame, int endFrame)
    {
        return _editViewModel.FrameCacheManager.Value?.CalculateByteCount(startFrame, endFrame) ?? 0;
    }

    public void Dispose()
    {
        _disposables.Dispose();
        CacheBlocks.Value = [];
    }
}
