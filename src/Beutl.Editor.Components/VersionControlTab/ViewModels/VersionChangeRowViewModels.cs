using System.ComponentModel;
using Avalonia.Collections;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Controls;
using Beutl.Editor.VersionControl;
using Beutl.Editor.VersionControl.Changes;
using FluentIcons.Common;
using Reactive.Bindings;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

// Where a row takes the editor: the scene its changes were grouped under, the element and the change.
internal sealed record VersionChangeTarget(string ScenePath, ElementChanges? Element, ProjectChange? Change);

// One row of the flat change list.
internal abstract class VersionChangeRowViewModel : INotifyPropertyChanged, IDisposable
{
    public event PropertyChangedEventHandler? PropertyChanged;

    // Identifies the row across recomputations.
    public abstract string Key { get; }

    public virtual VersionChangeTarget? Target => null;

    // Headings and notes take no clicks or focus.
    public virtual bool IsInteractive => false;

    // Takes what a row built for newer changes shows, so the list keeps this row, its state and its place. The newer
    // row has the same type and key.
    internal void UpdateFrom(VersionChangeRowViewModel newer)
    {
        CopyFrom(newer);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    protected abstract void CopyFrom(VersionChangeRowViewModel newer);

    public virtual void Dispose()
    {
    }
}

internal sealed class VersionChangeSceneRowViewModel(string scenePath, string name) : VersionChangeRowViewModel
{
    public override string Key { get; } = $"scene:{scenePath}";

    public string Name { get; private set; } = name;

    protected override void CopyFrom(VersionChangeRowViewModel newer)
        => Name = ((VersionChangeSceneRowViewModel)newer).Name;
}

internal sealed class VersionChangeSectionRowViewModel(string key, string text) : VersionChangeRowViewModel
{
    public override string Key { get; } = key;

    public string Text { get; private set; } = text;

    protected override void CopyFrom(VersionChangeRowViewModel newer)
        => Text = ((VersionChangeSectionRowViewModel)newer).Text;
}

internal sealed class VersionChangeNoteRowViewModel(string key, string text) : VersionChangeRowViewModel
{
    public override string Key { get; } = key;

    public string Text { get; private set; } = text;

    protected override void CopyFrom(VersionChangeRowViewModel newer)
        => Text = ((VersionChangeNoteRowViewModel)newer).Text;
}

// The list disposes an element's change rows, as a newer element row can hand them over to this one.
internal sealed class VersionChangeElementRowViewModel : VersionChangeRowViewModel
{
    private readonly string _scenePath;

    public VersionChangeElementRowViewModel(
        string scenePath,
        ElementChanges element,
        string detail,
        IReadOnlyList<VersionChangeItemRowViewModel> children,
        bool isExpanded,
        Action<VersionChangeElementRowViewModel> expandedChanged)
    {
        _scenePath = scenePath;
        Element = element;
        Detail = detail;
        Children = children;
        Key = ElementKey(scenePath, element.ElementId);
        AccentBrush = new ImmutableSolidColorBrush(element.AccentColor.ToAvaColor());
        BadgeText = GetBadgeText(element.Status);
        IsExpanded = new ReactivePropertySlim<bool>(isExpanded);
        IsExpanded.Skip(1).Subscribe(_ => expandedChanged(this));
    }

    public ElementChanges Element { get; private set; }

    public string Name => Element.Name;

    public string Detail { get; private set; }

    public IBrush AccentBrush { get; private set; }

    public bool IsAdded => Element.Status == ElementChangeStatus.Added;

    public bool IsRemoved => Element.Status == ElementChangeStatus.Removed;

    public string? BadgeText { get; private set; }

    public bool HasBadge => BadgeText is not null;

    public IReadOnlyList<VersionChangeItemRowViewModel> Children { get; private set; }

    public bool HasChildren => Children.Count > 0;

    public ReactivePropertySlim<bool> IsExpanded { get; }

    public override string Key { get; }

    public override VersionChangeTarget Target => new(_scenePath, Element, null);

    public override bool IsInteractive => true;

    internal static string ElementKey(string scenePath, Guid elementId) => $"element:{scenePath}:{elementId}";

    internal void SetChildren(IReadOnlyList<VersionChangeItemRowViewModel> children) => Children = children;

    protected override void CopyFrom(VersionChangeRowViewModel newer)
    {
        var row = (VersionChangeElementRowViewModel)newer;
        Element = row.Element;
        Detail = row.Detail;
        AccentBrush = row.AccentBrush;
        BadgeText = row.BadgeText;
    }

    private static string? GetBadgeText(ElementChangeStatus status)
        => status switch
        {
            ElementChangeStatus.Added => Strings.VersionChange_Added,
            ElementChangeStatus.Removed => Strings.VersionChange_Removed,
            _ => null,
        };

    public override void Dispose()
    {
        IsExpanded.Dispose();
    }
}

internal sealed class VersionChangeItemRowViewModel : VersionChangeRowViewModel
{
    private VersionChangeTarget _target;

    public VersionChangeItemRowViewModel(
        string key,
        VersionChangeTarget target,
        Icon icon,
        string title,
        string? timeText,
        (string Text, IBrush? Swatch)? oldValue,
        (string Text, IBrush? Swatch)? newValue,
        bool canRevealProperties,
        bool canOpenGraphEditor)
    {
        Key = key;
        _target = target;
        Icon = icon;
        Title = title;
        TimeText = timeText;
        OldText = oldValue?.Text;
        OldSwatch = oldValue?.Swatch;
        NewText = newValue?.Text;
        NewSwatch = newValue?.Swatch;
        CanRevealProperties = canRevealProperties;
        CanOpenGraphEditor = canOpenGraphEditor;
    }

