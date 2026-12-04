using System.Collections.ObjectModel;

namespace Beutl.Editor.Components.OutputTab.ViewModels;

// The running exports that a view shows, in the order they started. A row stays the same for as long as its export is
// shown. Used on the UI thread.
internal sealed class RunningOutputRows : IDisposable
{
    private readonly ObservableCollection<RunningOutputViewModel> _items = [];

    internal RunningOutputRows() => Items = new(_items);

    public ReadOnlyObservableCollection<RunningOutputViewModel> Items { get; }

    public void Show(IReadOnlyCollection<IRunningOutput> outputs)
    {
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            RunningOutputViewModel item = _items[i];
            if (outputs.Contains(item.Output))
                continue;

            _items.RemoveAt(i);
            item.Dispose();
        }

        int index = 0;
        foreach (IRunningOutput output in outputs)
        {
            if (index == _items.Count || _items[index].Output != output)
                _items.Insert(index, new RunningOutputViewModel(output));
            index++;
        }
    }

    public void Dispose() => Show([]);
}
