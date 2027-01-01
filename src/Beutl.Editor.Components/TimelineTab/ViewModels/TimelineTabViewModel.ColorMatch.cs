using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// Gives elements the colors of another one.
public sealed partial class TimelineTabViewModel
{
    internal bool CanMatchColor(Element clicked)
        => EditorContext.GetService<IPreviewColorMatcher>() is not null && ColorMatchEdits.Find(Scene, _selection.SelectedElements, clicked) is not null;

    internal void MatchColor(Element clicked)
    {
        if (ColorMatchEdits.Find(Scene, _selection.SelectedElements, clicked) is var (reference, targets))
            EditorContext.GetService<IPreviewColorMatcher>()?.StartColorMatch(reference, targets);
    }
}
