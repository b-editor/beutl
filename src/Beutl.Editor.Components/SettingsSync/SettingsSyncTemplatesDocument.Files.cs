using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Editor.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.SettingsSync;

// The template files as a sync reads and writes them, and the entries of the index.
internal sealed partial class SettingsSyncTemplatesDocument
{
    // No template of this size fits a part, with or without its preview, so its file is not read.
    private const long MaxFileBytes = 8 * 1024 * 1024;

    // Strict, so that a file that is not UTF-8 is told from one that is: only that one comes back byte for byte.
    private static readonly UTF8Encoding s_strictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true
    );

    // The name of the part that holds the template under a key: "tpl-" and the first 130 bits of the key's SHA-256 in
    // lower-case base32, which the server's name rule takes (^[a-z][a-z0-9-]{0,31}$).
    internal static string PartName(string key)
    {
        const string Alphabet = "abcdefghijklmnopqrstuvwxyz234567";
        const int Characters = 26;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var name = new StringBuilder(PartNamePrefix, PartNamePrefix.Length + Characters);
        int buffer = 0;
        int bits = 0;
        int next = 0;
        for (int i = 0; i < Characters; i++)
        {
            if (bits < 5)
            {
                buffer = (buffer << 8) | hash[next++];
                bits += 8;
            }

            bits -= 5;
            name.Append(Alphabet[(buffer >> bits) & 31]);
            buffer &= (1 << bits) - 1;
        }

        return name.ToString();
    }

    internal static string ObjectKey(Guid id) => ObjectKeyPrefix + id.ToString("D");

    internal static string NodeKey(string name) => NodeKeyPrefix + name;

    // The SHA-256 of a text as a file holds it, in lower-case hex.
    internal static string HashOf(string text) => HashOf(Encoding.UTF8.GetBytes(text));

    private static string HashOf(byte[] utf8) => Convert.ToHexStringLower(SHA256.HashData(utf8));

    // A name another environment gave a template, as a file name here: what this platform refuses in a name becomes an
    // underscore, and a name left empty becomes the one a template saved without a name gets.
    internal static string ToFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(name.Length);
        foreach (char c in name)
            builder.Append(c is '/' or '\\' || Array.IndexOf(invalid, c) >= 0 ? '_' : c);

        // Windows drops the dots and spaces a name ends with, which would leave another name on disk than asked for.
        string result = builder.ToString().TrimEnd('.', ' ');
        return result.Length == 0 ? "Template" : result;
    }

    // A file may be held open by another Beutl that is saving it, or by an editor.
    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    // Through a temporary file and a move, so that no reader sees half a template. Without overwrite, a file that is
    // already there throws an IOException and stays as it is.
    private static void WriteFile(string path, string text, bool overwrite)
    {
        string directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left behind; it is no template.
            }
        }
    }

    // The key of an object template's file: the id it carries. Null for a file that is no object template.
    private static string? ReadObjectKey(ReadOnlySpan<byte> utf8)
    {
        if (utf8.StartsWith(Encoding.UTF8.Preamble))
            utf8 = utf8[Encoding.UTF8.Preamble.Length..];

        try
        {
            var reader = new Utf8JsonReader(utf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return null;

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                bool isId = reader.ValueTextEquals(nameof(ObjectTemplateItem.Id));
                if (!reader.Read())
                    return null;

                if (isId)
                {
                    return reader.TokenType == JsonTokenType.String && Guid.TryParse(reader.GetString(), out Guid id)
                        ? ObjectKey(id)
                        : null;
                }

                reader.Skip();
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The file's text without the preview image, written as the template service writes a template. False for a text
    // that has no preview to leave out.
    private static bool TryRemovePreview(string text, [NotNullWhen(true)] out string? smaller)
    {
        smaller = null;
        try
        {
            // A byte order mark is no JSON.
            if (
                JsonNode.Parse(text.TrimStart((char)0xFEFF)) is not JsonObject json
                || !json.Remove(nameof(ObjectTemplateItem.Preview))
            )
            {
                return false;
            }

            using var stream = new MemoryStream();
            // Text outside ASCII as it is, not as six bytes a character against the size limit.
            var options = new JsonWriterOptions
            {
                Indented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            };
            using (var writer = new Utf8JsonWriter(stream, options))
                json.WriteTo(writer);

            smaller = Encoding.UTF8.GetString(stream.ToArray());
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // Such as a file that names one property twice.
            return false;
        }
    }

    private static bool Fits(string text) =>
        text.Length <= SettingsSyncJson.MaxContentBytes
        && SettingsSyncJson.ContentBytes(PartContent(text)) <= SettingsSyncJson.MaxContentBytes;

    // Reads every template file there is. Of two files that carry one id, the one named as this home's copy names the
    // template's file is the template, otherwise the first by name. The other is left alone.
    private TemplateScan ScanFiles(IReadOnlyDictionary<string, TemplateEntry> home)
    {
        var scan = new TemplateScan(_objects, _nodes);
        foreach (TemplateFolder folder in (TemplateFolder[])[_objects, _nodes])
        {
            FolderScan state = scan.Of(folder);
            state.Exists = Directory.Exists(folder.Root);
            foreach (FileInfo file in folder.EnumerateFiles().OrderBy(file => file.Name, StringComparer.Ordinal))
            {
                string name = Path.GetFileNameWithoutExtension(file.Name);
                state.Names.Add(name);
                FileStamp stamp;
                byte[] bytes;
                try
                {
                    // Before the read: a write that lands in between then shows as a change at the next sync.
                    stamp = FileStamp.Of(file);
                    if (stamp.Length > MaxFileBytes)
                    {
                        scan.Stamps[file.FullName] = stamp;
                        state.Unknown.Add(name);
                        scan.Oversized++;
                        continue;
                    }

                    bytes = ReadShared(file.FullName);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Removed since it was listed.
                    state.Names.Remove(name);
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // There, but not to be read now. Its stamp is left out, so the next cycle looks again.
                    _logger.LogWarning(
                        ex,
                        "Could not read the template file {Path}; it is left out of this sync.",
                        file.FullName
                    );
                    state.Busy.Add(name);
                    continue;
                }

                scan.Stamps[file.FullName] = stamp;
                string? key = folder.IsObject ? ReadObjectKey(bytes) : NodeKey(name);
                if (key is null || !TryDecode(bytes, out string? text))
                {
                    state.Unknown.Add(name);
                    continue;
                }

                if (!scan.Templates.ContainsKey(key) || home.GetValueOrDefault(key)?.LocalName == name)
                    scan.Templates[key] = new LocalTemplate(
                        key,
                        folder,
                        file.FullName,
                        name,
                        text,
                        HashOf(bytes),
                        stamp
                    );
            }
        }

        return scan;
    }

    // Text that the document store keeps as it is: valid UTF-8, and no NUL, which a JSON column refuses.
    private static bool TryDecode(byte[] bytes, [NotNullWhen(true)] out string? text)
    {
        try
        {
            text = s_strictUtf8.GetString(bytes);
            return !text.Contains('\0');
        }
        catch (DecoderFallbackException)
        {
            text = null;
            return false;
        }
    }

    // One of the two folders. Only its top level holds the user's templates.
    private sealed record TemplateFolder(string Root, bool IsObject)
    {
        public string KeyPrefix => IsObject ? ObjectKeyPrefix : NodeKeyPrefix;

        public string FilePath(string name) => Path.Combine(Root, name + ".json");

        // None when the folder is not there.
        public IEnumerable<FileInfo> EnumerateFiles()
        {
            var directory = new DirectoryInfo(Root);
            return directory.Exists
                ? directory
                    .EnumerateFiles("*.json", SearchOption.TopDirectoryOnly)
                    .Where(file => file.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
                : [];
        }
    }

    // What tells a file from the one a sync saw, without reading it.
    private readonly record struct FileStamp(long Length, DateTime LastWriteUtc)
    {
        public static FileStamp Of(FileInfo file) => new(file.Length, file.LastWriteTimeUtc);

        public static FileStamp Of(string path) => Of(new FileInfo(path));
    }

    // A template's file as a scan read it. Name is the file's name without the extension.
    private sealed record LocalTemplate(
        string Key,
        TemplateFolder Folder,
        string Path,
        string Name,
        string Text,
        string Hash,
        FileStamp Stamp
    );

    private sealed class FolderScan
    {
        public bool Exists { get; set; }

        // The names of the files there, as the file system compares them on Windows and macOS.
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);

        // Of files that are there but could not be read now.
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);

        // Of files that are there but are no template this build can sync, such as one that is not JSON.
        public HashSet<string> Unknown { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class TemplateScan(TemplateFolder objects, TemplateFolder nodes)
    {
        private readonly FolderScan _objects = new();
        private readonly FolderScan _nodes = new();

        // By key.
        public Dictionary<string, LocalTemplate> Templates { get; } = new(StringComparer.Ordinal);

        // Of every file that was looked at, by path. A sync keeps it in step with what it writes.
        public Dictionary<string, FileStamp> Stamps { get; } = new(StringComparer.Ordinal);

        // Files too large to be read at all.
        public int Oversized { get; set; }

        public TemplateFolder FolderOf(string key) =>
            key.StartsWith(ObjectKeyPrefix, StringComparison.Ordinal) ? objects : nodes;

        public FolderScan Of(TemplateFolder folder) => folder.IsObject ? _objects : _nodes;

        public FolderScan Of(string key) => Of(FolderOf(key));
    }

    // An entry of the index, or of the copy of it this home keeps. Raw is a node of its own.
    private sealed record TemplateEntry(
        JsonObject Raw,
        string Name,
        string Hash,
        string Document,
        string? SourceHash,
        string? File
    )
    {
        // The name of the template's file here.
        public string LocalName => File ?? Name;

        // Whether a file holds what the entry's part holds: the same text, or the text the part was cut from.
        public bool HasTextOf(LocalTemplate local) => local.Hash == Hash || local.Hash == SourceHash;

        public static TemplateEntry Create(string name, string hash, string document, string? sourceHash)
        {
            var raw = new JsonObject
            {
                [NameProperty] = name,
                [HashProperty] = hash,
                [DocumentProperty] = document,
            };
            if (sourceHash is not null)
                raw[SourceHashProperty] = sourceHash;

            return new TemplateEntry(raw, name, hash, document, sourceHash, null);
        }

        // The entry for a template whose file here has the given name.
        public TemplateEntry WithFile(string fileName) =>
            this with
            {
                File = string.Equals(fileName, Name, StringComparison.Ordinal) ? null : fileName,
            };

        public TemplateEntry WithName(string name)
        {
            var raw = (JsonObject)Raw.DeepClone();
            raw[NameProperty] = name;
            return this with { Raw = raw, Name = name };
        }

        // As the index has it: the file's name here is this home's own business.
        public JsonObject ToIndexJson()
        {
            var raw = (JsonObject)Raw.DeepClone();
            raw.Remove(FileProperty);
            return raw;
        }

        public JsonObject ToHomeJson()
        {
            JsonObject raw = ToIndexJson();
            if (File is not null)
                raw[FileProperty] = File;

            return raw;
        }

        // The entries this build can read, by key. unreadable takes the keys of templates whose entry it cannot read,
        // such as one a newer build wrote: they stay in the index as they are, and the files here stay too.
        public static Dictionary<string, TemplateEntry> ReadAll(JsonObject? content, out HashSet<string> unreadable)
        {
            var entries = new Dictionary<string, TemplateEntry>(StringComparer.Ordinal);
            unreadable = new HashSet<string>(StringComparer.Ordinal);
            if (content?[EntriesProperty] is not JsonObject all)
                return entries;

            foreach ((string key, JsonNode? value) in all)
            {
                if (!TryParseKey(key, out bool isObject, out string? rest))
                    continue;

                if (Read(isObject, rest, value) is { } entry)
                    entries[key] = entry;
                else
                    unreadable.Add(key);
            }

            return entries;
        }

        private static TemplateEntry? Read(bool isObject, string rest, JsonNode? value)
        {
            if (
                value is not JsonObject raw
                || !TryGetString(raw, HashProperty, out string? hash)
                || !IsHash(hash)
                || !TryGetString(raw, DocumentProperty, out string? document)
                || !IsPartName(document)
            )
            {
                return null;
            }

            // A node template's name is its key.
            string? name = rest;
            if (isObject && (!TryGetString(raw, NameProperty, out name) || name.Length == 0))
                return null;

            return new TemplateEntry(
                (JsonObject)raw.DeepClone(),
                name,
                hash,
                document,
                TryGetString(raw, SourceHashProperty, out string? sourceHash) && IsHash(sourceHash) ? sourceHash : null,
                isObject && TryGetString(raw, FileProperty, out string? file) && file.Length > 0 ? file : null
            );
        }

        private static bool TryGetString(JsonObject raw, string property, [NotNullWhen(true)] out string? text)
        {
            text = null;
            return raw[property] is JsonValue value && value.TryGetValue(out text) && text is not null;
        }

        private static bool IsHash(string text) =>
            text.Length == 64 && text.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

        // A name the session takes for a part, and the server for a document.
        private static bool IsPartName(string text) =>
            text.Length is > 4 and <= 32
            && text.StartsWith(PartNamePrefix, StringComparison.Ordinal)
            && text.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');
    }

    // A key as this build writes it: "object/" and an id, or "node/" and a name. Any other, such as a kind a newer build
    // added, stays in the index as it is.
    internal static bool TryParseKey(string key, out bool isObject, [NotNullWhen(true)] out string? rest)
    {
        isObject = key.StartsWith(ObjectKeyPrefix, StringComparison.Ordinal);
        rest = null;
        if (isObject)
        {
            string id = key[ObjectKeyPrefix.Length..];
            if (
                !Guid.TryParseExact(id, "D", out Guid parsed)
                || !string.Equals(id, parsed.ToString("D"), StringComparison.Ordinal)
            )
                return false;

            rest = id;
            return true;
        }

        if (!key.StartsWith(NodeKeyPrefix, StringComparison.Ordinal) || key.Length == NodeKeyPrefix.Length)
            return false;

        rest = key[NodeKeyPrefix.Length..];
        return true;
    }
}
