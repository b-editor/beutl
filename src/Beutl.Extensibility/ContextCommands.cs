using System.Reactive;
using System.Runtime.InteropServices;
using Avalonia.Input;

namespace Beutl.Extensibility;

// CanExecute の判定が状態変化に応じて変わる場合に実装する optional インターフェース。
// CommandPalette はスナップショット中のハンドラーが提供する CanExecuteChanged を購読し、
// 通知を受け取った時点でフィルタ結果を再評価する。
public interface IContextCommandStateNotifier
{
    IObservable<Unit> CanExecuteChanged { get; }
}

/// <summary>
/// Optional interface for a ViewExtension whose <see cref="ContextCommandScope.Extension"/> commands become
/// available or unavailable as the active editor's state changes (its playhead, its selection, ...).
/// The extension is shared by every editor, so the command palette passes the editor it evaluates the
/// commands against, and re-evaluates them while it is open each time the returned sequence signals.
/// </summary>
public interface IContextCommandEditorStateNotifier
{
    /// <summary>
    /// Returns a sequence that signals when <see cref="ContextCommandDefinition.CanExecute"/> may have changed
    /// for <paramref name="editorContext"/>. It may signal on any thread and as often as every frame.
    /// </summary>
    IObservable<Unit> GetCanExecuteChanged(IEditorContext editorContext);
}

public class ContextCommandExecution
{
    public ContextCommandExecution(string commandId)
    {
        CommandId = commandId;
    }

    public string CommandId { get; }

    public KeyEventArgs? KeyEventArgs { get; set; }

    /// <summary>Gets the active editor, if one was selected when the command was invoked.</summary>
    public IEditorContext? EditorContext { get; init; }

    /// <summary>Gets host services supplied by the command palette.</summary>
    public IEditorContextServices? Services { get; init; }

    /// <summary>
    /// Gets the command palette's input and selection UI. This is null for keyboard invocations.
    /// Await each request and stop the operation when it returns null (the user cancelled).
    /// </summary>
    public IContextCommandInteraction? Interaction { get; init; }

    /// <summary>Gets a token cancelled when the user dismisses the interactive command.</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>
    /// Whether the triggering key event came from a text-entry control (a <c>TextBox</c>, a terminal, ...).
    /// Handlers bound to plain keys should not run in that case so the keystroke is typed instead.
    /// See <see cref="ContextCommandInput"/>.
    /// </summary>
    public bool IsFromTextInput => ContextCommandInput.IsFromTextInput(KeyEventArgs);
}

public enum ContextCommandScope
{
    /// <summary>The command is handled by an open editor or tool context.</summary>
    Context,

    /// <summary>
    /// The command is handled by its definition's ExecuteAsync, including when its editor or tool tab is closed.
    /// The palette does not create a tab context.
    /// </summary>
    Extension
}

