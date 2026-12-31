using System.Collections.Immutable;
using Avalonia.Media;
using Avalonia.Threading;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.Editor.Components.AgentTab;

internal enum AgentElementChange
{
    Changed,
    Added,
    Removed,
}

// What an edit did to an element. Properties are the names of those it changed, as the user knows them.
internal sealed record AgentElementEdit(Element Element, AgentElementChange Change, ImmutableArray<string> Properties)
{
    // Beside the element, whose name is in sight on the timeline.
    public string ShortText => Change switch
    {
        AgentElementChange.Added => AgentStrings.EditMark_Added,
        AgentElementChange.Removed => FullText,
        _ => Format(AgentStrings.EditMark_Changed, PropertyText),
    };

    public string FullText => Change switch
    {
        AgentElementChange.Added => Format(AgentStrings.EditMark_ElementAdded, ElementKind.GetLabel(Element)),
        AgentElementChange.Removed => Format(AgentStrings.EditMark_ElementRemoved, ElementKind.GetLabel(Element)),
        _ => Format(AgentStrings.EditMark_ElementChanged, ElementKind.GetLabel(Element), PropertyText),
    };

    private string PropertyText => JoinNames(Properties);

    internal static string JoinNames(ImmutableArray<string> names) => names switch
    {
        [var only] => only,
        [var first, var second] => Format(AgentStrings.EditMark_Two, first, second),
        [var first, ..] => Format(AgentStrings.EditMark_More, first, names.Length - 1),
        _ => "",
    };

    internal static string Format(string format, params object[] args) => string.Format(CultureInfo.CurrentCulture, format, args);
}

// The first and the last commit of an agent's work that changed an element.
internal readonly record struct AgentElementCommits(long First, long Last);

// What an agent does in the scene: its last edit, which is the history's Commit, and every element it touched in the same work.
// Once the work is over, only what was deleted is left of the last edit, for its short time.
internal sealed record AgentEditMark(
    HistoryOrigin Author, Color Color, ImmutableArray<AgentElementEdit> Latest, long Commit,
    ImmutableDictionary<Element, AgentElementCommits> Touched, bool IsFinished)
{
    // With this many the frames are thin, and one tag stands for all.
    public const int ManyCount = 4;

    public bool IsOfMany => Latest.Length >= ManyCount;

    public static string GetText(IReadOnlyList<AgentElementEdit> edits) => edits is [var only] ? only.ShortText : GetCountText(edits);

    public static string GetFullText(IReadOnlyList<AgentElementEdit> edits) => edits is [var only] ? only.FullText : GetCountText(edits);

    private static string GetCountText(IReadOnlyList<AgentElementEdit> edits) => AgentElementEdit.Format(
        edits.All(edit => edit.Change == AgentElementChange.Added) ? AgentStrings.EditMark_ElementsAdded
        : edits.All(edit => edit.Change == AgentElementChange.Removed) ? AgentStrings.EditMark_ElementsRemoved
        : AgentStrings.EditMark_ElementsChanged, edits.Count);
}

// Marks what agents have just changed in an editor's scene, for the preview and the timeline. Each agent that works at the same
// time has a color of its own. A mark stays with the last edit while its agent works, and what is left of it afterwards goes
// with the next thing that the user does.
internal sealed class AgentEditMarks : IDisposable
{
    // They lie on pictures and on elements of any color. None is the blue of a selection or the amber of keyframes.
    public static readonly ImmutableArray<Color> Colors =
        [Color.FromRgb(0xB4, 0x9C, 0xFF), Color.FromRgb(0x5F, 0xD3, 0xBC), Color.FromRgb(0xF2, 0x8F, 0xC0), Color.FromRgb(0xB5, 0xD9, 0x5C)];

    // Of texts and icons on these colors.
    public static readonly Color TextColor = Color.FromRgb(0x17, 0x13, 0x1F);

    // An agent outside of Beutl does not say when it is done, and neither does one of the Agent tab outside of its turns.
    private static readonly TimeSpan s_idleTime = TimeSpan.FromSeconds(10);

    // How long the place of a deleted element is marked.
    private static readonly TimeSpan s_removedTime = TimeSpan.FromSeconds(2);

    private readonly ReactivePropertySlim<ImmutableArray<AgentEditMark>> _marks = new([]);
    private readonly ReactivePropertySlim<bool> _isWatched = new();
    private readonly HashSet<Guid> _turns = [];
    private readonly HashSet<Guid> _endedTurns = [];
    private readonly DispatcherTimer _idle = new() { Interval = s_idleTime };
    private readonly DispatcherTimer _removed = new() { Interval = s_removedTime };

    public AgentEditMarks()
    {
        _idle.Tick += (_, _) => FinishOutsideTurns();
        _removed.Tick += (_, _) => ForgetRemovedElements();
    }

