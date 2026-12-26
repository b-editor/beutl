using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Beutl.Api.Services.SettingsSync;

// Why a file is not imported.
internal enum SettingsSyncFileError
{
    // Not JSON, or without the marker of a settings file.
    NotSettingsFile,

    // Written in a format newer than this build reads.
    NewerFormat,

    // A settings file that lacks a part of its header, or holds a document in a form its document does not write.
    Malformed,

    // Larger than any settings file is.
    TooLarge,
}

internal sealed class SettingsSyncFileException(SettingsSyncFileError error, Exception? innerException = null)
    : Exception($"The file is not imported: {error}.", innerException)
{
    public SettingsSyncFileError Error { get; } = error;
}

// The header of an exported file: what wrote it, when, and on which environment.
internal sealed record SettingsSyncFileHeader(
    string BeutlVersion,
    DateTimeOffset? ExportedAt,
    string EnvironmentId,
    string EnvironmentName,
    string Os
);

// The file an export writes and an import reads (#5196): indented JSON, so that it can be read and compared.
//
//   {
//     "type": "beutl-settings",
//     "format": 1,
//     "beutlVersion": "1.0.0",
//     "exportedAt": "2026-12-03T09:00:00.0000000+00:00",
//     "environment": { "id": "…", "name": "My PC", "os": "WINDOWS" },
//     "documents": { "settings": { "values": { … } }, "keymap": { "entries": { … } } }
//   }
//
// Each document's part is what that document writes (ISettingsSyncFileDocument). The OS is spelled as the keymap
// document spells platforms.
internal static class SettingsSyncExportFile
{
    // The marker that says what the file is.
    public const string Type = "beutl-settings";

    // The format this build writes. A file with a higher number is refused.
    public const int Format = 1;

    // No file larger than this is read. A document is at most 256 KiB in the cloud, so the documents of a home that
    // syncs come to a few MiB, indented; the rest is room for a home that never synced and grew past that.
    public const int MaxFileBytes = 32 * 1024 * 1024;

    private const string TypeProperty = "type";
    private const string FormatProperty = "format";
    private const string BeutlVersionProperty = "beutlVersion";
    private const string ExportedAtProperty = "exportedAt";
    private const string EnvironmentProperty = "environment";
    private const string IdProperty = "id";
    private const string NameProperty = "name";
    private const string OsProperty = "os";
    private const string DocumentsProperty = "documents";

    // Text other than ASCII is written as it is, so that names stay readable.
    private static readonly JsonSerializerOptions s_options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // The file's content, as UTF-8. Throws a SettingsSyncFileException when it comes out larger than an import reads.
    public static byte[] Write(SettingsSyncFileHeader header, IEnumerable<KeyValuePair<string, JsonObject>> documents)
    {
        var parts = new JsonObject();
        foreach ((string name, JsonObject part) in documents)
            parts[name] = part.DeepClone();

        var file = new JsonObject
        {
            [TypeProperty] = Type,
            [FormatProperty] = Format,
            [BeutlVersionProperty] = header.BeutlVersion,
            [ExportedAtProperty] = header.ExportedAt?.ToString("O", CultureInfo.InvariantCulture),
            [EnvironmentProperty] = new JsonObject
            {
                [IdProperty] = header.EnvironmentId,
                [NameProperty] = header.EnvironmentName,
                [OsProperty] = header.Os,
            },
            [DocumentsProperty] = parts,
        };

        byte[] content = JsonSerializer.SerializeToUtf8Bytes(file, s_options);
        if (content.Length > MaxFileBytes)
            throw new SettingsSyncFileException(SettingsSyncFileError.TooLarge);

        return content;
    }

    // The header and the documents' parts by name. Throws a SettingsSyncFileException for anything that is not a file
    // this build can read. The parts themselves are checked by their documents.
    public static (SettingsSyncFileHeader Header, JsonObject Documents) Read(ReadOnlySpan<byte> content)
    {
        if (content.Length > MaxFileBytes)
            throw new SettingsSyncFileException(SettingsSyncFileError.TooLarge);

        // An editor may save the file with a byte order mark, which the parser takes for a broken first value.
        if (content.StartsWith(Encoding.UTF8.Preamble))
            content = content[Encoding.UTF8.Preamble.Length..];

        JsonObject file;
        try
        {
            if (JsonNode.Parse(content) is not JsonObject root)
                throw new SettingsSyncFileException(SettingsSyncFileError.NotSettingsFile);

            // A node reads its members when they are first asked for, and a name that is there twice fails then. Asked
            // for here, so that nothing fails once values are being taken.
            Materialize(root);
            file = root;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new SettingsSyncFileException(SettingsSyncFileError.NotSettingsFile, ex);
        }

        if (!(TryGetString(file, TypeProperty, out string? type) && type == Type))
            throw new SettingsSyncFileException(SettingsSyncFileError.NotSettingsFile);

        // The format is looked at before anything else of the file: a newer one may keep the rest differently.
        // Read as a number of any size, so that a format far ahead is still told from a broken one.
        if (
            file[FormatProperty] is not JsonValue formatValue
            || formatValue.GetValueKind() != JsonValueKind.Number
            || !double.TryParse(
                formatValue.ToJsonString(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double format
            )
            || !(format >= 1)
            || format != Math.Floor(format)
        )
        {
            throw new SettingsSyncFileException(SettingsSyncFileError.Malformed);
        }

        if (format > Format)
            throw new SettingsSyncFileException(SettingsSyncFileError.NewerFormat);

        if (
            file[EnvironmentProperty] is not JsonObject environment
            || !TryGetString(environment, IdProperty, out string? id)
            || !TryGetString(environment, OsProperty, out string? os)
            || file[DocumentsProperty] is not JsonObject documents
        )
        {
            throw new SettingsSyncFileException(SettingsSyncFileError.Malformed);
        }

        TryGetString(environment, NameProperty, out string? name);
        TryGetString(file, BeutlVersionProperty, out string? version);
        DateTimeOffset? exportedAt =
            TryGetString(file, ExportedAtProperty, out string? time)
            && DateTimeOffset.TryParse(
                time,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out DateTimeOffset parsed
            )
                ? parsed
                : null;
        return (new SettingsSyncFileHeader(version ?? "", exportedAt, id, name ?? "", os), documents);
    }

    // Reads a stream to its end, and no further than a settings file can be long: a stream need not know its length.
    // Throws a SettingsSyncFileException for one that is longer.
    public static async Task<byte[]> ReadBoundedAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxFileBytes)
                throw new SettingsSyncFileException(SettingsSyncFileError.TooLarge);

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static void Materialize(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject members:
                foreach ((_, JsonNode? member) in members)
                    Materialize(member);
                break;
            case JsonArray items:
                foreach (JsonNode? item in items)
                    Materialize(item);
                break;
        }
    }

    private static bool TryGetString(JsonObject parent, string name, [NotNullWhen(true)] out string? text)
    {
        text = null;
        return parent[name] is JsonValue value && value.TryGetValue(out text) && text is not null;
    }
}
