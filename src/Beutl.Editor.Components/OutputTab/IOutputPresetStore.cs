namespace Beutl.Editor.Components.OutputTab;

// The presets that the user saved, which are for the scenes of every project.
internal interface IOutputPresetStore
{
    ICoreList<OutputPresetItem> Items { get; }

    void SaveItems();
}
