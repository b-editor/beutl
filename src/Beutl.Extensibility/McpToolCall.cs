using System.Text.Json;

namespace Beutl.Extensibility;

/// <summary>Carries one MCP tool call to <see cref="McpToolExtension.InvokeAsync"/>.</summary>
public sealed class McpToolCall
{
    public McpToolCall(
        string name,
        JsonElement arguments,
        IEditorContext? editorContext,
        IEditorContextServices services
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(services);
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Tool arguments must be a JSON object.", nameof(arguments));

        Name = name;
        Arguments = arguments;
        EditorContext = editorContext;
        Services = services;
    }

    /// <summary>The name of the called tool, as declared by <see cref="McpToolDefinition.Name"/>.</summary>
    public string Name { get; }

    /// <summary>The arguments the agent passed, as a JSON object.</summary>
    public JsonElement Arguments { get; }

    /// <summary>
    /// The editor the call works in, or <see langword="null"/> when there is none. A call made by an
    /// Agent tab thread gets the editor of that thread's tab, whose project may be loaded in the
    /// background while the window shows another one. Any other call gets the editor of the tab
    /// selected in Beutl when the call started. A call that reaches the headless server without naming
    /// a running Beutl instance has no editor.
    /// </summary>
    /// <remarks>
    /// The call does not keep the editor open. If its tab closes while the tool awaits, the editor is
    /// disposed, so resolve its services again after each await and stop when they are gone. An editor
    /// of a project in the background is not on screen: work through its services, and do not count on
    /// the user seeing it.
    /// </remarks>
    public IEditorContext? EditorContext { get; }

    /// <summary>
    /// The host services of the call. In both hosts, <see cref="IEditorContextServices.TryGetService{T}"/> resolves
    /// <see cref="IExtensionProvider"/>, and <see cref="Beutl.RuntimeComponents.RuntimeComponentManager"/> for the
    /// software that a <see cref="RuntimeComponentExtension"/> has Beutl install, also while no editor is open. The
    /// headless server offers nothing else.
    /// </summary>
    public IEditorContextServices Services { get; }
}
