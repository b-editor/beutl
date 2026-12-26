using Avalonia.Collections;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

// A list of changes as flat rows. An element's changes follow its row while it is expanded, and what is expanded is
// kept when the list is shown again with newer changes.
internal sealed class VersionChangeListViewModel : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<VersionChangeListViewModel>();
    private readonly Action<VersionChangeTarget, SceneLocateOptions> _locate;
    private readonly Func<ProjectRevision, string, CancellationToken, Task<string>> _loadDiff;
    private readonly HashSet<string> _collapsedElements = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedDiffs = new(StringComparer.Ordinal);
    private List<VersionChangeRowViewModel> _topRows = [];

    public VersionChangeListViewModel(
        Action<VersionChangeTarget, SceneLocateOptions> locate,
        Func<ProjectRevision, string, CancellationToken, Task<string>> loadDiff
    )
    {
        _locate = locate;
        _loadDiff = loadDiff;
    }

    public AvaloniaList<VersionChangeRowViewModel> Rows { get; } = [];

    public ReactivePropertySlim<VersionChangeRowViewModel?> SelectedRow { get; } = new();

    public ReactivePropertySlim<string> Summary { get; } = new(string.Empty);

    public ReactivePropertySlim<bool> IsComputing { get; } = new();

    // Computed, with nothing to show.
    public ReactivePropertySlim<bool> IsEmpty { get; } = new();

    public VersionChangeListContent? Content { get; private set; }

    // reformat rebuilds the rows even for the same changes, as for another time display setting.
    public void Show(VersionChangeListContent content, VersionChangeRowFormatter formatter, bool reformat = false)
    {
        // Notifications follow every save, and most leave the changes as they were: the rows then stay, so an open
        // diff, the selection and the scroll position do not move.
        if (
            !reformat
            && Content is { } shown
            && ReferenceEquals(shown.Changes, content.Changes)
            && shown.OmittedFileCount == content.OmittedFileCount
            && shown.IsFileListOnly == content.IsFileListOnly
        )
        {
            Content = content;
            ReloadOpenDiffs(Rows, content.Revision);
            return;
        }

        string? selectedKey = SelectedRow.Value?.Key;
        Content = content;
        List<VersionChangeRowViewModel> built = VersionChangeRowBuilder.Build(
            content,
            formatter,
            key => !_collapsedElements.Contains(key),
            key => _expandedDiffs.Contains(key),
            OnExpandedChanged,
            OnDiffExpandedChanged
        );
        _topRows = Reconcile(built, _topRows);
        var rows = new List<VersionChangeRowViewModel>(_topRows.Count);
        foreach (VersionChangeRowViewModel row in _topRows)
        {
            rows.Add(row);
            if (row is VersionChangeElementRowViewModel { IsExpanded.Value: true } element)
            {
                rows.AddRange(element.Children);
            }
        }

        SyncRows(rows);
        SelectedRow.Value = selectedKey is null ? null : rows.Find(row => row.Key == selectedKey);
        Summary.Value = VersionChangeRowBuilder.Summarize(content);
        IsEmpty.Value = rows.Count == 0;
        ReloadOpenDiffs(rows, content.Revision);
    }

    // A row whose key stays takes the newer row's data in place, so the list neither replaces it nor moves its
    // scroll position, and an open diff keeps its lines. The newer duplicates and the rows that are gone are disposed.
    private static List<T> Reconcile<T>(IReadOnlyList<T> built, IReadOnlyList<T> previous)
        where T : VersionChangeRowViewModel
    {
        var existing = new Dictionary<string, T>(previous.Count, StringComparer.Ordinal);
        foreach (T row in previous)
        {
            existing.TryAdd(row.Key, row);
        }

        var rows = new List<T>(built.Count);
        foreach (T row in built)
        {
            if (!existing.Remove(row.Key, out T? kept))
            {
                rows.Add(row);
                continue;
            }

            if (kept.GetType() != row.GetType())
            {
                DisposeRow(kept);
                rows.Add(row);
                continue;
            }

            if (
                kept is VersionChangeElementRowViewModel keptElement
                && row is VersionChangeElementRowViewModel builtElement
            )
            {
                keptElement.SetChildren(Reconcile(builtElement.Children, keptElement.Children));
            }

            kept.UpdateFrom(row);
            row.Dispose();
            rows.Add(kept);
        }

        foreach (T row in existing.Values)
        {
            DisposeRow(row);
        }

        return rows;
    }

    private static void DisposeRow(VersionChangeRowViewModel row)
    {
        row.Dispose();
        if (row is VersionChangeElementRowViewModel element)
        {
            foreach (VersionChangeItemRowViewModel child in element.Children)
            {
                child.Dispose();
            }
        }
    }

    // The list changes only where rows came or went, so it is never reset and never shows itself empty in between.
    private void SyncRows(List<VersionChangeRowViewModel> rows)
    {
        var newIndexes = new Dictionary<string, int>(rows.Count, StringComparer.Ordinal);
        for (int index = 0; index < rows.Count; index++)
        {
            newIndexes.TryAdd(rows[index].Key, index);
        }

        int i = 0;
        int j = 0;
        while (j < rows.Count)
        {
            if (i < Rows.Count)
            {
                string key = Rows[i].Key;
                if (key == rows[j].Key)
                {
                    if (!ReferenceEquals(Rows[i], rows[j]))
                    {
                        Rows[i] = rows[j];
                    }

                    i++;
                    j++;
                    continue;
                }

                // A row that does not come later is gone; one that does waits for the rows inserted before it.
                if (!newIndexes.TryGetValue(key, out int later) || later < j)
                {
                    Rows.RemoveAt(i);
                    continue;
                }
            }

            Rows.Insert(i++, rows[j++]);
        }

        if (Rows.Count > i)
        {
            Rows.RemoveRange(i, Rows.Count - i);
        }
    }

    private void ReloadOpenDiffs(IEnumerable<VersionChangeRowViewModel> rows, ProjectRevision revision)
    {
        foreach (VersionChangeRowViewModel row in rows)
        {
            if (row is VersionChangeFileRowViewModel { IsDiffExpanded.Value: true } file)
            {
                file.DiffLoad = LoadDiffAsync(file, revision);
            }
        }
    }

    public void Clear()
    {
        Content = null;
        SelectedRow.Value = null;
        Rows.Clear();
        foreach (VersionChangeRowViewModel row in _topRows)
        {
            DisposeRow(row);
        }

        _topRows = [];
        Summary.Value = string.Empty;
        IsEmpty.Value = false;
        IsComputing.Value = false;
    }

    // A click selects, seeks and flashes the place on the timeline. Only a row's buttons bring Element Property or the
    // Graph Editor to the front.
    public void Locate(VersionChangeRowViewModel row) => Locate(row, SceneLocateOptions.None);

    public void RevealProperties(VersionChangeItemRowViewModel row) => Locate(row, SceneLocateOptions.RevealProperties);

    public void OpenGraphEditor(VersionChangeItemRowViewModel row) => Locate(row, SceneLocateOptions.OpenGraphEditor);

    private void Locate(VersionChangeRowViewModel row, SceneLocateOptions options)
    {
        if (row.Target is { } target)
        {
            _locate(target, options);
        }
    }

    private void OnExpandedChanged(VersionChangeElementRowViewModel element)
    {
        int index = Rows.IndexOf(element);
        if (element.IsExpanded.Value)
        {
            _collapsedElements.Remove(element.Key);
            if (index >= 0)
            {
                Rows.InsertRange(index + 1, element.Children);
            }
        }
        else
        {
            _collapsedElements.Add(element.Key);
            if (index >= 0)
            {
                Rows.RemoveRange(index + 1, element.Children.Count);
            }
        }
    }

    private void OnDiffExpandedChanged(VersionChangeFileRowViewModel file)
    {
        if (file.IsDiffExpanded.Value)
        {
            _expandedDiffs.Add(file.Key);
            if (Content is { } content)
            {
                file.DiffLoad = LoadDiffAsync(file, content.Revision);
            }
        }
        else
        {
            _expandedDiffs.Remove(file.Key);
            file.CancelDiffLoad();
            file.IsDiffLoading.Value = false;
        }
    }

    private async Task LoadDiffAsync(VersionChangeFileRowViewModel file, ProjectRevision revision)
    {
        CancellationToken cancellationToken = file.BeginDiffLoad();
        // Lines already shown stay while they are read again, so only a first read shows the ring.
        file.IsDiffLoading.Value = file.DiffLines.Count == 0;
        try
        {
            string diff = await _loadDiff(revision, file.Path, cancellationToken);
            IReadOnlyList<VersionControlDiffLineViewModel> lines = await Task.Run(
                () => VersionControlDiffLineViewModel.Parse(diff, cancellationToken),
                cancellationToken
            );
            if (cancellationToken.IsCancellationRequested || file.DiffLines.SequenceEqual(lines))
            {
                return;
            }

            file.DiffLines.Clear();
            file.DiffLines.AddRange(lines);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read the line diff of {Path}.", file.Path);
            file.DiffLines.Clear();
            file.DiffLines.Add(new VersionControlDiffLineViewModel(ex.Message, VersionControlDiffLineKind.Context));
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                file.IsDiffLoading.Value = false;
            }
        }
    }

    public void Dispose()
    {
        Clear();
        SelectedRow.Dispose();
        Summary.Dispose();
        IsComputing.Dispose();
        IsEmpty.Dispose();
    }
}
