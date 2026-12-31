using Avalonia.Controls;
using Beutl.Editor.Services.Captions;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.Helpers;

// A paste has no control to choose at, and chooses in the window that shows the editors of host.
internal sealed class CaptionTemplateChooser(IEditorWindowHost? host = null)
{
    private CaptionTemplateId? _lastChoice;

    public Task<CaptionTemplate?> ChooseForPasteAsync(IReadOnlyList<CaptionTemplate> templates)
    {
        if (host?.FindWindow() is { } window)
            return ChooseAsync(window, templates);

        // Nobody can choose in a window that has closed, so it counts as canceled.
        return Task.FromResult(host?.IsWindowClosed == true ? null : templates[0]);
    }

    // The current one has a mark.
    public async Task<CaptionTemplate?> ChooseAsync(Control target, IReadOnlyList<CaptionTemplate> templates, string? current = null)
    {
        var closed = new TaskCompletionSource<CaptionTemplate?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CaptionTemplate? chosen = null;
        // The pointer rests on the first template, so taking it needs one click and no move.
        var menu = new FAMenuFlyout { HorizontalOffset = -12, VerticalOffset = -48 };
        menu.Items.Add(new FAMenuFlyoutItem { Text = Strings.Subtitle_Template, IsEnabled = false });
        foreach (CaptionTemplate template in templates.OrderByDescending(item => item.Descriptor.Id == _lastChoice))
        {
            FAMenuFlyoutItemBase entry = current == null
                ? new FAMenuFlyoutItem { Text = template.Descriptor.Name }
                : new FAToggleMenuFlyoutItem { Text = template.Descriptor.Name, IsChecked = template.Descriptor.Id.Value == current };
            entry.AddHandler(FAMenuFlyoutItem.ClickEvent, (_, _) => chosen = template);
            menu.Items.Add(entry);
        }

        // An item reports its click before the menu closes.
        menu.Closed += (_, _) => closed.TrySetResult(chosen);

        // A file dragged from another app leaves that app in front, where a click would only bring Beutl back.
        (TopLevel.GetTopLevel(target) as Window)?.Activate();
        menu.ShowAt(target, true);
        CaptionTemplate? result = await closed.Task;
        if (result is not null) _lastChoice = result.Descriptor.Id;
        return result;
    }
}
