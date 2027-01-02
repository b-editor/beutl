using System.Diagnostics.CodeAnalysis;
using System.Reactive;
using System.Runtime.InteropServices;
using Avalonia.Input;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Services.PrimitiveImpls;

// The timeline's commands run on TimelineTabViewModel. Rename, Split and Save as template also run from the
// palette on the editor's selected element, whether or not the timeline is open.
public sealed partial class TimelineTabExtension : IContextCommandEditorStateNotifier
{
    internal const string ToggleGroupCommandId = "timeline.toggleGroup";
    internal const string PasteSettingsCommandId = "timeline.pasteSettings";
    internal const string RenameCommandId = "timeline.rename";

    public override IEnumerable<ContextCommandDefinition> ContextCommands =>
    [
        Command("timeline.paste", Strings.Paste, Strings.Paste_Description,
            [new("Ctrl+V"), new("Cmd+V", OSPlatform.OSX)], timeline => timeline.Paste.ExecuteAsync(), opensToolTab: true),
        Command(PasteSettingsCommandId, Strings.PasteSettings, Strings.PasteSettings_Description,
            [new("Ctrl+Alt+V"), new("Cmd+Alt+V", OSPlatform.OSX)], timeline => timeline.PasteSettingsAgainAsync(), HasSelection),
        // From their gestures, Rename and Split also run on the focused clip.
        new ContextCommandDefinition<ElementViewModel>(RenameCommandId, Strings.Rename, Strings.Rename_Description,
            [new("F2"), new("Enter", OSPlatform.OSX), new("F2", OSPlatform.OSX)])
        {
            Scope = ContextCommandScope.Extension,
            CanExecute = execution => TryGetSelectedElement(execution.EditorContext, out Scene? scene, out Element? element)
                && !scene.IsElementLocked(element),
            ExecuteAsync = execution => OnSelectedElement(execution, (editorContext, scene, element) =>
                execution.Interaction is { } interaction
                    ? RenameAsync(editorContext, scene, element, interaction)
                    : Task.CompletedTask),
            ExecuteOnAsync = (element, _) =>
            {
                if (element.IsEditable.Value)
                    element.RenameRequested();
                return Task.CompletedTask;
            }
        },
        // Delete took over Exclude's key. Ctrl+Delete stays first, where keymap.json keeps a changed Delete gesture.
        Command("timeline.delete", Strings.Delete, Strings.Delete_Description,
            [new("Ctrl+Delete"), new("Delete"), new("Cmd+Back", OSPlatform.OSX), new("Back", OSPlatform.OSX)],
            timeline => timeline.SelectedElements.FirstOrDefault()?.Delete.Execute(), HasSelection),
        Command("timeline.copy", Strings.Copy, Strings.Copy_Description,
            [new("Ctrl+C"), new("Cmd+C", OSPlatform.OSX)],
            timeline => timeline.SelectedElements.FirstOrDefault()?.Copy.ExecuteAsync() ?? Task.CompletedTask,
            HasSelection),
        Command("timeline.cut", Strings.Cut, Strings.Cut_Description,
            [new("Ctrl+X"), new("Cmd+X", OSPlatform.OSX)],
            timeline => timeline.SelectedElements.FirstOrDefault()?.Cut.ExecuteAsync() ?? Task.CompletedTask,
            HasSelection),
        new ContextCommandDefinition<ElementViewModel>("timeline.split", Strings.SplitByCurrentFrame, "",
            [new("Ctrl+K"), new("Cmd+K", OSPlatform.OSX)])
        {
            Scope = ContextCommandScope.Extension,
            CanExecute = execution => TryGetSelectedElement(execution.EditorContext, out Scene? scene, out Element? element)
                && CanSplit(execution.EditorContext!, scene, element),
            ExecuteAsync = execution => OnSelectedElement(execution, SplitAsync),
            ExecuteOnAsync = (element, _) =>
            {
                element.SplitByCurrentFrame.Execute();
                return Task.CompletedTask;
            }
        },
        Shortcut("timeline.trimStartToPlayhead", CommandNames.TrimStartToPlayhead, [new("Q")],
            timeline => timeline.TrimToPlayhead(timeline.TrimLead, atStart: true),
            timeline => timeline.CanTrimToPlayhead(timeline.TrimLead)),
        Shortcut("timeline.trimEndToPlayhead", CommandNames.TrimEndToPlayhead, [new("W")],
            timeline => timeline.TrimToPlayhead(timeline.TrimLead, atStart: false),
            timeline => timeline.CanTrimToPlayhead(timeline.TrimLead)),
        Command("timeline.insertFreezeFrame", CommandNames.InsertFreezeFrame, "", [],
            timeline => timeline.InsertFreezeFrame(FindFreezable(timeline)!), timeline => FindFreezable(timeline) is not null),
        Command("timeline.freezeToEnd", CommandNames.FreezeToEnd, "", [],
            timeline => timeline.FreezeToEnd(FindFreezable(timeline)!), timeline => FindFreezable(timeline) is not null),
        Command("timeline.matchColor", Strings.ColorMatch, "", [],
            timeline => timeline.MatchColor(FindColorMatchable(timeline)!), timeline => FindColorMatchable(timeline) is not null),
        new ContextCommandDefinition("timeline.saveAsTemplate", Strings.SaveAsTemplate, "", [])
        {
            Scope = ContextCommandScope.Extension,
            // Saving a template only reads the element, so a lock does not stop it.
            CanExecute = execution => TryGetSelectedElement(execution.EditorContext, out _, out _),
            ExecuteAsync = execution => OnSelectedElement(execution, (editorContext, scene, element) =>
                execution.Interaction is { } interaction
                    ? SaveAsTemplateAsync(editorContext, scene, element, interaction)
                    : Task.CompletedTask)
        },
        Command("timeline.duplicate", Strings.Duplicate, Strings.Duplicate_Description,
            [new("Ctrl+D"), new("Cmd+D", OSPlatform.OSX)], timeline => timeline.Duplicate.Execute(), HasSelection),
        Command("timeline.selectAll", Strings.SelectAll, "",
            [new("Ctrl+A"), new("Cmd+A", OSPlatform.OSX)], timeline => timeline.SelectAll(), opensToolTab: true),
        // Both Cmd+= and Cmd++ zoom in. Each reports OemPlus for its character, with Shift for + on a US or JIS layout.
        Command("timeline.zoomIn", Strings.TimelineZoomIn, "",
            [new("Ctrl+OemPlus"), new("Ctrl+Shift+OemPlus"), new("Cmd+OemPlus", OSPlatform.OSX), new("Cmd+Shift+OemPlus", OSPlatform.OSX)],
            timeline => timeline.ZoomAroundPlayhead(TimelineTabViewModel.ZoomStep), opensToolTab: true),
        Command("timeline.zoomOut", Strings.TimelineZoomOut, "",
            [new("Ctrl+OemMinus"), new("Cmd+OemMinus", OSPlatform.OSX)],
            timeline => timeline.ZoomAroundPlayhead(1 / TimelineTabViewModel.ZoomStep), opensToolTab: true),
        Command("timeline.resetZoom", Strings.ResetZoom, "",
            [new("Ctrl+D0"), new("Cmd+D0", OSPlatform.OSX)], timeline => timeline.ResetZoom(), opensToolTab: true),
        // The graph editor's names and keys, which it takes in its own tab.
        Shortcut("timeline.fitAll", Strings.GraphFitAll, [new("F")], timeline => timeline.FitAll.Execute(), opensToolTab: true),
        Shortcut("timeline.fitSelection", Strings.GraphFitSelection, [new("Shift+F")],
            timeline => timeline.FitSelection.Execute(), HasSelection),
        Shortcut("timeline.setStartTime", Strings.SetStartTime, [new("OemOpenBrackets")],
            timeline => timeline.SetStartTimeToCurrentTime.Execute(), opensToolTab: true),
        Shortcut("timeline.setEndTime", Strings.SetEndTime, [new("OemCloseBrackets")],
            timeline => timeline.SetEndTimeToCurrentTime.Execute(), opensToolTab: true),
        // Nudge uses , and . so that it does not collide with the existing shortcuts on the arrow keys.
        Nudge("timeline.nudgeLeftFrame", Strings.NudgeLeftFrame, [new("OemComma")],
            -1, TimelineTabViewModel.NudgeUnit.Frame),
        Nudge("timeline.nudgeRightFrame", Strings.NudgeRightFrame, [new("OemPeriod")],
            +1, TimelineTabViewModel.NudgeUnit.Frame),
        Nudge("timeline.nudgeLeftLarge", Strings.NudgeLeftLarge, [new("Shift+OemComma")],
            -1, TimelineTabViewModel.NudgeUnit.Large),
        Nudge("timeline.nudgeRightLarge", Strings.NudgeRightLarge, [new("Shift+OemPeriod")],
            +1, TimelineTabViewModel.NudgeUnit.Large),
        Nudge("timeline.nudgeLeftSecond", Strings.NudgeLeftSecond, [new("Alt+OemComma")],
            -1, TimelineTabViewModel.NudgeUnit.Second),
        Nudge("timeline.nudgeRightSecond", Strings.NudgeRightSecond, [new("Alt+OemPeriod")],
            +1, TimelineTabViewModel.NudgeUnit.Second),
        // They step along the cuts, or the ends or the starts, of the layer that the chosen edit point is on.
        Shortcut("timeline.previousEditPoint", Strings.EditPoint_Previous, [new("Up")],
            timeline => timeline.GoToEditPoint(forward: false), HasEditPoint),
        Shortcut("timeline.nextEditPoint", Strings.EditPoint_Next, [new("Down")],
            timeline => timeline.GoToEditPoint(forward: true), HasEditPoint),
        Shortcut("timeline.playAroundEditPoint", Strings.EditPoint_PlayAround, [new("Shift+OemQuestion")],
            timeline => _ = timeline.PlayAroundEditPointAsync(), HasEditPoint),
        // Escape leaves the point first, the tool with the next press, and then the selection.
        Shortcut("timeline.deselectEditPoint", Strings.EditPoint_Deselect, "", [new("Escape")],
            timeline => timeline.ClearEditPoint(), HasEditPoint, exclusiveKeyboardGroup: "timeline.editModeExit"),
        Command("timeline.group", Strings.GroupSelectedElements, "",
            [new("Ctrl+G"), new("Cmd+G", OSPlatform.OSX)],
            timeline => timeline.GroupSelection(), timeline => timeline.CanGroupSelection()),
        Command("timeline.ungroup", Strings.UngroupSelectedElements, "",
            [new("Ctrl+Shift+G"), new("Cmd+Shift+G", OSPlatform.OSX)],
            timeline => timeline.UngroupSelection(), timeline => timeline.CanUngroupSelection()),
        Command("timeline.collectIntoScene", Strings.CollectIntoScene, "", [],
            timeline => timeline.CollectSelection(), timeline => timeline.CanCollectSelection()),
        Command("timeline.expandScene", Strings.ExpandScene, "", [],
            timeline => timeline.ExpandScene(timeline.SelectedElements.First().Model),
            timeline => timeline.SelectedElements.Count == 1 && timeline.CanExpandScene(timeline.SelectedElements.First().Model)),
        Command("timeline.deleteFrameCache", Strings.DeleteCachedFrameRange, Strings.DeleteCachedFrameRange_Description, [],
            timeline => timeline.DeleteCachedFrames(timeline.FindCachedFrames()!), timeline => timeline.FindCachedFrames() is not null),
        Command("timeline.deleteAllFrameCache", Strings.DeleteAllCachedFrames, "", [],
            timeline => timeline.DeleteAllFrameCache.Execute(), timeline => timeline.BufferStatus.CacheBlocks.Value.Length > 0),
        // Links elements, or takes them apart. It had the name and the keys of a group before there were groups to make.
        Command(ToggleGroupCommandId, Strings.LinkSelectedElements, "",
            [new("Ctrl+L"), new("Cmd+L", OSPlatform.OSX)],
            timeline => GetGroupToggleAction(timeline)?.Command.Execute(),
            timeline => GetGroupToggleAction(timeline) is not null),
        ToolMode("timeline.toggleRazorMode", Strings.RazorTool, Strings.RazorTool_Description,
            [new("C")], timeline => timeline.IsRazorMode),
        ExitToolMode("timeline.exitRazorMode", Strings.ExitRazorTool, Strings.ExitRazorTool_Description,
            timeline => timeline.IsRazorMode),
        Shortcut("timeline.toggleRippleMode", Strings.RippleEdit, Strings.RippleEdit_Description, [new("B")],
            timeline => timeline.IsRippleEnabled.Value = !timeline.IsRippleEnabled.Value, null, opensToolTab: true),
        ToolMode("timeline.toggleSlipMode", Strings.SlipTool, Strings.SlipTool_Description,
            [new("S")], timeline => timeline.IsSlipMode),
        ExitToolMode("timeline.exitSlipMode", Strings.ExitSlipTool, Strings.ExitSlipTool_Description,
            timeline => timeline.IsSlipMode),
        ToolMode("timeline.toggleRollMode", Strings.RollTool, Strings.RollTool_Description,
            [new("R")], timeline => timeline.IsRollMode),
        ExitToolMode("timeline.exitRollMode", Strings.ExitRollTool, Strings.ExitRollTool_Description,
            timeline => timeline.IsRollMode),
        ToolMode("timeline.toggleSlideMode", Strings.SlideTool, Strings.SlideTool_Description,
            [new("D")], timeline => timeline.IsSlideMode),
        ExitToolMode("timeline.exitSlideMode", Strings.ExitSlideTool, Strings.ExitSlideTool_Description,
            timeline => timeline.IsSlideMode),
        // After every other command on Escape, as the first that can run takes the key: the edit point and the tool go first.
        new ContextCommandDefinition<TimelineTabViewModel>("timeline.deselectAll", Strings.DeselectAll, "",
            [new("Ctrl+Shift+A"), new("Escape"), new("Cmd+Shift+A", OSPlatform.OSX), new("Escape", OSPlatform.OSX)])
        {
            ExclusiveKeyboardGroup = "timeline.editModeExit",
            CanExecuteOn = (timeline, execution) => (timeline.FrameSelection.Value is not null || HasSelection(timeline))
                && !IsEscapeForOthers(timeline, execution.KeyEventArgs),
            ExecuteOnAsync = (timeline, _) =>
            {
                timeline.FlushPendingNudgeCommit();
                timeline.ClearSelected();
                return Task.CompletedTask;
            }
        },
        Shortcut("timeline.closeGap", Strings.CloseGap, [new("OemSemicolon")],
            timeline => timeline.CloseGap.Execute(), HasSelection),
        Shortcut("timeline.closeAllGaps", Strings.CloseAllGaps, [new("Shift+Alt+OemSemicolon")],
            timeline => timeline.CloseAllGaps.Execute(), opensToolTab: true),
        Shortcut("timeline.goToNextGap", Strings.GoToNextGap, [new("Shift+OemSemicolon")],
            timeline => timeline.GoToNextGap.Execute(), opensToolTab: true),
        Shortcut("timeline.goToPreviousGap", Strings.GoToPreviousGap, [new("Alt+OemSemicolon")],
            timeline => timeline.GoToPreviousGap.Execute(), opensToolTab: true),
    ];

