using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.LibraryTab;

// Adds library items and templates at the playhead, the way a drop on the player does, so neither the
// library nor the timeline has to be open.
public sealed partial class LibraryTabExtension
{
    private static readonly ILogger s_logger = Log.CreateLogger<LibraryTabExtension>();
    private static readonly MediaTime s_defaultElementLength = MediaTime.FromSeconds(5);

    public override IEnumerable<ContextCommandDefinition> ContextCommands =>
    [
        Command("library.addElement", Strings.AddElement, _ => true, AddElementAsync),
        Command("library.addElementFromTemplate", Strings.AddFromTemplate,
            editor => FindElementTemplates(editor).Length > 0, AddElementFromTemplateAsync),
    ];

    private static ContextCommandDefinition Command(
        string id, string displayName, Func<IEditorContext, bool> canExecute,
        Func<IEditorContext, Scene, IContextCommandInteraction, Task> execute)
        => new(id, displayName, "", [])
        {
            Scope = ContextCommandScope.Extension,
            CanExecute = execution => execution.EditorContext is { } editor && editor.GetService<Scene>() is not null && canExecute(editor),
            ExecuteAsync = execution => execution is { Interaction: { } interaction, EditorContext: { } editorContext }
                && editorContext.GetService<Scene>() is { } scene
                    ? execute(editorContext, scene, interaction)
                    : Task.CompletedTask
        };

    private static async Task AddElementAsync(IEditorContext editorContext, Scene scene, IContextCommandInteraction interaction)
    {
        LibraryService library = editorContext.GetRequiredService<LibraryService>();
        ContextCommandPickItem<LibraryElementItem>[] items = EnumerateEngineObjects(library.Items, null).ToArray();
        if (await interaction.ShowQuickPickAsync(items) is not { Value: { } item }) return;

        await AddAtPlayheadAsync(editorContext, scene, interaction.CancellationToken,
            (start, layer) => LibraryElementDescription.Create(
                library, item.LibraryItemId, item.Type, start, s_defaultElementLength, layer));
    }

    private static async Task AddElementFromTemplateAsync(
        IEditorContext editorContext, Scene scene, IContextCommandInteraction interaction)
    {
        // The directory path goes in the description, as a library group's does, so typing a package's name
        // filters to its templates.
        ContextCommandPickItem<ObjectTemplateItem>[] items = ObjectTemplateFolder
            .Create(editorContext.GetRequiredService<ObjectTemplateService>(), FindElementTemplates(editorContext))
            .Flatten()
            .Select(t => new ContextCommandPickItem<ObjectTemplateItem>(t.Template.Name.Value, t.Template, t.Path))
            .ToArray();
        if (await interaction.ShowQuickPickAsync(items) is not { Value: { } template }) return;

        await AddAtPlayheadAsync(editorContext, scene, interaction.CancellationToken,
            (start, layer) => ElementTemplateResolver.CreateDescription(template, start, layer));
    }

    private static ObjectTemplateItem[] FindElementTemplates(IEditorContext editorContext)
    {
        return ElementTemplateResolver.FindElementTemplates(editorContext.GetRequiredService<ObjectTemplateService>()).ToArray();
    }

    // Flattens the library the way the timeline's "Add element" menu does; the group path goes in the
    // description so typing a group name filters to its items.
    private static IEnumerable<ContextCommandPickItem<LibraryElementItem>> EnumerateEngineObjects(
        IEnumerable<LibraryItem> items, string? group)
    {
        foreach (LibraryItem item in items)
        {
            switch (item)
            {
                case SingleTypeLibraryItem single when single.Format == KnownLibraryItemFormats.EngineObject:
                    yield return new(single.DisplayName, new LibraryElementItem(single.Id, single.ImplementationType), group);
                    break;

                case MultipleTypeLibraryItem multiple
                    when multiple.Types.TryGetValue(KnownLibraryItemFormats.EngineObject, out Type? type):
                    yield return new(multiple.DisplayName, new LibraryElementItem(null, type), group);
                    break;

                case GroupLibraryItem child:
                    string path = group is null ? child.DisplayName : $"{group} / {child.DisplayName}";
                    foreach (ContextCommandPickItem<LibraryElementItem> nested in EnumerateEngineObjects(child.Items, path))
                        yield return nested;
                    break;
            }
        }
    }

    // The cancellation token stops the add when the user switches editors while it is being prepared.
    private static async Task AddAtPlayheadAsync(
        IEditorContext editorContext, Scene scene, CancellationToken cancellationToken,
        Func<MediaTime, int, ElementDescription> createDescription)
    {
        (MediaTime start, int layer) = PlayheadPlacement.Find(editorContext, scene);
        ElementDescription description = createDescription(start, layer);

        // An open timeline also scrolls to the new clip and reports the failure itself.
        if (editorContext.FindToolTab<TimelineTabViewModel>() is { } timeline)
        {
            await timeline.AddElementWithResultAsync(description, cancellationToken);
            return;
        }

        ElementAddResult result = await editorContext.GetRequiredService<IElementAdder>()
            .AddAsync([description], cancellationToken);
        if (result.IsSuccess) return;

        if (result.Failure is LockedElementLayerFailure)
        {
            editorContext.GetRequiredService<INotificationService>().ShowWarning(Strings.Lock, Strings.LayerIsLocked);
            return;
        }

        if (result.Failure is ElementEditorSuspendedFailure)
        {
            editorContext.GetRequiredService<INotificationService>().ShowWarning(Strings.AddElement, Strings.Output_WorkspaceBusy);
            return;
        }

        s_logger.LogError(result.Failure?.Exception, "Failed to add an element: {FailureId}", result.Failure?.Id);
        editorContext.GetRequiredService<INotificationService>().ShowError(Strings.AddElement, MessageStrings.UnexpectedError);
    }
}
