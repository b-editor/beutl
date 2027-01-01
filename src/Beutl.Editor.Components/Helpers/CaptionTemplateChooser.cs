using Avalonia.Controls;
using Beutl.Editor.Components.CaptionTemplates;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services.Captions;

namespace Beutl.Editor.Components.Helpers;

// Chooses a template by its picture. A paste has no control to choose at, and chooses in the window that shows the editors of
// host.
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

    // At the pointer, which rests on the first template.
    public Task<CaptionTemplate?> ChooseAsync(Control target, IReadOnlyList<CaptionTemplate> templates)
    {
        // A file dragged from another app leaves that app in front, where a click would only bring Beutl back.
        (TopLevel.GetTopLevel(target) as Window)?.Activate();
        return ShowAsync(target, templates, current: null, atPointer: true);
    }

    // The first template is the current one, if there is one.
    public Task<CaptionTemplate?> ChooseBelowAsync(Button button, IReadOnlyList<CaptionTemplate> templates, string? current)
        => PickerGuard.RunAsync(button, button, () => ShowAsync(button, templates, current, atPointer: false));

    private async Task<CaptionTemplate?> ShowAsync(
        Control target, IReadOnlyList<CaptionTemplate> templates, string? current, bool atPointer)
    {
        CaptionTemplate first = templates.FirstOrDefault(item => item.Descriptor.Id.Value == current)
            ?? templates.FirstOrDefault(item => item.Descriptor.Id == _lastChoice)
            ?? templates[0];
        using var picker = new CaptionTemplatePickerViewModel(
            templates, first, CoreObjectPickerHelper.GetRenderServices(target, target.DataContext));
        var flyout = new LibraryItemPickerFlyout(picker)
        {
            Title = Strings.Subtitle_Template,
            ClosesOnClickOutside = true,
            PutsFirstItemAtPointer = atPointer,
        };
        var closed = new TaskCompletionSource<CaptionTemplate?>(TaskCreationOptions.RunContinuationsAsynchronously);
        flyout.Confirmed += (_, _) => closed.TrySetResult(picker.SelectedItem.Value?.UserData as CaptionTemplate);
        flyout.Dismissed += (_, _) => closed.TrySetResult(null);
        PickerGuard.Show(target, flyout);

        CaptionTemplate? result = await closed.Task;
        if (result is not null) _lastChoice = result.Descriptor.Id;
        return result;
    }
}
