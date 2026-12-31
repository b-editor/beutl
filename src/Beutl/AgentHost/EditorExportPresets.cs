using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.AgentToolkit.Rendering;
using Beutl.Editor.Components.OutputTab;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;

namespace Beutl.AgentHost;

// The presets of the export panel for agents. What an agent changes shows in every window at once.
internal sealed class EditorExportPresets(IOutputPresetStore store) : IExportPresets
{
    public IReadOnlyList<ExportPreset> List() => Dispatcher.UIThread.Invoke(
        () => (IReadOnlyList<ExportPreset>)[.. Items.Select(item => new ExportPreset(item.Name.Value, (JsonObject)item.Json.DeepClone()))]);

    public void Save(ExportPreset preset) => Dispatcher.UIThread.Invoke(() =>
    {
        var item = new OutputPresetItem(SceneOutputExtension.Instance, (JsonObject)preset.Settings.DeepClone(), preset.Name);
        if (Find(preset.Name) is { } same) store.Items[store.Items.IndexOf(same)] = item;
        else store.Items.Add(item);
        store.SaveItems();
    });

    public bool Delete(string name) => Dispatcher.UIThread.Invoke(() =>
    {
        if (Find(name) is not { } item) return false;

        store.Items.Remove(item);
        store.SaveItems();
        return true;
    });

    // Those that the panel offers.
    private IEnumerable<OutputPresetItem> Items
        => store.Items.Where(item => item.Extension is SceneOutputExtension && !OutputPresetService.IsBuiltIn(item));

    private OutputPresetItem? Find(string name) => Items.FirstOrDefault(item => item.Name.Value == name);
}
