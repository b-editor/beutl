using System.Text;
using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;

namespace Beutl.UnitTests.Api.SettingsSync;

// The document store of b-editor/beutl-web#357 in memory, with its compare-and-set: a write succeeds only when its base
// revision is the stored one, and null only when the document does not exist. Content is kept as text, as the server
// keeps it, so no node is shared between a test and a client. A new document starts at a random revision, as on the
// server, so a client that takes a new document for revision 1 fails here.
internal sealed class FakeSettingsSyncServer
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Account, string Name), (long Revision, string Content)> _documents = [];
    private readonly List<string> _requests = [];
    private readonly Random _random = new(5086);

    public int MaxDocuments { get; set; } = 16;

    public int MaxContentBytes { get; set; } = 256 * 1024;

    // Runs before a write is checked, with the account and the document, such as to make a competing write.
    public Func<string, string, Task>? BeforePut { get; set; }

    // Every request fails as if the server could not be reached.
    public bool Offline { get; set; }

    public IReadOnlyList<string> Requests
    {
        get
        {
            lock (_gate)
                return [.. _requests];
        }
    }

    public int PutCount => Requests.Count(request => request.StartsWith("PUT ", StringComparison.Ordinal));

    public ISettingsSyncServer For(string account) => new Client(this, account);

    public JsonObject? Read(string account, string name)
    {
        lock (_gate)
        {
            return _documents.TryGetValue((account, name), out var document)
                ? JsonNode.Parse(document.Content)!.AsObject()
                : null;
        }
    }

    public long? RevisionOf(string account, string name)
    {
        lock (_gate)
            return _documents.TryGetValue((account, name), out var document) ? document.Revision : null;
    }

    // Writes as another environment would, bumping the revision.
    public void Write(string account, string name, JsonObject content)
    {
        lock (_gate)
        {
            long revision = _documents.TryGetValue((account, name), out var document) ? document.Revision + 1 : NewRevision();
            _documents[(account, name)] = (revision, content.ToJsonString());
        }
    }

    // Callers hold the gate.
    private long NewRevision() => _random.NextInt64(2, (1L << 30) + 1);

    public void Update(string account, string name, Action<JsonObject> change)
    {
        JsonObject content = Read(account, name) ?? throw new InvalidOperationException($"{name} does not exist.");
        change(content);
        Write(account, name, content);
    }

    // The server has no request that deletes one document; this is one going missing all the same.
    public void Delete(string account, string name)
    {
        lock (_gate)
            _documents.Remove((account, name));
    }

    public void DeleteAll(string account)
    {
        lock (_gate)
        {
            foreach (var key in _documents.Keys.Where(key => key.Account == account).ToArray())
                _documents.Remove(key);
        }
    }

    private void Log(string request)
    {
        lock (_gate)
            _requests.Add(request);
    }

    private sealed class Client(FakeSettingsSyncServer server, string account) : ISettingsSyncServer
    {
        public Task<IReadOnlyList<SettingsSyncDocumentInfo>> ListAsync(CancellationToken cancellationToken)
        {
            Check("LIST", null);
            lock (server._gate)
            {
                return Task.FromResult<IReadOnlyList<SettingsSyncDocumentInfo>>(
                [
                    .. server._documents.Where(pair => pair.Key.Account == account).Select(pair =>
                        new SettingsSyncDocumentInfo(
                            pair.Key.Name, pair.Value.Revision, Encoding.UTF8.GetByteCount(pair.Value.Content),
                            DateTimeOffset.UnixEpoch, "Fake", "1.0.0"))
                ]);
            }
        }

        public Task<SettingsSyncRemoteDocument?> GetAsync(string name, CancellationToken cancellationToken)
        {
            Check($"GET {name}", name);
            lock (server._gate)
            {
                return Task.FromResult(server._documents.TryGetValue((account, name), out var document)
                    ? new SettingsSyncRemoteDocument(name, document.Revision, JsonNode.Parse(document.Content)!.AsObject())
                    : null);
            }
        }

        public async Task<long> PutAsync(
            string name, long? baseRevision, JsonObject content, CancellationToken cancellationToken)
        {
            Check($"PUT {name}", name);
            if (server.BeforePut is { } beforePut)
                await beforePut(account, name);

            string text = content.ToJsonString();
            lock (server._gate)
            {
                bool exists = server._documents.TryGetValue((account, name), out var current);
                if (baseRevision is null ? exists : !exists || current.Revision != baseRevision)
                    throw new SettingsSyncException(SettingsSyncErrorKind.Conflict, name);

                if (Encoding.UTF8.GetByteCount(text) > server.MaxContentBytes)
                    throw new SettingsSyncException(SettingsSyncErrorKind.TooLarge, name);

                if (!exists && server._documents.Keys.Count(key => key.Account == account) >= server.MaxDocuments)
                    throw new SettingsSyncException(SettingsSyncErrorKind.DocumentLimitReached, name);

                long revision = exists ? current.Revision + 1 : server.NewRevision();
                server._documents[(account, name)] = (revision, text);
                return revision;
            }
        }

        public Task DeleteAllAsync(CancellationToken cancellationToken)
        {
            Check("DELETE", null);
            server.DeleteAll(account);
            return Task.CompletedTask;
        }

        private void Check(string request, string? document)
        {
            server.Log(request);
            if (server.Offline)
                throw new SettingsSyncException(SettingsSyncErrorKind.Offline, document);
        }
    }
}