    public IReadOnlyReactiveProperty<ImmutableArray<AgentEditMark>> Marks => _marks;

    // Whether an agent works here or has left marks, so that it matters where the elements are.
    public IReadOnlyReactiveProperty<bool> IsWatched => _isWatched;

    // What tells this about the edits, which ends with it.
    internal IDisposable? Source { get; set; }

    public void BeginTurn(Guid turnId)
    {
        _turns.Add(turnId);
        Update(_marks.Value);
    }

    public void EndTurn(Guid turnId)
    {
        _turns.Remove(turnId);
        _endedTurns.Add(turnId);
        Finish(mark => mark.Author.TurnId == turnId);
    }

    public void Show(HistoryOrigin author, ImmutableArray<AgentElementEdit> edits, long commit)
    {
        if (edits.IsEmpty) return;

        ImmutableArray<AgentEditMark> marks = _marks.Value;
        AgentEditMark? current = marks.FirstOrDefault(mark => !mark.IsFinished && mark.Author.IsSameActor(author) && mark.Author.TurnId == author.TurnId);
        // The next work of the same agent takes the place of what it left.
        if (current is null) marks = marks.RemoveAll(mark => mark.Author.IsSameActor(author));

        ImmutableDictionary<Element, AgentElementCommits> touched = current?.Touched ?? ImmutableDictionary<Element, AgentElementCommits>.Empty;
        foreach (AgentElementEdit edit in edits)
        {
            touched = edit.Change == AgentElementChange.Removed ? touched.Remove(edit.Element)
                : touched.SetItem(edit.Element, new(touched.TryGetValue(edit.Element, out AgentElementCommits commits) ? commits.First : commit, commit));
        }

        var next = new AgentEditMark(author, current?.Color ?? FindColor(marks), edits, commit, touched, IsFinished: false);
        Update(current is null ? marks.Add(next) : marks.Replace(current, next));

        if (author.TurnId is null) Restart(_idle);
        if (edits.Any(edit => edit.Change == AgentElementChange.Removed)) Restart(_removed);
        // An edit that waited for the user can come after the end of its turn, which then tells nothing more.
        if (author.TurnId is { } turnId && _endedTurns.Contains(turnId)) EndTurn(turnId);
    }

    // The commits after this one were undone, so what they changed is as it was.
    public void Revert(long lastCommit)
        => Update([
            .. _marks.Value.Select(mark => mark.Commit > lastCommit
                    ? mark with { Latest = [], Touched = mark.Touched.RemoveRange(mark.Touched.Where(item => item.Value.First > lastCommit).Select(item => item.Key)) }
                    : mark)
                .Where(HasAnything),
        ]);

    // The user goes on, and has seen what is over.
    public void DismissFinished() => Update(_marks.Value.RemoveAll(mark => mark.IsFinished));

    public Color? FindColor(Guid threadId) => _marks.Value.FirstOrDefault(mark => mark.Author.ThreadId == threadId)?.Color;

    internal void FinishOutsideTurns()
    {
        _idle.Stop();
        Finish(mark => mark.Author.TurnId is null);
    }

    internal void ForgetRemovedElements()
    {
        _removed.Stop();
        Update([
            .. _marks.Value.Select(mark => mark with { Latest = mark.Latest.RemoveAll(edit => edit.Change == AgentElementChange.Removed) })
                .Where(HasAnything),
        ]);
    }

    public void Dispose()
    {
        Source?.Dispose();
        _idle.Stop();
        _removed.Stop();
        _marks.Dispose();
        _isWatched.Dispose();
    }

    private void Finish(Func<AgentEditMark, bool> isOver)
        => Update([
            .. _marks.Value.Select(mark => !mark.IsFinished && isOver(mark)
                    ? mark with { IsFinished = true, Latest = mark.Latest.RemoveAll(edit => edit.Change != AgentElementChange.Removed) }
                    : mark)
                .Where(HasAnything),
        ]);

    private static bool HasAnything(AgentEditMark mark) => !mark.Latest.IsEmpty || !mark.Touched.IsEmpty;

    private void Update(ImmutableArray<AgentEditMark> marks)
    {
        _isWatched.Value = _turns.Count > 0 || !marks.IsEmpty;
        if (!marks.SequenceEqual(_marks.Value)) _marks.Value = marks;
    }

    // The first that no other mark has.
    private static Color FindColor(ImmutableArray<AgentEditMark> marks)
        => Colors.Except(marks.Select(mark => mark.Color)).FirstOrDefault(Colors[marks.Length % Colors.Length]);

    private static void Restart(DispatcherTimer timer)
    {
        timer.Stop();
        timer.Start();
    }
}
