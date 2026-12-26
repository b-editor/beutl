using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Refit;

namespace Beutl.Api.Services.SettingsSync;

// A document as the server stores it.
internal sealed record SettingsSyncRemoteDocument(string Name, long Revision, JsonObject Content);

// A document as the server lists it, without its content.
internal sealed record SettingsSyncDocumentInfo(
    string Name,
    long Revision,
    long Size,
    DateTimeOffset? UpdatedAt,
    string? DeviceName,
    string? ClientVersion
)
{
    // The server answers { "documents": [...] }. A bare array, or the documents under another name, is read too.
    internal static IReadOnlyList<SettingsSyncDocumentInfo> ParseList(JsonElement json)
    {
        JsonElement? items = json.ValueKind == JsonValueKind.Array ? json : null;
        if (json.ValueKind == JsonValueKind.Object)
        {
            if (json.TryGetProperty("documents", out JsonElement listed) && listed.ValueKind == JsonValueKind.Array)
            {
                items = listed;
            }
            else
            {
                foreach (JsonProperty property in json.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Array)
                    {
                        items = property.Value;
                        break;
                    }
                }
            }
        }

        if (items is not { } array)
            throw new SettingsSyncException(SettingsSyncErrorKind.ServerError);

        var documents = new List<SettingsSyncDocumentInfo>();
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (
                item.ValueKind != JsonValueKind.Object
                || item.Deserialize<SettingsSyncDocumentResponse>() is not { Name: { Length: > 0 } name } document
            )
            {
                continue;
            }

            documents.Add(
                new SettingsSyncDocumentInfo(
                    name,
                    document.Revision,
                    document.Size,
                    document.UpdatedAt,
                    document.DeviceName,
                    document.ClientVersion
                )
            );
        }

        return documents;
    }
}

// The document store settings sync talks to: the server, or a fake in tests.
internal interface ISettingsSyncServer
{
    Task<IReadOnlyList<SettingsSyncDocumentInfo>> ListAsync(CancellationToken cancellationToken);

    // Null when the document does not exist.
    Task<SettingsSyncRemoteDocument?> GetAsync(string name, CancellationToken cancellationToken);

    // Writes the document only when its revision is baseRevision, or when it does not exist and baseRevision is null,
    // and returns the new revision. Anything else throws a Conflict.
    Task<long> PutAsync(string name, long? baseRevision, JsonObject content, CancellationToken cancellationToken);

    // Deletes one document. One that does not exist is not an error: it is gone either way.
    Task DeleteAsync(string name, CancellationToken cancellationToken);

    Task DeleteAllAsync(CancellationToken cancellationToken);
}

internal enum SettingsSyncErrorKind
{
    // Something unexpected failed; the log has it.
    Unknown,

    // The server could not be reached.
    Offline,

    // The server failed or refused the request.
    ServerError,

    // No account is signed in, or another one is.
    SignedOut,

    // The document changed since the revision a write was based on, also on every retry.
    Conflict,

    // The document is larger than the server takes (256 KiB).
    TooLarge,

    // The account already has as many documents as the server keeps.
    DocumentLimitReached,

    // A newer Beutl wrote the document in a format this one cannot read.
    UnsupportedSchema,
}

internal sealed class SettingsSyncException(
    SettingsSyncErrorKind kind,
    string? document = null,
    Exception? innerException = null
) : Exception($"Settings sync failed: {kind}{(document is null ? "" : $" ({document})")}.", innerException)
{
    public SettingsSyncErrorKind Kind { get; } = kind;

    // The document the request was about, if one.
    public string? Document { get; } = document;
}

