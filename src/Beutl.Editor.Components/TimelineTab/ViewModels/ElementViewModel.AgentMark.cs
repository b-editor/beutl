using System.Collections.Immutable;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Editor.Components.AgentTab;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// How the timeline marks an element that an agent changed: in full while that is the agent's last edit, and with a dot after it.
internal sealed record ElementAgentMark(Color Color, string? Text)
{
    public bool IsLatest => Text is not null;

    public IBrush Brush { get; } = new ImmutableSolidColorBrush(Color);

    public static IBrush TextBrush { get; } = new ImmutableSolidColorBrush(AgentEditMarks.TextColor);

    // Of more than one agent, the last one that changed the element.
    public static ElementAgentMark? Find(ImmutableArray<AgentEditMark> marks, Element element)
    {
        AgentEditMark[] lastFirst = [.. marks.OrderByDescending(mark => mark.Commit)];
        return lastFirst.Select(mark => mark.Latest.FirstOrDefault(edit => edit.Element == element) is { } edit ? new ElementAgentMark(mark.Color, edit.ShortText) : null)
                   .FirstOrDefault(found => found is not null)
               ?? (lastFirst.FirstOrDefault(mark => mark.Touched.ContainsKey(element)) is { } touched ? new ElementAgentMark(touched.Color, null) : null);
    }
}

public sealed partial class ElementViewModel
{
    internal ReadOnlyReactivePropertySlim<ElementAgentMark?> AgentMark { get; private set; } = null!;

    private void InitializeAgentMark()
        => AgentMark = (Timeline.EditorContext.GetService<AgentEditMarks>()?.Marks ?? Observable.Return<ImmutableArray<AgentEditMark>>([]))
            .Select(marks => ElementAgentMark.Find(marks, Model))
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
}
