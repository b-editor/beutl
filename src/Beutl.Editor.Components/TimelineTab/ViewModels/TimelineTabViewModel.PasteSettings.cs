using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// What the copied element can give the elements that are chosen. LeavesLocked says that locked ones among them stay as they are.
internal sealed record PastedSettings(
    Element Source, Element[] Targets, bool LeavesLocked, IReadOnlyList<ElementSettingPart> Parts);

// Gives elements some of the settings of the one that was copied last.
public sealed partial class TimelineTabViewModel
{
    // Null while nothing was copied, or while the elements can take none of it.
    internal PastedSettings? FindPastedSettings(IReadOnlyCollection<Element> elements)
        => FindPastedSettings(EditorContext.GetService<CopiedElement>()?.Read(), elements);

    private PastedSettings? FindPastedSettings(Element? source, IReadOnlyCollection<Element> elements)
    {
        if (source is null) return null;

        Element[] targets = [.. elements.Where(element => ReferenceEquals(element.HierarchicalParent, Scene) && !Scene.IsElementLocked(element))];
        IReadOnlyList<ElementSettingPart> parts = ElementSettings.GetParts(source, targets);
        return parts.Count == 0 ? null : new PastedSettings(source, targets, targets.Length < elements.Count, parts);
    }

    internal void PasteSettings(PastedSettings settings, IReadOnlyCollection<SettingKind> kinds)
    {
        PasteKinds(settings, kinds);
        RememberPastedSettings(settings, kinds);
    }

    private void PasteKinds(PastedSettings settings, IReadOnlyCollection<SettingKind> kinds)
    {
        var history = EditorContext.GetRequiredService<HistoryManager>();
        FlushPendingNudgeCommit();
        // What is pasted takes the editors of what was there away, which end their own edits first.
        history.CommitPendingUnlessJoined();
        ElementSettings.Paste(settings.Source, settings.Targets, kinds);
        history.CommitUnlessJoined(CommandNames.PasteSettings);
    }

    // The same kinds are pasted again by the keys. What was not changed is told.
    internal void RememberPastedSettings(PastedSettings settings, IReadOnlyCollection<SettingKind> kinds)
    {
        if (EditorContext.GetService<CopiedElement>() is { } copied)
            copied.LastKinds = settings.Parts.Count > 1 && settings.Parts.All(part => kinds.Contains(part.Kind)) ? null : kinds;
        if (settings.LeavesLocked) TellLockedLeft();
    }

    private void TellLockedLeft()
        => EditorContext.GetRequiredService<INotificationService>().ShowInformation(Strings.PasteSettings, Strings.PasteSettings_LockedLeft);

    // The kinds that were pasted last, as far as there are any now, or else all.
    internal async Task PasteSettingsAgainAsync()
    {
        if (EditorContext.GetService<CopiedElement>() is not { } copied) return;

        Element? source = await copied.ReadAsync(EditorContext.GetRequiredService<IClipboardGateway>());
        if (_isDisposed || !EditorContext.IsEnabled.Value) return;

        if (source is null)
        {
            EditorContext.GetRequiredService<INotificationService>()
                .ShowInformation(Strings.PasteSettings, Strings.PasteSettings_NothingCopied);
            return;
        }

        Element[] selected = [.. _selection.SelectedElements];
        if (FindPastedSettings(source, selected) is not { } settings)
        {
            if (selected.Length > 0 && selected.All(Scene.IsElementLocked)) TellLockedLeft();
            return;
        }

        SettingKind[] all = [.. settings.Parts.Select(part => part.Kind)];
        SettingKind[] last = [.. all.Where(kind => copied.LastKinds?.Contains(kind) != false)];
        // These elements can have less to take than what was chosen, which stays the choice.
        PasteKinds(settings, last.Length > 0 ? last : all);
        if (settings.LeavesLocked) TellLockedLeft();
    }
}
