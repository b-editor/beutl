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
internal sealed class SettingsSyncColorPalettesDocument : SettingsSyncDocument, ISettingsSyncFileDocument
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

    public override JsonObject CaptureLocal() =>
        new() { [PalettesKey] = ColorPalette.ToJson(_service.GetPalettes(PaletteScope.User)) };

    public override JsonObject Merge(
        JsonObject? cloud,
        JsonObject local,
        IReadOnlyList<SettingsSyncOutboxEntry> pending,
        SettingsSyncMergeContext context
    )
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

        OverlayDefaults(content, pending, key => key == PalettesKey);

        return content;
    }

    public override SettingsSyncApplyResult Apply(
        JsonObject content,
        SettingsSyncMergeContext context,
        IReadOnlySet<string> keep
    )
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

    // A file (#5196) keeps the list as the document does: { "palettes": [ { "Name": "Brand", "Colors": [ … ] } ] }
    public JsonObject? ExportToFile() => CaptureLocal();

    public bool IsFilePart(JsonObject part) => part[PalettesKey] is JsonArray;

    // The palettes have no ids, so the file's are matched with those here by name: the first of a name with the first
    // of that name here, the second with the second. One that is matched takes the file's colors in its place, and the
    // others follow the palettes here. Importing a file again therefore adds nothing.
    public IReadOnlyList<SettingsSyncLocalChange>? ImportFromFile(
        JsonObject part,
        SettingsSyncFileImportContext context
    )
    {
        ImmutableArray<ColorPalette> current = _service.GetPalettes(PaletteScope.User);
        ImmutableArray<ColorPalette>.Builder merged = current.ToBuilder();
        var taken = new HashSet<int>();
        foreach (ColorPalette palette in ColorPalette.ReadList(part[PalettesKey]))
        {
            int index = -1;
            for (int i = 0; i < current.Length && index < 0; i++)
            {
                if (current[i].Name == palette.Name && !taken.Contains(i))
                    index = i;
            }

            if (index < 0)
            {
                merged.Add(palette);
            }
            else
            {
                taken.Add(index);
                merged[index] = palette;
            }
        }

        ImmutableArray<ColorPalette> palettes = merged.ToImmutable();
        if (palettes.SequenceEqual(current))
            return [];

        // As an apply replaces them: saved and shown, and not raised as an edit, which this returns. Null when the
        // preferences could not be written.
        return _service.ReplaceUserPalettes(palettes)
            ? [new SettingsSyncLocalChange(PalettesKey, ColorPalette.ToJson(palettes))]
            : null;
    }

    // An edit of the user's palettes. An apply replaces them without raising this.
    private void OnUserPalettesEdited(object? sender, EventArgs e)
    {
        try
        {
            OnLocalChanged([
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
