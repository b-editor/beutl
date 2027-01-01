using Avalonia.Controls;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

// How the selected keyframes are reached: the button in the bar names it, and opens the list that changes it.
public partial class GraphEditorView
{
    internal Flyout? EasingList { get; private set; }

    private void ShowSelectedEasing(GraphEditorViewModel model, IKeyFrame[] keyFrames, bool canEdit)
    {
        Easing? easing = KeyFrameEasings.FindCommon(keyFrames);
        EasingButton.IsEnabled = canEdit && keyFrames.Length > 0;
        EasingButtonCurve.IsVisible = easing is not null;
        EasingButtonCurve.Easing = easing;
        // One with values changes in place, too.
        EasingButtonCurve.InvalidateVisual();
        EasingButtonText.Text = easing is not null ? EasingItems.GetName(easing, model.EditorContext.GetRequiredService<LibraryService>())
            : keyFrames.Length > 0 ? Strings.Easing_Several
            : Strings.Easing;
    }

    // At the button, or at the keyframe whose menu asked for it.
    private void ShowEasingList(Control target, PlacementMode placement)
    {
        if (EasingList?.IsOpen != true && DataContext is GraphEditorViewModel model && model.CanSetEasingOfSelection())
            EasingList = CreateEasings(model).ShowList(target, placement);
    }

    internal void AddEasings(FAMenuFlyout menu, Control target)
    {
        if (DataContext is not GraphEditorViewModel model) return;

        KeyFrameEasings.ReplaceItems(menu, CreateEasings(model).CreateMenuItems(
            model.CanSetEasingOfSelection(), () => ShowEasingList(target, PlacementMode.BottomEdgeAlignedLeft)));
    }

    private KeyFrameEasings CreateEasings(GraphEditorViewModel model)
        => model.CreateEasingsOfSelection(() =>
        {
            InvalidateGraphPreview(model);
            model.RefreshVerticalRange();
            UpdateSelectionAdorner();
        });
}
