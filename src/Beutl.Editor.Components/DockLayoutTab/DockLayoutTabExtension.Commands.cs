using Beutl.Editor.Components.DockLayoutTab.ViewModels;
using Beutl.Editor.Components.Helpers;

namespace Beutl.Editor.Components.DockLayoutTab;

// Saves, applies, renames and deletes dock layouts from the palette, without opening the dock layout tab.
// The operations go through DockLayoutViewModel so they report success and failure the way the tab does.
public sealed partial class DockLayoutTabExtension
{
    private readonly DockLayoutPresetService? _presetService;

    public DockLayoutTabExtension() { }

    internal DockLayoutTabExtension(DockLayoutPresetService presetService)
    {
        _presetService = presetService;
    }

    // Resolved on use so that creating Instance does not load the presets.
    private DockLayoutPresetService PresetService => _presetService ?? DockLayoutPresetService.Instance;

    public override IEnumerable<ContextCommandDefinition> ContextCommands =>
        [
            Command("dockLayout.saveDockLayout", Strings.SaveDockLayoutAs, needsPresets: false, SaveAsync),
            Command("dockLayout.applyDockLayout", Strings.ApplyDockLayout, needsPresets: false, ApplyAsync),
            Command("dockLayout.renameDockLayout", Strings.RenameDockLayout, needsPresets: true, RenameAsync),
            Command("dockLayout.deleteDockLayout", Strings.DeleteDockLayout, needsPresets: true, DeleteAsync),
        ];

    private ContextCommandDefinition Command(
        string id,
        string displayName,
        bool needsPresets,
        Func<DockLayoutViewModel, IContextCommandInteraction, Task> execute
    ) =>
        new(id, displayName, "", [])
        {
            Scope = ContextCommandScope.Extension,
            CanExecute = execution =>
                HasDock(execution.EditorContext) && (!needsPresets || PresetService.Items.Count > 0),
            ExecuteAsync = async execution =>
            {
                if (
                    execution is { Interaction: { } interaction, EditorContext: { } editorContext }
                    && HasDock(editorContext)
                )
                {
                    using var layouts = new DockLayoutViewModel(editorContext, PresetService);
                    await execute(layouts, interaction);
                }
            },
        };

    private static async Task SaveAsync(DockLayoutViewModel layouts, IContextCommandInteraction interaction)
    {
        // Like the tab, saving under an existing name replaces that layout.
        string? name = await interaction.ShowInputAsync(
            new ContextCommandInputOptions { Value = layouts.SuggestName(), Validate = CommandPaletteInput.Required }
        );
        if (name is not null)
            layouts.Save(name);
    }

    private static async Task ApplyAsync(DockLayoutViewModel layouts, IContextCommandInteraction interaction)
    {
        ContextCommandPickItem<object>[] items =
        [
            .. layouts.BuiltInLayouts.Select(item => new ContextCommandPickItem<object>(
                item.Name,
                item,
                Strings.BuiltIn
            )),
            .. layouts.Items.Select(item => new ContextCommandPickItem<object>(item.Name.Value, item)),
        ];
        object? picked = (await interaction.ShowQuickPickAsync(items))?.Value;
        switch (picked)
        {
            case BuiltInDockLayoutItem builtIn:
                layouts.ApplyBuiltIn(builtIn);
                break;
            // The list is stored outside the scene, so another window may have removed the layout meanwhile.
            case DockLayoutPresetItem preset when layouts.Items.Contains(preset):
                layouts.Apply(preset);
                break;
        }
    }

    private async Task RenameAsync(DockLayoutViewModel layouts, IContextCommandInteraction interaction)
    {
        if (await PickAsync(layouts, interaction) is not { } item)
            return;

        string? name = await interaction.ShowInputAsync(
            new ContextCommandInputOptions
            {
                Value = item.Name.Value,
                Validate = value =>
                    CommandPaletteInput.Required(value)
                    ?? (
                        PresetService.Find(value) is { } other && !ReferenceEquals(other, item)
                            ? Strings.CommandPalette_NameInUse
                            : null
                    ),
            }
        );
        if (name is not null)
            layouts.Rename(item, name);
    }

    private static async Task DeleteAsync(DockLayoutViewModel layouts, IContextCommandInteraction interaction)
    {
        if (await PickAsync(layouts, interaction) is { } removed)
            layouts.Remove(removed);
    }

    private static async Task<DockLayoutPresetItem?> PickAsync(
        DockLayoutViewModel layouts,
        IContextCommandInteraction interaction
    )
    {
        ContextCommandPickItem<DockLayoutPresetItem>[] items = layouts
            .Items.Select(item => new ContextCommandPickItem<DockLayoutPresetItem>(item.Name.Value, item))
            .ToArray();
        DockLayoutPresetItem? picked = (await interaction.ShowQuickPickAsync(items))?.Value;
        // The list is stored outside the scene, so another window may have removed the layout meanwhile.
        return picked is not null && layouts.Items.Contains(picked) ? picked : null;
    }
}
