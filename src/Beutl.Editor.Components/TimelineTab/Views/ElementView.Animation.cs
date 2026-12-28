using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class ElementView
{
    // Each property with keyframes opens or closes its inline layer under the element.
    private void PopulateAnimationMenu(ElementViewModel viewModel, bool editable)
    {
        animationMenu.Items.Clear();
        AnimationMenuItem[] rows = editable ? [.. viewModel.GetAnimationMenu().Where(row => !row.Adapter.IsReadOnly)] : [];
        animationMenu.IsVisible = rows.Length > 0;
        if (rows.Length == 0) return;

        if (rows.Any(row => !viewModel.IsInlineShown(row.Adapter)))
        {
            var showAll = new FAMenuFlyoutItem { Text = Strings.ShowAllAnimations };
            showAll.Click += (_, _) => (DataContext as ElementViewModel)?.ShowAllInlines(rows.Select(row => row.Adapter));
            animationMenu.Items.Add(showAll);
            animationMenu.Items.Add(new FAMenuFlyoutSeparator());
        }

        foreach (AnimationMenuItem row in rows)
        {
            var item = new FAToggleMenuFlyoutItem { Text = row.Label, IsChecked = viewModel.IsInlineShown(row.Adapter) };
            item.Click += (_, _) => (DataContext as ElementViewModel)?.ToggleInline(row.Adapter);
            animationMenu.Items.Add(item);
        }

        if (viewModel.HasInlines)
        {
            animationMenu.Items.Add(new FAMenuFlyoutSeparator());
            var close = new FAMenuFlyoutItem { Text = Strings.InlineView_Close, Command = viewModel.FinishEditingAnimation };
            UsageTracking.SetFeature(close, "Timeline.FinishEditingAnimation");
            animationMenu.Items.Add(close);
            var moveToTop = new FAMenuFlyoutItem { Text = Strings.InlineView_MoveToTop, Command = viewModel.BringAnimationToTop };
            UsageTracking.SetFeature(moveToTop, "Timeline.BringAnimationToTop");
            animationMenu.Items.Add(moveToTop);
        }
    }
}