    private static bool HasSelection(TimelineTabViewModel timeline) => timeline.SelectedElements.Count > 0;

    private static bool HasEditPoint(TimelineTabViewModel timeline) => timeline.EditPoint.Value is not null;

    // A text box, and what the preview does or shows in place of the scene, end with Escape before the selection does.
    private static bool IsEscapeForOthers(TimelineTabViewModel timeline, KeyEventArgs? args)
        => args?.Key == Key.Escape
            && (TimelineTabViewModel.IsTextInputSource(args.Source)
                || timeline.EditorContext.GetService<IPreviewPlayer>()?.UsesEscape == true);

    // A timeline command first commits a pending nudge, so the two do not end up in one undo step.
    private static ContextCommandDefinition<TimelineTabViewModel> Command(
        string id, string displayName, string description, ContextCommandKeyGesture[] keyGestures,
        Func<TimelineTabViewModel, Task> execute, Func<TimelineTabViewModel, bool>? canExecute = null,
        bool opensToolTab = false)
        => new(id, displayName, description, keyGestures)
        {
            CanOpenToolTab = opensToolTab,
            CanExecuteOn = canExecute is null ? null : (timeline, _) => canExecute(timeline),
            ExecuteOnAsync = (timeline, _) =>
            {
                timeline.FlushPendingNudgeCommit();
                return execute(timeline);
            }
        };

