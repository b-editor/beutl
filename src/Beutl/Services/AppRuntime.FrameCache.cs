using System.Reactive.Linq;
using Beutl.Configuration;
using Beutl.Models;

namespace Beutl.Services;

// The frame caches of every editor of every window share this one budget, which follows the setting of
// the environment. An export clears every cache in the process through it, whichever window asked.
internal sealed partial class AppRuntime
{
    // A number or a path that is still being typed must not delete what is stored.
    private static readonly TimeSpan s_frameStorageSettingsDelay = TimeSpan.FromSeconds(2);

    private readonly Lazy<FrameStore> _frameStore;

    public FrameCacheBudget FrameCacheBudget { get; }

    // The rendered frames on the disk, of every scene that is edited in any window.
    public FrameStore FrameStore => _frameStore.Value;

    public void DisposeFrameStore()
    {
        if (_frameStore.IsValueCreated) _frameStore.Value.Dispose();
    }

    private FrameStore CreateFrameStore()
    {
        EditorConfig config = Configuration.EditorConfig;
        return new FrameStore(
            FollowSlowly(config.FrameStoragePath.GetObservable()),
            FollowSlowly(config.FrameStorageMaxSize.GetObservable()).Select(static size => (long)(size * 1024 * 1024 * 1024)));

        static IObservable<T> FollowSlowly<T>(IObservable<T> values)
            => values.Take(1).Concat(values.Skip(1).Throttle(s_frameStorageSettingsDelay)).DistinctUntilChanged();
    }
}