    public override string Key { get; }

    public override VersionChangeTarget Target => _target;

    public override bool IsInteractive => true;

    public ProjectChange Change => _target.Change!;

    public bool IsSceneItem => _target.Element is null;

    public Icon Icon { get; private set; }

    public string Title { get; private set; }

    public string? TimeText { get; private set; }

    public bool HasTime => TimeText is not null;

    public string? Path => Change.Path;

    public bool HasPath => Path is not null;

    public string? OldText { get; private set; }

    public IBrush? OldSwatch { get; private set; }

    public bool HasOldValue => OldText is not null;

    public bool HasOldSwatch => OldSwatch is not null;

    public string? NewText { get; private set; }

    public IBrush? NewSwatch { get; private set; }

    public bool HasNewValue => NewText is not null;

    public bool HasNewSwatch => NewSwatch is not null;

    public bool HasArrow => HasOldValue && HasNewValue;

    public bool HasDetail => HasPath || HasOldValue || HasNewValue;

    public bool CanRevealProperties { get; private set; }

    public bool CanOpenGraphEditor { get; private set; }

    public bool HasActions => CanRevealProperties || CanOpenGraphEditor;

    protected override void CopyFrom(VersionChangeRowViewModel newer)
    {
        var row = (VersionChangeItemRowViewModel)newer;
        _target = row._target;
        Icon = row.Icon;
        Title = row.Title;
        TimeText = row.TimeText;
        OldText = row.OldText;
        OldSwatch = row.OldSwatch;
        NewText = row.NewText;
        NewSwatch = row.NewSwatch;
        CanRevealProperties = row.CanRevealProperties;
        CanOpenGraphEditor = row.CanOpenGraphEditor;
    }
}

internal sealed class VersionChangeFileRowViewModel : VersionChangeRowViewModel
{
    private CancellationTokenSource? _diffCancellation;

    public VersionChangeFileRowViewModel(
        OtherFileChange change,
        bool isDiffExpanded,
        Action<VersionChangeFileRowViewModel> diffExpandedChanged)
    {
        Key = FileKey(change.Path);
        (Change, StatusText, Detail) = Describe(change);
        IsDiffExpanded = new ReactivePropertySlim<bool>(isDiffExpanded && change.IsText);
        DiffToggleText = IsDiffExpanded
            .Select(static expanded => expanded ? Strings.VersionChange_HideDiff : Strings.VersionChange_ShowDiff)
            .ToReadOnlyReactivePropertySlim(Strings.VersionChange_ShowDiff)!;
        IsDiffExpanded.Skip(1).Subscribe(_ => diffExpandedChanged(this));
    }

    public OtherFileChange Change { get; private set; }

    public override string Key { get; }

    public override bool IsInteractive => true;

    public string StatusText { get; private set; }

    public string Path => Change.Path;

    // The file of a transcript has a name that says nothing to a user.
    public string Title => ProjectTranscriptFiles.IsTranscript(Path) ? Strings.Transcript : Path;

    public string Detail { get; private set; }

    public bool IsText => Change.IsText;

    public ReactivePropertySlim<bool> IsDiffExpanded { get; }

    public ReadOnlyReactivePropertySlim<string> DiffToggleText { get; }

    public ReactivePropertySlim<bool> IsDiffLoading { get; } = new();

    public AvaloniaList<VersionControlDiffLineViewModel> DiffLines { get; } = [];

    // Test seam: the latest load of the line diff.
    internal Task DiffLoad { get; set; } = Task.CompletedTask;

    internal static string FileKey(string path) => $"file:{path}";

    internal CancellationToken BeginDiffLoad()
    {
        CancelDiffLoad();
        _diffCancellation = new CancellationTokenSource();
        return _diffCancellation.Token;
    }

    internal void CancelDiffLoad()
    {
        _diffCancellation?.Cancel();
        _diffCancellation?.Dispose();
        _diffCancellation = null;
    }

    protected override void CopyFrom(VersionChangeRowViewModel newer)
    {
        (Change, StatusText, Detail) = Describe(((VersionChangeFileRowViewModel)newer).Change);
        if (!IsText)
        {
            IsDiffExpanded.Value = false;
            DiffLines.Clear();
        }
    }

    private static (OtherFileChange Change, string StatusText, string Detail) Describe(OtherFileChange change)
    {
        string statusText = change.Status switch
        {
            FileChangeStatus.Added => "A",
            FileChangeStatus.Deleted => "D",
            FileChangeStatus.Renamed => "R",
            _ => "M",
        };
        string status = change.Status switch
        {
            FileChangeStatus.Added => Strings.VersionChange_Added,
            FileChangeStatus.Deleted => Strings.VersionChange_Deleted,
            _ => Strings.VersionChange_Modified,
        };
        string kind = change.IsText ? Strings.VersionChange_TextFile : Strings.VersionChange_BinaryFile;
        return (change, statusText, $"{status} · {kind}");
    }

    public override void Dispose()
    {
        CancelDiffLoad();
        DiffToggleText.Dispose();
        IsDiffExpanded.Dispose();
        IsDiffLoading.Dispose();
    }
}