    private static ContextCommandDefinition<TimelineTabViewModel> Command(
        string id, string displayName, string description, ContextCommandKeyGesture[] keyGestures,
        Action<TimelineTabViewModel> execute, Func<TimelineTabViewModel, bool>? canExecute = null,
        bool opensToolTab = false)
        => Command(id, displayName, description, keyGestures, timeline => { execute(timeline); return Task.CompletedTask; },
            canExecute, opensToolTab);

    // A shortcut on a printable key, which does not fire while a text box has the key.
    private static ContextCommandDefinition<TimelineTabViewModel> Shortcut(
        string id, string displayName, ContextCommandKeyGesture[] keyGestures,
        Action<TimelineTabViewModel> execute, Func<TimelineTabViewModel, bool>? canExecute = null,
        bool opensToolTab = false)
        => Shortcut(id, displayName, "", keyGestures, execute, canExecute, opensToolTab: opensToolTab);

    private static ContextCommandDefinition<TimelineTabViewModel> Shortcut(
        string id, string displayName, string description, ContextCommandKeyGesture[] keyGestures,
        Action<TimelineTabViewModel> execute, Func<TimelineTabViewModel, bool>? canExecute,
        bool flushNudge = true, string? exclusiveKeyboardGroup = null, bool opensToolTab = false)
        => new(id, displayName, description, keyGestures)
        {
            CanOpenToolTab = opensToolTab,
            ExclusiveKeyboardGroup = exclusiveKeyboardGroup,
            CanExecuteOn = (timeline, execution) =>
                !TimelineTabViewModel.IsTextInputSource(execution.KeyEventArgs?.Source)
                && (canExecute?.Invoke(timeline) ?? true),
            ExecuteOnAsync = (timeline, _) =>
            {
                if (flushNudge)
                    timeline.FlushPendingNudgeCommit();
                execute(timeline);
                return Task.CompletedTask;
            }
        };

