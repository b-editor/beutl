using System.Collections.Specialized;
using Avalonia.Threading;
using Beutl.Animation;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// The times at which an element's objects have keyframes, relative to its start. They are read from this element alone,
// after an edit of it, and only while someone shows them.
internal sealed class ElementKeyTimes : IDisposable
{
    private readonly Element _element;
    // Adding or removing a key raises no Edited, so the keys of each animation the times were read from are watched.
    private readonly Dictionary<IKeyFrameAnimation, NotifyCollectionChangedEventHandler> _watched =
        new(ReferenceEqualityComparer.Instance);
    private bool _isStale = true;
    private bool _isQueued;
    private bool _isDisposed;

    public ElementKeyTimes(Element element)
    {
        _element = element;
        element.Edited += OnEdited;
    }

    public ReactivePropertySlim<IReadOnlyList<MediaTime>> Times { get; } = new([]);

    // The times at which a loop repeats them.
    public ReactivePropertySlim<IReadOnlyList<MediaTime>> Repeats { get; } = new([]);

    // How often the times were read, for tests that check that an edit reads only its own element's.
    internal int ReadCount { get; private set; }

    // While nobody shows the times an edit only marks them as out of date, and they are read when they are shown again.
    public bool IsShown
    {
        get;
        set
        {
            field = value;
            if (value && _isStale && !_isDisposed) Read();
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _element.Edited -= OnEdited;
        foreach ((IKeyFrameAnimation animation, NotifyCollectionChangedEventHandler handler) in _watched)
            animation.KeyFrames.CollectionChanged -= handler;
        _watched.Clear();
        Times.Dispose();
        Repeats.Dispose();
    }

    private void OnEdited(object? sender, EventArgs e) => Invalidate();

    private void Invalidate()
    {
        _isStale = true;
        if (_isDisposed || !IsShown || _isQueued) return;

        // One read for all the edits of a gesture or a transaction.
        _isQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isQueued = false;
            if (_isStale && IsShown && !_isDisposed) Read();
        });
    }

    private void Read()
    {
        _isStale = false;
        ReadCount++;
        var found = new HashSet<IKeyFrameAnimation>(ReferenceEqualityComparer.Instance);
        IReadOnlyList<MediaTime> times = ElementAnimations.ReadMarkTimes(
            _element, animation => found.Add(animation), out IReadOnlyList<MediaTime> repeats);

        foreach (IKeyFrameAnimation animation in _watched.Keys.Where(item => !found.Contains(item)).ToArray())
        {
            animation.KeyFrames.CollectionChanged -= _watched[animation];
            _watched.Remove(animation);
        }

        foreach (IKeyFrameAnimation animation in found)
        {
            if (_watched.ContainsKey(animation)) continue;

            NotifyCollectionChangedEventHandler handler = (_, _) => Invalidate();
            animation.KeyFrames.CollectionChanged += handler;
            _watched.Add(animation, handler);
        }

        if (!times.SequenceEqual(Times.Value))
            Times.Value = times;
        if (!repeats.SequenceEqual(Repeats.Value))
            Repeats.Value = repeats;
    }
}
