using System.Collections.Immutable;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

// Makes one placed scene of the selected elements, and the elements of a placed scene again.
public sealed partial class TimelineTabViewModel
{
    private SceneCollectionService SceneCollections => new(
        History, EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig,
        ExtensionGuard.RequireService<DecoderRegistry>(EditorContext), EditorContext.GetRequiredService<IProjectScenes>());

    // Like a group, the scene takes the elements linked with the selected ones along.
    internal bool CanCollectSelection()
        => _selection.SelectedElements.Count > 1 && EditorContext.GetService<IProjectScenes>() is not null
           && SceneCollectionService.CanCollect(Scene, _selection.GetTargetElements(Scene));

    internal void CollectSelection()
    {
        if (!CanCollectSelection()) return;

        SceneCollection collected;
        try
        {
            collected = SceneCollections.Collect(Scene, _selection.GetTargetElements(Scene));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.CreateLogger<TimelineTabViewModel>().LogError(ex, "The selected elements could not be collected into a scene.");
            ShowNotice(new TimelineNotice(TimelineNoticeKind.Caution, Strings.CollectIntoScene_Failed));
            return;
        }

        SelectAndSettle([collected.Placed[0]]);
        string? caution = collected switch
        {
            { LooksDifferent: true } => Strings.CollectIntoScene_LooksDifferent,
            { Crossed.Name.Value: var name and not null } => Format(
                Strings.CollectIntoScene_OrderChanged, string.IsNullOrWhiteSpace(name) ? Strings.Element : name),
            { Locked: > 0 } => Format(Strings.CollectIntoScene_Locked, collected.Locked),
            _ => null,
        };
        ImmutableArray<TimelineNoticeAction> actions = [new(Strings.Undo, () => History.Undo())];
        if (SceneCollectionService.FindTexts(collected.Scene).Count > 0)
            actions = actions.Insert(0, new TimelineNoticeAction(Strings.MakeTextsInputs, () => MakeTextsInputs(collected.Scene)));
        ShowNotice(new TimelineNotice(
            caution is null ? TimelineNoticeKind.Done : TimelineNoticeKind.Caution,
            caution ?? Format(Strings.CollectIntoScene_Done, collected.Scene.Name.Value))
        {
            Actions = actions,
        });
    }

    private void MakeTextsInputs(Scene scene)
    {
        int count = SceneCollections.MakeTextsInputs(scene);
        ShowNotice(new TimelineNotice(TimelineNoticeKind.Done, Format(Strings.MakeTextsInputs_Done, count)));
    }

    internal bool CanExpandScene(Element element) => SceneCollectionService.CanExpand(Scene, element);

    internal void ExpandScene(Element element)
    {
        if (!CanExpandScene(element)) return;

        SceneExpansion expanded = SceneCollections.Expand(Scene, element);
        SelectAndSettle(expanded.Elements);
        if (expanded.HasLostSettings)
        {
            ShowNotice(new TimelineNotice(TimelineNoticeKind.Caution, Strings.ExpandScene_SettingsLost)
            {
                Actions = [new TimelineNoticeAction(Strings.Undo, () => History.Undo())],
            });
        }
    }

    private static string Format(string format, object value) => string.Format(CultureInfo.CurrentCulture, format, value);
}