// The server, through the signed-in account. Every request is bound to that account, so a request made after the user
// switched accounts fails instead of reaching the other account's documents.
internal sealed class ApiSettingsSyncServer(
    BeutlApiApplication app,
    AuthenticatedUser user,
    string deviceName,
    string clientVersion
) : ISettingsSyncServer
{
    public async Task<IReadOnlyList<SettingsSyncDocumentInfo>> ListAsync(CancellationToken cancellationToken) =>
        SettingsSyncDocumentInfo.ParseList(
            await SendAsync((auth, token) => app.SettingsSync.List(auth, token), null, cancellationToken)
                .ConfigureAwait(false)
        );

    public async Task<SettingsSyncRemoteDocument?> GetAsync(string name, CancellationToken cancellationToken)
    {
        SettingsSyncDocumentResponse? response = await SendAsync<SettingsSyncDocumentResponse?>(
                async (auth, token) =>
                {
                    try
                    {
                        return await app.SettingsSync.Get(auth, name, token).ConfigureAwait(false);
                    }
                    // Only the store's own answer means the document is gone. A 404 without it, such as from a server that
                    // has no settings sync, must not stop syncing as if the documents had been deleted.
                    catch (ApiException ex)
                        when (ex.StatusCode == HttpStatusCode.NotFound
                            && ReadErrorCode(ex.Content) == ApiErrorCode.SettingsSyncDocumentNotFound
                        )
                    {
                        return null;
                    }
                },
                name,
                cancellationToken
            )
            .ConfigureAwait(false);

        return response is null
            ? null
            : new SettingsSyncRemoteDocument(name, response.Revision, response.Content ?? []);
    }

    public async Task<long> PutAsync(
        string name,
        long? baseRevision,
        JsonObject content,
        CancellationToken cancellationToken
    )
    {
        // Caught here, so that a document over the limit is not sent only to be refused.
        if (SettingsSyncJson.ContentBytes(content) > SettingsSyncJson.MaxContentBytes)
            throw new SettingsSyncException(SettingsSyncErrorKind.TooLarge, name);

        var request = new SettingsSyncPutRequest(
            baseRevision,
            content,
            deviceName,
            clientVersion.Length > SettingsSyncJson.MaxClientVersionLength
                ? clientVersion[..SettingsSyncJson.MaxClientVersionLength]
                : clientVersion
        );
        SettingsSyncPutResponse response = await SendAsync(
                (auth, token) => app.SettingsSync.Put(auth, name, request, token),
                name,
                cancellationToken
            )
            .ConfigureAwait(false);
        return response.Revision;
    }

    public Task DeleteAsync(string name, CancellationToken cancellationToken) =>
        SendAsync(
            async (auth, token) =>
            {
                try
                {
                    await app.SettingsSync.Delete(auth, name, token).ConfigureAwait(false);
                }
                // Any 404: the document is gone already, or the server is from before it could delete one document
                // (b-editor/beutl-web#360) and has no such route. Neither leaves anything to do here.
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }

                return true;
            },
            name,
            cancellationToken
        );

    public Task DeleteAllAsync(CancellationToken cancellationToken) =>
        SendAsync(
            async (auth, token) =>
            {
                await app.SettingsSync.DeleteAll(auth, token).ConfigureAwait(false);
                return true;
            },
            null,
            cancellationToken
        );

    private async Task<T> SendAsync<T>(
        Func<string, CancellationToken, Task<T>> send,
        string? document,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return (await app.SendAuthenticatedAsync(send, cancellationToken, user).ConfigureAwait(false)).Value;
        }
        catch (AuthenticationRequiredException ex)
        {
            throw new SettingsSyncException(SettingsSyncErrorKind.SignedOut, document, ex);
        }
        catch (ApiException ex)
        {
            throw new SettingsSyncException(Classify(ex.StatusCode, ReadErrorCode(ex.Content)), document, ex);
        }
        catch (ApiRequestException ex)
            when (ex.InnerException is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (ApiRequestException ex) when (ex.InnerException is HttpRequestException or OperationCanceledException)
        {
            throw new SettingsSyncException(SettingsSyncErrorKind.Offline, document, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new SettingsSyncException(SettingsSyncErrorKind.Offline, document, ex);
        }
        // HttpClient reports its timeout as a cancellation the caller did not ask for.
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && !app.IsDisposed)
        {
            throw new SettingsSyncException(SettingsSyncErrorKind.Offline, document, ex);
        }
        catch (JsonException ex)
        {
            throw new SettingsSyncException(SettingsSyncErrorKind.ServerError, document, ex);
        }
    }

    // Every 413 means the document is too large: a body over the request limit is refused with fileIsTooLarge before the
    // route runs. The two 409s differ only in their error code.
    internal static SettingsSyncErrorKind Classify(HttpStatusCode status, ApiErrorCode code) =>
        status switch
        {
            HttpStatusCode.RequestEntityTooLarge => SettingsSyncErrorKind.TooLarge,
            HttpStatusCode.Unauthorized => SettingsSyncErrorKind.SignedOut,
            HttpStatusCode.Conflict when code == ApiErrorCode.SettingsSyncDocumentLimitReached =>
                SettingsSyncErrorKind.DocumentLimitReached,
            HttpStatusCode.Conflict => SettingsSyncErrorKind.Conflict,
            _ => SettingsSyncErrorKind.ServerError,
        };

    internal static ApiErrorCode ReadErrorCode(string? content)
    {
        if (string.IsNullOrEmpty(content))
            return ApiErrorCode.Unknown;

        try
        {
            return JsonSerializer.Deserialize<ErrorEnvelope>(content)?.ErrorCode ?? ApiErrorCode.Unknown;
        }
        catch (JsonException)
        {
            return ApiErrorCode.Unknown;
        }
    }

    private sealed class ErrorEnvelope
    {
        [JsonPropertyName("error_code")]
        [JsonConverter(typeof(ApiErrorCodeConverter))]
        public ApiErrorCode ErrorCode { get; init; }
    }
}