    // Repeated nudges collect into one undo step, so a nudge does not commit the pending one.
    private static ContextCommandDefinition<TimelineTabViewModel> Nudge(
        string id, string displayName, ContextCommandKeyGesture[] keyGestures,
        int direction, TimelineTabViewModel.NudgeUnit unit)
        => Shortcut(id, displayName, "", keyGestures,
            timeline => timeline.Nudge(direction, unit), timeline => timeline.HasNudgeTarget, flushNudge: false);

    private static ContextCommandDefinition<TimelineTabViewModel> ToolMode(
        string id, string displayName, string description, ContextCommandKeyGesture[] keyGestures,
        Func<TimelineTabViewModel, ReactivePropertySlim<bool>> mode)
        => Shortcut(id, displayName, description, keyGestures,
            timeline => mode(timeline).Value = !mode(timeline).Value, null, opensToolTab: true);

    // An exit key is taken only while its mode is on.
    private static ContextCommandDefinition<TimelineTabViewModel> ExitToolMode(
        string id, string displayName, string description,
        Func<TimelineTabViewModel, ReactivePropertySlim<bool>> mode)
        => Shortcut(id, displayName, description, [new("V"), new("Escape")],
            timeline => mode(timeline).Value = false, timeline => mode(timeline).Value,
            exclusiveKeyboardGroup: "timeline.editModeExit");