public class ContextCommandDefinition(
    string id,
    string? displayName = null,
    string? description = null,
    ContextCommandKeyGesture[]? keyGestures = null)
{
    // keymap.json saves the gestures under it, so it must not change.
    public string Id { get; } = id;

    public string? DisplayName { get; init; } = displayName;

    public string? Description { get; init; } = description;

    // What to call it below a heading that says where it acts, where DisplayName says that too.
    internal string? ShortName { get; init; }

    /// <summary>Gets where the palette resolves this command's handler.</summary>
    public ContextCommandScope Scope { get; init; } = ContextCommandScope.Context;

    public ContextCommandKeyGesture[]? KeyGestures { get; init; } = Normalize(keyGestures);

    // Runs a command that the extension handles itself, which the palette runs with no context.
    public Func<ContextCommandExecution, Task>? ExecuteAsync { get; init; }

    public Func<ContextCommandExecution, bool>? CanExecute { get; init; }

    public virtual bool HasHandler => ExecuteAsync is not null;

    internal virtual Type? KeyboardContextType => null;

    // Set on a command that asks for its argument in the palette, so a key cannot run it.
    internal bool IsPaletteOnly { get; init; }

    // Set on a command that only makes sense as a key, such as one that acts while it is held, so the palette does not list it.
    internal bool IsKeyOnly { get; init; }

    // A key always has a context, and this class itself runs ExecuteAsync only without one.
    internal bool RunsFromKeys
        => !IsPaletteOnly && (ExecuteAsync is null || GetType() != typeof(ContextCommandDefinition));

    // The palette may open a tool tab for this command when its initial state provides a target.
    internal bool CanOpenToolTab { get; init; }

    // Some modes on the same control are mutually exclusive and can share an exit chord.
    internal string? ExclusiveKeyboardGroup { get; init; }

    // The context is the editor or tool context that a key or the palette targets, or null for the extension.
    public virtual bool CanRun(object? context, ContextCommandExecution execution)
        => context is null && ExecuteAsync is not null && (CanExecute?.Invoke(execution) ?? true);

    public virtual Task RunAsync(object? context, ContextCommandExecution execution)
        => context is null && ExecuteAsync is not null ? ExecuteAsync(execution) : Task.CompletedTask;

    private static ContextCommandKeyGesture[]? Normalize(ContextCommandKeyGesture[]? keyGestures)
    {
        if (keyGestures == null) return keyGestures;

        var fallbacks = new List<ContextCommandKeyGesture>();
        var windows = new List<ContextCommandKeyGesture>();
        var linux = new List<ContextCommandKeyGesture>();
        var osx = new List<ContextCommandKeyGesture>();

        foreach (ContextCommandKeyGesture gesture in keyGestures)
        {
            if (gesture.Platform == null) fallbacks.Add(gesture);
            else if (gesture.Platform == OSPlatform.Windows) windows.Add(gesture);
            else if (gesture.Platform == OSPlatform.Linux) linux.Add(gesture);
            else if (gesture.Platform == OSPlatform.OSX) osx.Add(gesture);
        }

        // A platform with no explicit gesture inherits every platform-less fallback, so a command
        // declaring several fallbacks (e.g. V and Escape) keeps all of them per platform rather
        // than only the last one. A platform with its own gesture(s) overrides the fallbacks.
        FillFromFallbacks(windows, fallbacks, OSPlatform.Windows);
        FillFromFallbacks(linux, fallbacks, OSPlatform.Linux);
        FillFromFallbacks(osx, fallbacks, OSPlatform.OSX);

        return windows.Concat(linux).Concat(osx).ToArray();
    }

    private static void FillFromFallbacks(
        List<ContextCommandKeyGesture> target, List<ContextCommandKeyGesture> fallbacks, OSPlatform platform)
    {
        if (target.Count != 0) return;

        foreach (ContextCommandKeyGesture fallback in fallbacks)
            target.Add(new ContextCommandKeyGesture(fallback.KeyGesture, platform) { IsVariant = fallback.IsVariant });
    }
}

// A command that the open context of type TContext handles.
public class ContextCommandDefinition<TContext>(
    string id,
    string? displayName = null,
    string? description = null,
    ContextCommandKeyGesture[]? keyGestures = null)
    : ContextCommandDefinition(id, displayName, description, keyGestures)
    where TContext : class
{
    public required Func<TContext, ContextCommandExecution, Task> ExecuteOnAsync { get; init; }

    public Func<TContext, ContextCommandExecution, bool>? CanExecuteOn { get; init; }

    public override bool HasHandler => true;

    internal override Type KeyboardContextType => typeof(TContext);

    public override bool CanRun(object? context, ContextCommandExecution execution)
        => context is TContext typed ? CanExecuteOn?.Invoke(typed, execution) ?? true : base.CanRun(context, execution);

    public override Task RunAsync(object? context, ContextCommandExecution execution)
        => context is TContext typed ? ExecuteOnAsync(typed, execution) : base.RunAsync(context, execution);
}

public class ContextCommandKeyGesture(string? keyGesture, OSPlatform? platform = null)
{
    public string? KeyGesture { get; init; } = keyGesture;

    public OSPlatform? Platform { get; init; } = platform;

    // The gesture before it with other modifiers held, which the key map does not list and which goes when that one changes.
    internal bool IsVariant { get; init; }
}
