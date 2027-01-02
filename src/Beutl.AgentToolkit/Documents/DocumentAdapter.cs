using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.JsonConverters;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Documents;

public sealed class DocumentAdapter(Media.FontManager fonts)
{
    private readonly DeclarativeDocumentApplier _applier = new(fonts);

    public JsonObject Read(ICoreSerializable root)
    {
        ArgumentNullException.ThrowIfNull(root);

        JsonObject document;
        using (MediaTimeJsonConverter.WriteTimeSpanStrings())
        {
            document = CoreSerializer.SerializeToJsonObject(root, CreateOptions(root));
        }

        SchemaVersion.Stamp(document);
        return document;
    }

    public void Write(ICoreSerializable root, JsonObject document)
        => Write(root, document, readFromFiles: false);

    // readFromFiles says the document was read from the scene's own files, as a reload reads it, so that an element new
    // to the open copy keeps the file it came from.
    internal void Write(ICoreSerializable root, JsonObject document, bool readFromFiles)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(document);

        SchemaVersion.EnsureKnown(document);
        JsonObject payload = (JsonObject)document.DeepClone();
        payload.Remove(SchemaVersion.PropertyName);
        DeclarativeDocumentApplier applier = readFromFiles ? new(fonts) { KeepsIncomingElementFiles = true, ReadsPortsWhole = true } : _applier;
        applier.Apply((CoreObject)root, payload);
    }

    // Snapshot clones are detached from the live tree but keep its Uri: Scene.Children_CollectionChanged
    // dereferences the scene's own Uri while elements deserialize, so the clone must carry it from the
    // start, not get it assigned after.
    internal static CoreObject DeserializeDetached(JsonObject json, Type type, Uri? uri)
    {
        if (uri is not null)
        {
            json["Uri"] = uri.ToString();
        }

        var clone = (CoreObject)CoreSerializer.DeserializeFromJsonObject(json, type, DeclarativeDocumentApplier.CreateOptions(uri));
        clone.Uri ??= uri;
        return clone;
    }

    // A document leaves out the members Beutl does not know, which an object keeps from the file it was read
    // from: an agent edits only what Beutl knows, and applying a document keeps them (see
    // CoreSerializerOptions.KeepUnknownMembers).
    internal static CoreSerializerOptions CreateOptions(ICoreSerializable root)
    {
        return new CoreSerializerOptions
        {
            BaseUri = root is CoreObject coreObject ? coreObject.Uri : null,
            Mode = CoreSerializationMode.EmbedReferencedObjects,
            KeepUnknownMembers = false
        };
    }
}