    internal static (ReactiveCommand Command, bool IsUngroup)? GetGroupToggleAction(TimelineTabViewModel timeline)
    {
        ElementViewModel? first = timeline.SelectedElements.FirstOrDefault();
        if (first?.CanUngroupSelectedElements() == true)
        {
            return (first.UngroupSelectedElements, true);
        }

        return first?.CanGroupSelectedElements() == true ? (first.GroupSelectedElements, false) : null;
    }

    internal static void FollowMarker(ElementViewModel viewModel, string name)
    {
        if (viewModel.Scene.TryGetMarkerTime(name, out MediaTime time))
        {
            EditFollowing(viewModel, CommandNames.FollowMarker,
                element => SetFollowTarget(element, name, null, element.Start.Value - time));
        }
    }

    internal static void FollowNearestBeat(ElementViewModel viewModel)
    {
        Scene scene = viewModel.Scene;
        EditFollowing(viewModel, CommandNames.FollowBeat, element =>
        {
            double beat = scene.GetNearestBeat(element.Start.Value);
            if (scene.TryGetBeatTime(beat, out MediaTime time))
                SetFollowTarget(element, null, beat, element.Start.Value - time);
        });
    }

    internal static void StopFollowing(ElementViewModel viewModel)
        => EditFollowing(viewModel, CommandNames.StopFollowing,
            element => SetFollowTarget(element, null, null, MediaTime.Zero));

