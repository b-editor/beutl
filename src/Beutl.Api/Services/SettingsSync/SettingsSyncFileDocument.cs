using System.Text.Json.Nodes;

namespace Beutl.Api.Services.SettingsSync;

// A document that takes part in an export to a file and an import from one (#5196). A document that does not implement
// this is left out of the file, and an import does not touch it.
//
// The file keeps a part per document: what this environment has of it, without the cloud's slots and revisions. An
// import is the user's edit, not a sync: it sets the part's values here and tells what it changed, and the service
// records that as it records an edit made by hand.
internal interface ISettingsSyncFileDocument
{
    // What this environment has of the document, as the file keeps it. Null when it cannot be read now, which leaves
    // the document out of the file. Called on the UI thread.
    JsonObject? ExportToFile();

    // Whether a part has the form ExportToFile writes. One that has not refuses the whole file, before anything of it
    // is taken. Changes nothing, and reads nothing but the part.
    bool IsFilePart(JsonObject part);

    // Sets here what the part has, as the document's rules for a file say, and returns what an edit by hand of the same
    // values would have raised LocalChanged with. That event is not raised. What the part has in a form this build
    // cannot read is skipped. Null when the document cannot be written now, and nothing of it changed. Called on the UI
    // thread.
    IReadOnlyList<SettingsSyncLocalChange>? ImportFromFile(JsonObject part, SettingsSyncFileImportContext context);
}

// What an import knows of where the file comes from.
//
// IsSameEnvironment: the file was exported from this environment, by the id the home keeps. False when that cannot be
// told. IsSameOs: the file was exported on this environment's OS.
internal sealed record SettingsSyncFileImportContext(bool IsSameEnvironment, bool IsSameOs);
