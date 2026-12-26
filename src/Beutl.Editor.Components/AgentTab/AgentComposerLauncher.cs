using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.AgentTab;

internal static class AgentComposerLauncher
{
    public static bool IsAvailable(IEditorContext? editor) =>
        editor is { IsEnabled.Value: true } && editor.GetService<IAgentWorkspaceHost>() is not null;

    public static Task SendElementsAsync(IEditorContext editor, IReadOnlyList<Element> elements) =>
        SendAsync(editor, elements.Select(CreateElementMention).ToArray());

    public static Task SendObjectAsync(IEditorContext editor, CoreObject obj, Element? owner = null)
    {
        owner ??= (obj as IHierarchical)?.FindHierarchicalParent<Element>();
        Scene? scene = owner?.FindHierarchicalParent<Scene>() ?? editor.Object as Scene;
        Type type = obj.GetType();
        string name = obj.Name.Value;
        return SendAsync(
            editor,
            [
                new(
                    AgentContextMentionKind.Object,
                    string.IsNullOrWhiteSpace(name) ? TypeDisplayHelpers.GetLocalizedName(type) : name,
                    obj.Id.Value.ToString("D"),
                    SceneId: scene?.Id.Value.ToString("D"),
                    ElementId: owner?.Id.Value.ToString("D"),
                    TypeName: type.FullName ?? type.Name
                ),
            ]
        );
    }

    public static Task SendFrameAsync(IEditorContext editor) => SendAsync(editor, captureFrame: true);

    public static Task SendFileAsync(IEditorContext editor, string filePath) => SendAsync(editor, filePath: filePath);

    internal static AgentNoteElement CreateNoteElement(Element element)
    {
        string? name = element.Name.Value;
        if (string.IsNullOrWhiteSpace(name))
            name = element.Objects.FirstOrDefault() is { } first
                ? TypeDisplayHelpers.GetLocalizedName(first.GetType())
                : AgentStrings.MentionElement;
        return new(element.Id.Value.ToString("D"), name);
    }

    internal static AgentContextMention CreateElementMention(Element element)
    {
        string name = element.Name.Value;
        var range = element.Range;
        double start = range.Start.ToSeconds();
        double end = range.End.ToSeconds();
        return new(
            AgentContextMentionKind.Element,
            string.IsNullOrWhiteSpace(name) ? AgentStrings.MentionElement : name,
            element.Id.Value.ToString("D"),
            element.Uri is { IsFile: true } uri ? uri.LocalPath : null,
            FormattableString.Invariant($"{start:R}–{end:R} s · Layer {element.ZIndex.Value}"),
            SceneId: element.FindHierarchicalParent<Scene>()?.Id.Value.ToString("D"),
            StartSeconds: start,
            EndSeconds: end
        );
    }

    private static Task SendAsync(
        IEditorContext editor,
        IReadOnlyList<AgentContextMention>? mentions = null,
        bool captureFrame = false,
        string? filePath = null
    )
    {
        if (!IsAvailable(editor))
            return Task.CompletedTask;

        return OpenTab(editor, FindTab(editor))?.PopulateComposerAsync(mentions, captureFrame, filePath)
            ?? Task.CompletedTask;
    }

    // The Agent tab that takes what the rest of the editor sends.
    internal static AgentTabViewModel? FindTab(IEditorContext editor) =>
        editor.FindToolTab<AgentTabViewModel>(tab => tab.IsSelected.Value) ?? editor.FindToolTab<AgentTabViewModel>();

    // Brings the tab, or a new one, into sight.
    private static AgentTabViewModel? OpenTab(IEditorContext editor, AgentTabViewModel? tab)
    {
        bool created = tab is null;
        if (tab is null)
        {
            if (!AgentTabExtension.Instance.TryCreateContext(editor, out var context))
                return null;
            tab = (AgentTabViewModel)context;
        }
        if (!editor.OpenToolTab(tab))
        {
            if (created)
                tab.Dispose();
            return null;
        }

        tab.IsSelected.Value = true;
        return tab;
    }

    // Puts a note into the composer, and leaves the focus where the user goes on marking. The first note shows the tab.
    internal static Task AddNoteAsync(IEditorContext editor, AgentReviewNote note)
    {
        if (!IsAvailable(editor))
            return Task.CompletedTask;
        AgentTabViewModel? tab = FindTab(editor) is { HasNotes: true } marking
            ? marking
            : OpenTab(editor, FindTab(editor));
        return tab?.AddNoteAsync(note) ?? Task.CompletedTask;
    }
}