    private static void EditFollowing(ElementViewModel viewModel, string name, Action<Element> edit)
        => viewModel.EditAll(viewModel.GetEditableSelectionOrSelf(), edit, name);

    private static void SetFollowTarget(Element element, string? marker, double? beat, MediaTime offset)
    {
        // Clear the previous anchor before it can use the new anchor's offset.
        if (element.FollowMarker.Value != marker || element.FollowBeat.Value != beat)
        {
            element.FollowMarker.Value = null;
            element.FollowBeat.Value = null;
        }

        element.FollowOffset.Value = offset;
        element.FollowMarker.Value = marker;
        element.FollowBeat.Value = beat;
    }

    private static Element? FindFreezable(TimelineTabViewModel timeline)
        => timeline.SelectedElements.Select(static element => element.Model).FirstOrDefault(timeline.CanFreezeFrame);

    // Without a click the first of several elements has the colors that the others take.
    private static Element? FindColorMatchable(TimelineTabViewModel timeline)
        => timeline.SelectedElements.Select(static element => element.Model)
            .OrderBy(static element => element.Start.Value).FirstOrDefault(timeline.CanMatchColor);

    private static Task OnSelectedElement(
        ContextCommandExecution execution, Func<IEditorContext, Scene, Element, Task> execute)
        => TryGetSelectedElement(execution.EditorContext, out Scene? scene, out Element? element)
            ? execute(execution.EditorContext!, scene, element)
            : Task.CompletedTask;

    // The commands act on the selected element, and Split also on the playhead, which moves every frame
    // during playback.
    public IObservable<Unit> GetCanExecuteChanged(IEditorContext editorContext)
    {
        IObservable<Unit> selection = editorContext.GetService<IEditorSelection>()?.SelectedObject
            .Select(_ => Unit.Default) ?? Observable.Empty<Unit>();
        IObservable<Unit> time = editorContext.GetService<IEditorClock>()?.CurrentTime
            .Select(_ => Unit.Default) ?? Observable.Empty<Unit>();
        return selection.Merge(time);
    }

    private static async Task RenameAsync(
        IEditorContext editorContext, Scene scene, Element element, IContextCommandInteraction interaction)
    {
        string? name = await interaction.ShowInputAsync(new ContextCommandInputOptions { Value = element.Name.Value });
        if (name is null || !scene.Children.Contains(element) || scene.IsElementLocked(element)) return;

        // An empty name is kept: it leaves the element unnamed.
        editorContext.GetRequiredService<IElementAttributeService>().SetName(element, name.Trim());
    }

    private static Task SplitAsync(IEditorContext editorContext, Scene scene, Element element)
    {
        // An open timeline splits the way Ctrl+K on the clip does: every selected clip and its group.
        if (editorContext.FindToolTab<TimelineTabViewModel>()?.GetViewModelFor(element) is { } viewModel)
        {
            viewModel.SplitByCurrentFrame.Execute();
        }
        else if (GetSplitTargets(editorContext, scene, element) is { Length: > 0 } targets)
        {
            editorContext.GetRequiredService<IElementStructureService>()
                .Split(scene, targets, GetSplitTime(editorContext, scene));
        }

        return Task.CompletedTask;
    }

    // Split is available when any clip it would act on can be split at the playhead, not only the selected
    // one. Like IElementStructureService.Split, both halves have to be at least one frame long.
    private static bool CanSplit(IEditorContext editorContext, Scene scene, Element element)
    {
        MediaTime time = GetSplitTime(editorContext, scene);
        return GetSplitTargets(editorContext, scene, element)
            .Any(e => ElementStructureService.LeavesAFrameOnEachSide(scene, e, time));
    }

