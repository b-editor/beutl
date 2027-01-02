using Beutl.Editor.Services;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// Takes away what lies before or after the playhead of the elements that a split there would cut.
public sealed partial class TimelineTabViewModel
{
    // The element that the key and the palette trim from, as they split from it.
    internal ElementViewModel? TrimLead
        => _selection.SelectedObject.Value is Element element && GetViewModelFor(element) is { } lead
            ? lead
            : SelectedElements.FirstOrDefault();

    internal bool CanTrimToPlayhead(ElementViewModel? from)
    {
        MediaTime at = PlayheadFrame;
        return from is not null && from.GetGroupOrSelectedModelsOrSelf().Any(target => ElementStructureService.CanTrim(Scene, target, at));
    }

    internal void TrimToPlayhead(ElementViewModel? from, bool atStart)
    {
        if (from is null) return;

        FlushPendingNudgeCommit();
        MediaTime at = PlayheadFrame;
        bool ripple = IsRippleEnabled.Value;
        var service = new ElementStructureService(History, EditorConfig, ExtensionGuard.RequireService<DecoderRegistry>(EditorContext));
        IReadOnlyList<Element> trimmed = service.Trim(Scene, from.GetGroupOrSelectedModelsOrSelf(), at, atStart, ripple);
        if (!atStart || !ripple || trimmed.Count == 0) return;

        // The playhead goes along with what it showed. Of elements that moved by different times, it follows the one it was asked from.
        Element lead = trimmed.Contains(from.Model) ? from.Model : trimmed[0];
        if (lead.Start.Value != at) Seek(lead.Start.Value);
    }
}
