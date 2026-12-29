using Beutl.Editor.Components.OutputTab;
using Beutl.Language;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.Editor.Components.Helpers;

// A file that is still on its way from another computer. Ratio is how much of it is there, from 0 to 1.
internal sealed record MediaArrival(string File, double Ratio)
{
    // Beside the name of what uses it.
    public string ShortText => string.Format(ExportStrings.Receiving, ExportFormat.Percent(Ratio));

    public string Text => string.Format(SyncStrings.Arriving, Path.GetFileName(File), ExportFormat.Percent(Ratio));
}

// The elements of a scene whose media are still on their way from another computer. Used on the UI thread.
internal sealed class MediaArrivals : IDisposable
{
    private static readonly IReadOnlyDictionary<Element, MediaArrival> s_none = new Dictionary<Element, MediaArrival>();

    private readonly Func<IReadOnlyList<MediaReference>> _getReferences;
    private readonly ReactivePropertySlim<IReadOnlyDictionary<Element, MediaArrival>> _elements = new(s_none);
    private readonly IDisposable _subscription;
    private IReadOnlyDictionary<string, double> _files = new Dictionary<string, double>();

    // files has everything that is to come, also for other projects, by its full path. getReferences gives the media that the scene uses.
    public MediaArrivals(IObservable<IReadOnlyDictionary<string, double>> files, Func<IReadOnlyList<MediaReference>> getReferences)
    {
        _getReferences = getReferences;
        _subscription = files.Subscribe(Update);
    }

    public IReadOnlyReactiveProperty<IReadOnlyDictionary<Element, MediaArrival>> Elements => _elements;

    // The scene uses other media now.
    public void Refresh() => Update(_files);

    private void Update(IReadOnlyDictionary<string, double> files)
    {
        _files = files;
        if (files.Count == 0)
        {
            _elements.Value = s_none;
            return;
        }

        var elements = new Dictionary<Element, MediaArrival>();
        foreach (MediaReference reference in _getReferences())
        {
            if (reference.Element is not { } element || MissingMediaService.GetUri(reference.Value) is not { IsFile: true } uri) continue;

            string file = Path.GetFullPath(uri.LocalPath);
            // Of several, the one that is there last.
            if (files.TryGetValue(file, out double ratio) && (!elements.TryGetValue(element, out MediaArrival? known) || ratio < known.Ratio))
                elements[element] = new MediaArrival(file, ratio);
        }

        _elements.Value = elements.Count > 0 ? elements : s_none;
    }

    public void Dispose()
    {
        _subscription.Dispose();
        _elements.Dispose();
    }
}