    // The editable elements a split acts on. An open timeline uses the element's own rule (its selection, links and
    // groups, the way Ctrl+K does); otherwise the selected element with its links and what it holds.
    private static Element[] GetSplitTargets(IEditorContext editorContext, Scene scene, Element element)
    {
        if (editorContext.FindToolTab<TimelineTabViewModel>()?.GetViewModelFor(element) is { } viewModel)
        {
            return viewModel.GetGroupOrSelectedModelsOrSelf()
                .Where(e => !scene.IsElementLocked(e))
                .ToArray();
        }

        return [.. DuplicateHelper.FindTargets(scene, [element.Id.Value]).Where(e => !scene.IsElementLocked(e))];
    }

    // The clips a template saves, locked ones too, since saving only reads them. An open timeline uses the clip's
    // own rule (its selection and group, the clips Ctrl+C copies); otherwise the editor's selection, which outlives
    // the timeline, with the selected element and each clip's group.
    private static Element[] GetTemplateTargets(IEditorContext editorContext, Scene scene, Element element)
    {
        if (editorContext.FindToolTab<TimelineTabViewModel>()?.GetViewModelFor(element) is { } viewModel)
        {
            return viewModel.GetGroupOrSelectedModelsOrSelf();
        }

        IEnumerable<Guid> selection = editorContext.GetService<IEditorSelection>()?.SelectedElements
            .Select(e => e.Id.Value) ?? [];
        return DuplicateHelper.FindTargets(scene, selection.Append(element.Id.Value));
    }

    private static async Task SaveAsTemplateAsync(
        IEditorContext editorContext, Scene scene, Element element, IContextCommandInteraction interaction)
    {
        // Taken before the name is asked for, so the template holds the clips the command was run on.
        Element[] targets = GetTemplateTargets(editorContext, scene, element);
        string? name = await interaction.ShowInputAsync(new ContextCommandInputOptions
        {
            Value = GetDefaultTemplateName(element, editorContext.GetRequiredService<ObjectTemplateService>()),
            Validate = ValidateTemplateName
        });
        if (name is null) return;

        // Switching editors cancels the command, which stops rendering the preview and saving.
        await TemplateSaving.SaveAsync(editorContext.GetRequiredService<INotificationService>(),
            editorContext.GetRequiredService<ObjectTemplateService>(),
            editorContext.GetService<Media.FontManager>(),
            ElementTemplateResolver.CreateTemplateContent(scene, targets),
            name.Trim(),
            cancellationToken: interaction.CancellationToken);
    }

    // The element's name, or its type's when it has none, made unique among the templates.
    internal static string GetDefaultTemplateName(Element element, ObjectTemplateService templates)
    {
        string defaultName = !string.IsNullOrWhiteSpace(element.Name.Value)
            ? element.Name.Value
            : TypeDisplayHelpers.GetLocalizedName(element.GetType());
        return templates.GetUniqueName(defaultName);
    }

    // The template is stored under its name, so the name has to be a valid file name.
    private static string? ValidateTemplateName(string value)
    {
        if (CommandPaletteInput.Required(value) is { } error) return error;

        return ObjectTemplateService.IsValidTemplateName(value.Trim()) ? null : MessageStrings.UnusableName;
    }

    private static bool TryGetSelectedElement(
        IEditorContext? editorContext,
        [NotNullWhen(true)] out Scene? scene,
        [NotNullWhen(true)] out Element? element)
    {
        scene = editorContext?.GetService<Scene>();
        element = editorContext?.GetService<IEditorSelection>()?.SelectedObject.Value as Element;
        return scene is not null && element is not null && scene.Children.Contains(element);
    }

    private static MediaTime GetSplitTime(IEditorContext editorContext, Scene scene)
    {
        MediaTime time = editorContext.GetService<IEditorClock>()?.CurrentTime.Value ?? MediaTime.Zero;
        return time.RoundToFrame(scene.GetFrameRate(), MidpointRounding.AwayFromZero);
    }
}
