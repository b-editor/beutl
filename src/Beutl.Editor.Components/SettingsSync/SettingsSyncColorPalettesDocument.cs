using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Controls.PropertyEditors;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.SettingsSync;

// The "color-palettes" document (#5087): the user's palettes, as the preferences store them.
//
//   { "schema": 1, "palettes": [ { "Name": "Brand", "Colors": [ { "Color": "#FF0000FF", "Name": "Blue" } ] } ] }
//
// The list is ordered and its palettes have no ids, so it is one value under one key: when two environments change it,
// the later sync's list wins. Turning sync on appends the palettes here that the cloud lacks, whatever the choice. The
// recent colors and a project's palettes are not in it, and stay where they are.
internal sealed class SettingsSyncColorPalettesDocument : SettingsSyncDocument
{
    public const string DocumentName = "color-palettes";

    // The document's one key, which is also the property that holds the list.
    internal const string PalettesKey = "palettes";

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncColorPalettesDocument>();
    private readonly ColorPaletteService _service;

    public SettingsSyncColorPalettesDocument(ColorPaletteService service)
    {
        _service = service;
        service.UserPalettesEdited += OnUserPalettesEdited;
    }

    public override string Name => DocumentName;

    public override void Dispose() => _service.UserPalettesEdited -= OnUserPalettesEdited;

    public override JsonObject CaptureLocal()
        => new() { [PalettesKey] = ColorPalette.ToJson(_service.GetPalettes(PaletteScope.User)) };

    public override JsonObject Merge(
        JsonObject? cloud, JsonObject local, IReadOnlyList<SettingsSyncOutboxEntry> pending,
        SettingsSyncMergeContext context)
    {
        JsonObject content = CopyOrCreate(cloud);

        // Only turning sync on takes palettes from here; in a regular cycle the cloud's list is the list. One that a
        // newer build wrote in another form stays as it is.
        if (context.IsEnabling && (content[PalettesKey] is null or JsonArray))
        {
            if (content[PalettesKey] is not JsonArray palettes)
                content[PalettesKey] = palettes = [];

            ImmutableArray<ColorPalette> known = ColorPalette.ReadList(palettes);
            // The same name and colors make the same palette.
            foreach (ColorPalette palette in ColorPalette.ReadList(local[PalettesKey]))
            {
                if (!known.Contains(palette))
                    palettes.Add(palette.ToJson());
            }
        }

        foreach (SettingsSyncOutboxEntry entry in pending.OrderBy(entry => entry.Sequence))
        {
            if (entry.Slot != SettingsSyncSlot.Default || entry.Key != PalettesKey)
                continue;

            if (entry.Removed)
                content.Remove(PalettesKey);
            else
                content[PalettesKey] = entry.Value?.DeepClone();
        }

        return content;
    }

    public override SettingsSyncApplyResult Apply(
        JsonObject content, SettingsSyncMergeContext context, IReadOnlySet<string> keep)
    {
        try
        {
            // The outbox has a newer list of this environment's, or the cloud has none this build can read.
            if (keep.Contains(PalettesKey) || content[PalettesKey] is not JsonArray list)
                return SettingsSyncApplyResult.None;

            ImmutableArray<ColorPalette> palettes = ColorPalette.ReadList(list);
            if (palettes.SequenceEqual(_service.GetPalettes(PaletteScope.User)))
                return SettingsSyncApplyResult.None;

            return _service.ReplaceUserPalettes(palettes)
                ? new SettingsSyncApplyResult([PalettesKey])
                : SettingsSyncApplyResult.None;
        }
        catch (Exception ex)
        {
            // Such as an open picker failing on Changed. Nothing may escape: it would end the cycle.
            _logger.LogWarning(ex, "Could not apply the synced color palettes.");
            return SettingsSyncApplyResult.None;
        }
    }

    // An edit of the user's palettes. An apply replaces them without raising this.
    private void OnUserPalettesEdited(object? sender, EventArgs e)
    {
        try
        {
            OnLocalChanged(
            [
                new SettingsSyncLocalChange(PalettesKey, ColorPalette.ToJson(_service.GetPalettes(PaletteScope.User))),
            ]);
        }
        catch (Exception ex)
        {
            // Raised inside the edit, which has saved the palettes and must not fail now.
            _logger.LogError(ex, "Could not record a color palette change for settings sync.");
        }
    }
}
