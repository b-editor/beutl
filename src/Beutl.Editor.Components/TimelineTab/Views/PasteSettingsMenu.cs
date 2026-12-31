using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Services.PrimitiveImpls;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.TimelineTab.Views;

// The kinds of settings that the copied element has for the chosen ones. A click on one pastes it.
internal static class PasteSettingsMenu
{
    // choose opens the list of all of them.
    public static void Populate(
        FAMenuFlyoutSubItem menu, TimelineTabViewModel timeline, PastedSettings? settings, IReadOnlyCollection<SettingKind>? last,
        Action<PastedSettings> choose)
    {
        menu.Items.Clear();
        menu.IsVisible = settings is not null;
        if (settings is null) return;

        SettingKind[] all = [.. settings.Parts.Select(part => part.Kind)];
        if (all.Length > 1)
        {
            FAMenuFlyoutItem item = Add(Strings.PasteSettings_All, () => timeline.PasteSettings(settings, all));
            if (last is null)
                item.InputGesture = GetCommandGestureExtension.GetKeyGesture(typeof(TimelineTabExtension), TimelineTabExtension.PasteSettingsCommandId);
            menu.Items.Add(new FAMenuFlyoutSeparator());
        }

        foreach (ElementSettingPart part in settings.Parts)
        {
            FAMenuFlyoutItem item = Add(ElementSettingSummary.GetName(part), () => timeline.PasteSettings(settings, [part.Kind]));
            ItemDetail.SetText(item, ElementSettingSummary.Describe(part));
        }

        if (all.Length <= 1) return;

        menu.Items.Add(new FAMenuFlyoutSeparator());
        Add(Strings.PasteSettings_Choose, () => choose(settings));

        FAMenuFlyoutItem Add(string text, Action click)
        {
            var item = new FAMenuFlyoutItem { Text = text };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
            return item;
        }
    }
}
