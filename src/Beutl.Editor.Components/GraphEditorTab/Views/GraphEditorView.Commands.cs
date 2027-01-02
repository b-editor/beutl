using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.Services;
using static Avalonia.Input.KeyModifiers;
using static Beutl.Editor.Components.Helpers.EditorShortcutGestures;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

public partial class GraphEditorView
{
    private const KeyModifiers WithoutShift = AllModifiers & ~Shift;

    // Most chords keep their action when other modifiers are held. Shift+J is taken here too, so it never reaches the
    // editor's shuttle.
    internal static IReadOnlyList<ContextCommandDefinition> Commands =>
    [
        new ContextCommandDefinition<GraphEditorView>("graphEditor.pan", Strings.PanView, "", Gestures(Key.Space, optional: AllModifiers))
        {
            IsKeyOnly = true,
            CanExecuteOn = (_, execution) => execution.KeyEventArgs is not null,
            ExecuteOnAsync = (view, execution) =>
            {
                view._space.Press(execution.KeyEventArgs!, !view.IsGraphGestureActive && view._mouseFlag == TimelineHelper.MouseFlags.Free);
                return Task.CompletedTask;
            }
        },
        Command("cancel", Strings.Cancel, Gestures(Key.Escape, optional: AllModifiers),
            (view, model, channel) => view.CancelKeyGesture(model, channel), duringGesture: true, keyOnly: true),
        Command("selectAll", Strings.SelectAll, WithCommand(Key.A, optional: WithoutShift),
            (_, _, channel) => channel.SetSelection(channel.KeyFrames.Select(x => x.Model))),
        Command("deselectAll", Strings.DeselectAll, [.. WithCommand(Key.A, Shift, AllModifiers), .. Gestures(Key.F2, Shift, AllModifiers)],
            (_, _, channel) => channel.SetSelection([]), selected: 1),
        AsyncCommand("copy", Strings.Copy, WithCommand(Key.C, optional: AllModifiers),
            (view, model, _) => model.CopySelectionAsync(
                AvaloniaClipboardGateway.Resolve(model.EditorContext, TopLevel.GetTopLevel(view)?.Clipboard)), selected: 1),
        AsyncCommand("cut", Strings.Cut, WithCommand(Key.X, optional: AllModifiers),
            (view, _, _) => view.CutSelectionAsync(), selected: 1, edits: true),
        AsyncCommand("paste", Strings.Paste, WithCommand(Key.V, optional: AllModifiers),
            (view, model, _) => model.PasteSelectionAsync(
                AvaloniaClipboardGateway.Resolve(model.EditorContext, TopLevel.GetTopLevel(view)?.Clipboard)), edits: true),
        Command("delete", Strings.Delete,
            [.. Gestures(Key.Delete, optional: AllModifiers), .. Gestures(Key.Back, optional: AllModifiers)],
            (view, _, _) => view.DeleteSelection(), selected: 1, edits: true),
        AsyncCommand("velocity", Strings.GraphVelocity, WithCommand(Key.K, Shift, AllModifiers), (view, _, _) =>
        {
            if (view.IsKeyboardFocusWithin) view.ShowVelocityFlyout();
            // The palette gives the focus back as it closes, which would take it from the flyout.
            else Dispatcher.UIThread.Post(view.ShowVelocityFlyout, DispatcherPriority.ContextIdle);
            return Task.CompletedTask;
        }, selected: 1, edits: true),
        Command("ease", Strings.GraphEasyEase, WithoutCommand(Key.F9, None, WithoutShift),
            (view, _, _) => view.ApplyEasing("Ease"), selected: 1, edits: true),
        Command("easeIn", Strings.GraphEasyEaseIn, Gestures(Key.F9, Shift, AllModifiers),
            (view, _, _) => view.ApplyEasing("EaseIn"), selected: 1, edits: true),
        Command("easeOut", Strings.GraphEasyEaseOut, WithCommand(Key.F9, optional: WithoutShift),
            (view, _, _) => view.ApplyEasing("EaseOut"), selected: 1, edits: true),
        Command("distributeEvenly", Strings.GraphDistributeEvenly, Gestures(Key.D, Alt),
            (view, _, _) => view.DistributeSelectionEvenly(), selected: 3, edits: true),
        Command("reverse", Strings.GraphReverse, Gestures(Key.R, Alt), (view, _, _) => view.ReverseSelection(),
            selected: 2, edits: true),
        // The , and . of the timeline come second, as the key map keeps a changed key by its place.
        Nudge("nudgeLeftFrame", Strings.NudgeLeftFrame, -1, [.. Gestures(Key.Left, Alt, WithoutShift), .. Gestures(Key.OemComma)]),
        Nudge("nudgeRightFrame", Strings.NudgeRightFrame, 1, [.. Gestures(Key.Right, Alt, WithoutShift), .. Gestures(Key.OemPeriod)]),
        Nudge("nudgeLeftLarge", Strings.NudgeLeftLarge, -10, [.. Gestures(Key.Left, Alt | Shift, AllModifiers), .. Gestures(Key.OemComma, Shift)]),
        Nudge("nudgeRightLarge", Strings.NudgeRightLarge, 10, [.. Gestures(Key.Right, Alt | Shift, AllModifiers), .. Gestures(Key.OemPeriod, Shift)]),
        Command("previousKeyFrame", Strings.PreviousKeyFrame, Gestures(Key.J, optional: AllModifiers),
            (_, model, channel) => JumpToAdjacentKeyFrame(model, channel, forward: false)),
        Command("nextKeyFrame", Strings.NextKeyFrame,
            [.. Gestures(Key.K, optional: WithoutShift), .. WithoutCommand(Key.K, Shift, AllModifiers)],
            (_, model, channel) => JumpToAdjacentKeyFrame(model, channel, forward: true)),
        Command("fitAll", Strings.GraphFitAll, FitAllGestures(), (view, _, _) => view.FitGraph(false)),
        Command("fitSelection", Strings.GraphFitSelection, Gestures(Key.F, Shift, AllModifiers), (view, _, _) => view.FitGraph(true),
            selected: 1),
        // Use the editor to pause playback before replaying history and to report any failure. The palette has the editor's own.
        AsyncCommand("undo", Strings.Undo, WithCommand(Key.Z, optional: WithoutShift),
            (_, model, _) => ((IUndoRedoEditorContext)model.EditorContext).UndoAsync().AsTask(),
            canExecute: model => model.EditorContext is IUndoRedoEditorContext, keyOnly: true),
        AsyncCommand("redo", Strings.Redo, RedoGestures(),
            (_, model, _) => ((IUndoRedoEditorContext)model.EditorContext).RedoAsync().AsTask(),
            canExecute: model => model.EditorContext is IUndoRedoEditorContext, keyOnly: true)
    ];

