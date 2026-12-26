using System.Text.Json;
using Refit;

namespace Beutl.Api.Clients;

// The settings sync document store (b-editor/beutl-web#357). The server keeps named JSON documents with a revision and
// never reads them; the app merges them.
internal interface ISettingsSyncClient
{
    // Read as JSON, because the shape of the list is not settled yet (SettingsSyncDocumentInfo.ParseList).
    [Get("/api/v3/settings-sync")]
    Task<JsonElement> List([Header("Authorization")] string authorization, CancellationToken cancellationToken);

    [Get("/api/v3/settings-sync/{name}")]
    Task<SettingsSyncDocumentResponse> Get(
        [Header("Authorization")] string authorization,
        string name,
        CancellationToken cancellationToken
    );

    [Put("/api/v3/settings-sync/{name}")]
    Task<SettingsSyncPutResponse> Put(
        [Header("Authorization")] string authorization,
        string name,
        [Body] SettingsSyncPutRequest request,
        CancellationToken cancellationToken
    );

    // One document (b-editor/beutl-web#360). A server from before that answers 404, as for a document that is gone.
    [Delete("/api/v3/settings-sync/{name}")]
    Task Delete([Header("Authorization")] string authorization, string name, CancellationToken cancellationToken);

    [Delete("/api/v3/settings-sync")]
    Task DeleteAll([Header("Authorization")] string authorization, CancellationToken cancellationToken);
}
