using System.Collections.Immutable;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

internal enum TimelineNoticeKind
{
    Running,
    Done,
    // Done, but not all of it, or not at all.
    Caution,
}

internal sealed record TimelineNoticeAction(string Text, Action Run);

// A few words, one of which holds. Another one does it over.
internal sealed record TimelineNoticeChoice(string Name, IReadOnlyList<string> Words, int Selected, Action<int> Choose);

// What the timeline says of something it does with several elements, in place of the bar of the selection: how far it is, and then what
// came of it.
internal sealed record TimelineNotice(TimelineNoticeKind Kind, string Text)
{
    public TimelineNoticeChoice? Choice { get; init; }

    public ImmutableArray<TimelineNoticeAction> Actions { get; init; } = [];

    // What has changed on an element, which is a label on it for as long as the notice is there.
    public IReadOnlyDictionary<Element, string>? Labels { get; init; }

    public bool IsDone => Kind == TimelineNoticeKind.Done;

    public bool IsCaution => Kind == TimelineNoticeKind.Caution;

    public bool CanClose => Kind != TimelineNoticeKind.Running;
}