    private bool IsGraphGestureActive => _interactionPointer != null || ControlPointMoveState != null;

    // Windows and Linux redo with Ctrl+Y too, so the main window's key does the graph's redo here.
    private static ContextCommandKeyGesture[] RedoGestures()
    {
        string ctrlY = new KeyGesture(Key.Y, KeyModifiers.Control).ToString();
        return
        [
            .. WithCommand(Key.Z, Shift, AllModifiers),
            new ContextCommandKeyGesture(ctrlY, OSPlatform.Windows),
            new ContextCommandKeyGesture(ctrlY, OSPlatform.Linux)
        ];
    }

    private static ContextCommandKeyGesture[] FitAllGestures()
    {
        // The macOS menu owns Cmd+Ctrl+F for the native full-screen action.
        string fullScreen = new KeyGesture(Key.F, Meta | KeyModifiers.Control).ToString();
        return [.. Gestures(Key.F, optional: WithoutShift)
            .Where(gesture => gesture.Platform != OSPlatform.OSX || gesture.KeyGesture != fullScreen)];
    }

    private static ContextCommandDefinition Command(string id, string name, ContextCommandKeyGesture[] gestures,
        Action<GraphEditorView, GraphEditorViewModel, GraphEditorViewViewModel> run, bool duringGesture = false, int selected = 0, bool edits = false, bool keyOnly = false)
        => AsyncCommand(id, name, gestures, (view, model, channel) =>
        {
            run(view, model, channel);
            return Task.CompletedTask;
        }, duringGesture, selected: selected, edits: edits, keyOnly: keyOnly);

    // selected and edits say what the command needs to do anything. The palette greys it out without that, while its key still
    // stops here.
    private static ContextCommandDefinition AsyncCommand(string id, string name, ContextCommandKeyGesture[] gestures,
        Func<GraphEditorView, GraphEditorViewModel, GraphEditorViewViewModel, Task> run,
        bool duringGesture = false, Func<GraphEditorViewModel, bool>? canExecute = null, int selected = 0, bool edits = false,
        bool keyOnly = false)
        => new ContextCommandDefinition<GraphEditorView>($"graphEditor.{id}", name, "", gestures)
        {
            IsKeyOnly = keyOnly,
            CanExecuteOn = (view, execution) => (duringGesture || !view.IsGraphGestureActive)
                && view.DataContext is GraphEditorViewModel { SelectedView.Value: { } channel } model
                && (canExecute?.Invoke(model) ?? true)
                && (execution.KeyEventArgs is not null
                    || ((!edits || model.CanEdit.Value) && channel.KeyFrames.Count(key => key.IsSelected.Value) >= selected)),
            ExecuteOnAsync = async (view, _) =>
            {
                if (view.DataContext is not GraphEditorViewModel { SelectedView.Value: { } channel } model) return;
                await run(view, model, channel);
                view.UpdateSelectionAdorner();
            }
        };

    private static ContextCommandDefinition Nudge(string id, string name, int frames, ContextCommandKeyGesture[] gestures)
        => Command(id, name, gestures, (_, model, channel) => NudgeSelection(model, channel, frames), selected: 1, edits: true);
}
