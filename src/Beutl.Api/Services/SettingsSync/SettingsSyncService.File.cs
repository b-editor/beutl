using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

// Exporting what settings sync covers to a file, and importing such a file (#5196): a backup, and a way to carry
// settings to another PC without the cloud. Both work whatever the state of sync, and without an account.
//
// Only the documents that say so take part (ISettingsSyncFileDocument). An import is the user's edit: each document
// sets the file's values here, and they are recorded as an edit made by hand is, into the outbox when the document is
// synced and nowhere when it is not.
internal sealed partial class SettingsSyncService
{
    // What this environment has of every document that takes part, as a file's content.
    public async Task<SettingsSyncFileExport> ExportAsync()
    {
        var parts = new List<KeyValuePair<string, JsonObject>>();
        var leftOut = new List<string>();
        await _runOnUiThread(() =>
            {
                foreach (SettingsSyncDocument document in _documents)
                {
                    if (document is not ISettingsSyncFileDocument file)
                        continue;

                    try
                    {
                        if (file.ExportToFile() is { } part)
                        {
                            parts.Add(new(document.Name, part));
                            continue;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Could not export {Document} to a file.", document.Name);
                    }

                    leftOut.Add(document.Name);
                }
            })
            .ConfigureAwait(false);

        SettingsSyncEnvironmentFile environment = EnvironmentSnapshot();
        var header = new SettingsSyncFileHeader(
            _clientVersion,
            _time.GetUtcNow(),
            environment.Id,
            environment.Name,
            environment.Os
        );
        return new SettingsSyncFileExport(SettingsSyncExportFile.Write(header, parts), leftOut);
    }

    // Reads a file, and decides everything that can refuse it: its size, its header, and the form of every document
    // that takes part here. Throws a SettingsSyncFileException for a file that is refused. Nothing here changes, also
    // not for a file that is read: ImportAsync takes its values.
    public async Task<SettingsSyncFileImport> ReadImportAsync(
        Stream stream,
        CancellationToken cancellationToken = default
    )
    {
        byte[] content = await SettingsSyncExportFile.ReadBoundedAsync(stream, cancellationToken).ConfigureAwait(false);
        (SettingsSyncFileHeader header, JsonObject documents) = SettingsSyncExportFile.Read(content);

        var parts = new List<(SettingsSyncDocument Document, JsonObject Part)>();
        var skipped = new List<string>();
        // In the order a cycle syncs the documents.
        foreach (SettingsSyncDocument document in _documents)
        {
            if (!documents.TryGetPropertyValue(document.Name, out JsonNode? node))
                continue;

            if (document is not ISettingsSyncFileDocument file)
            {
                skipped.Add(document.Name);
                continue;
            }

            if (node is not JsonObject part || !file.IsFilePart(part))
                throw new SettingsSyncFileException(SettingsSyncFileError.Malformed);

            parts.Add((document, part));
        }

        // A document this build does not know, such as one a newer build added.
        skipped.AddRange(
            documents
                .Select(pair => pair.Key)
                .Where(name => Array.TrueForAll(_documents, document => document.Name != name))
        );

        SettingsSyncEnvironmentFile environment = EnvironmentSnapshot();
        var context = new SettingsSyncFileImportContext(
            // An id is a home's own (SettingsSyncEnvironmentIdentity), so the same id is the same home. A file without
            // one is nobody's.
            IsSameEnvironment: header.EnvironmentId.Length > 0
                && string.Equals(header.EnvironmentId, environment.Id, StringComparison.Ordinal),
            IsSameOs: string.Equals(header.Os, environment.Os, StringComparison.OrdinalIgnoreCase)
        );
        return new SettingsSyncFileImport(header, context, parts, skipped);
    }

    // Takes a file's values as the user's edits of this environment. Never throws for a document that could not be
    // taken: the result names it, and the others are taken.
    public async Task<SettingsSyncFileImportResult> ImportAsync(SettingsSyncFileImport import)
    {
        var imported = new List<string>();
        var failed = new List<string>();
        bool recorded = false;
        CultureInfo? uiCulture = null;
        await _runOnUiThread(() =>
            {
                foreach ((SettingsSyncDocument document, JsonObject part) in import.Parts)
                {
                    try
                    {
                        if (
                            ((ISettingsSyncFileDocument)document).ImportFromFile(part, import.Context)
                            is not { } changes
                        )
                        {
                            failed.Add(document.Name);
                            continue;
                        }

                        imported.Add(document.Name);
                        // In the turn of the UI thread that set the values, as an edit by hand is recorded: the apply of a
                        // cycle that is running finds them in the outbox, and leaves them as they are.
                        recorded |= RecordImported(document, changes);
                        if (
                            ReferenceEquals(document, _settings)
                            && changes.Any(change => change.Key == SettingsSyncSettingsDocument.UICultureKey)
                        )
                        {
                            uiCulture = _configuration.ViewConfig.UICulture.Value;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Could not import {Document} from a file.", document.Name);
                        failed.Add(document.Name);
                    }
                }
            })
            .ConfigureAwait(false);

        // As after an edit, so that the values go up soon.
        if (recorded)
            ScheduleDebouncedSync();

        return new SettingsSyncFileImportResult(imported, failed, uiCulture);
    }

    // Records what an import changed as OnLocalChanged records an edit, but always where an edit made outside the
    // Settings dialog goes: the dialog's scope selector, which may be set while its Account page imports, is not what
    // the file was exported with. Writes nothing when sync is off for the document.
    private bool RecordImported(SettingsSyncDocument document, IReadOnlyList<SettingsSyncLocalChange> changes) =>
        changes.Count > 0 && Record(document, state =>
        {
            HashSet<string> splitKeys = [.. state.SplitKeys];
            return [.. changes.SelectMany(change => document.ToWrites(change, SettingsSyncEditScope.Auto, splitKeys))];
        });
}

// An export: the file's content as UTF-8, and the documents that take part but could not be read now.
internal sealed record SettingsSyncFileExport(byte[] Content, IReadOnlyList<string> LeftOut);

// A file that was read and can be imported, until ImportAsync takes it.
internal sealed class SettingsSyncFileImport
{
    internal SettingsSyncFileImport(
        SettingsSyncFileHeader header,
        SettingsSyncFileImportContext context,
        IReadOnlyList<(SettingsSyncDocument Document, JsonObject Part)> parts,
        IReadOnlyList<string> skipped
    )
    {
        Header = header;
        Context = context;
        Parts = parts;
        Skipped = skipped;
    }

    public SettingsSyncFileHeader Header { get; }

    public SettingsSyncFileImportContext Context { get; }

    // The documents the import takes, by name.
    public IReadOnlyList<string> Documents => [.. Parts.Select(part => part.Document.Name)];

    // The documents in the file that this build does not import: unknown ones, and those that take no part.
    public IReadOnlyList<string> Skipped { get; }

    internal IReadOnlyList<(SettingsSyncDocument Document, JsonObject Part)> Parts { get; }
}

// What an import did: the documents it took, those it could not take now, and the UI language when the import changed
// it. The app keeps the language it started in, so the caller says that a new one needs a restart; a cycle says so
// itself (UICultureChangedBySync).
internal sealed record SettingsSyncFileImportResult(
    IReadOnlyList<string> Imported,
    IReadOnlyList<string> Failed,
    CultureInfo? UICulture
);
