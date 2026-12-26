using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

// The cycle's side of a composite document (#5193): a document that keeps parts beside its own and syncs itself.
internal sealed partial class SettingsSyncService
{
    // A part is reached by its name alone, so a prefix that another document's name starts with would let a composite
    // document reach that document.
    private static void CheckPartPrefixes(IReadOnlyList<SettingsSyncDocument> documents)
    {
        SettingsSyncCompositeDocument[] composites = [.. documents.OfType<SettingsSyncCompositeDocument>()];
        string[] names =
        [
            SettingsSyncEnvironmentsDocument.DocumentName,
            .. documents.Select(document => document.Name),
        ];
        foreach (SettingsSyncCompositeDocument composite in composites)
        {
            string prefix = composite.PartPrefix;
            if (
                prefix.Length == 0
                || names.Any(name => name.StartsWith(prefix, StringComparison.Ordinal))
                || composites.Any(other =>
                    !ReferenceEquals(other, composite) && other.PartPrefix.StartsWith(prefix, StringComparison.Ordinal)
                )
            )
            {
                throw new ArgumentException(
                    $"{composite.Name} cannot keep its parts under \"{prefix}\".",
                    nameof(documents)
                );
            }
        }
    }

    // A composite document records nothing in the outbox, so a light cycle asks it whether what is here changed.
    private bool HasUnrecordedChanges(SettingsSyncDocument document)
    {
        if (document is not SettingsSyncCompositeDocument composite)
            return false;

        try
        {
            return composite.HasLocalChanges();
        }
        catch (Exception ex)
        {
            // Its sync says what is wrong.
            _logger.LogWarning(ex, "Could not tell whether {Document} changed here.", document.Name);
            return true;
        }
    }

    private async Task SyncCompositeAsync(
        SettingsSyncAccount account,
        SettingsSyncCompositeDocument document,
        SettingsSyncMergeContext context,
        CancellationToken cancellationToken
    )
    {
        var session = new CompositeSession(this, account, document, context);
        SettingsSyncCompositeResult result = await document.SyncAsync(session, cancellationToken).ConfigureAwait(false);
        if (result.Applied)
            MarkApplied(account, document.Name, result.Revision);
        else
            ForgetAppliedRevisions(document.Name);
    }

    // What is here may have changed without the outbox knowing. A light cycle starts as after an edit, and asks the
    // document; nothing is forgotten, because the document's own answer is what keeps the cycle from leaving it alone.
    private void OnLocalChangeSuspected(SettingsSyncCompositeDocument document)
    {
        try
        {
            if (_store.Locked(() => IsRecording(_store.ReadState(), document.Name)))
                ScheduleDebouncedSync();
        }
        catch (Exception ex)
        {
            // Raised from a file watcher or the like, so nothing may escape.
            _logger.LogError(ex, "Could not start a settings sync cycle for a change of {Document}.", document.Name);
        }
    }

    // The parts of the first enabled composite document that stayed here at its last sync, if any did.
    private SettingsSyncPartsLeftLocal? PartsLeftLocal(SettingsSyncStateFile state)
    {
        foreach (SettingsSyncCompositeDocument document in _documents.OfType<SettingsSyncCompositeDocument>())
        {
            if (
                IsDocumentEnabled(state, document.Name)
                && state.Documents[document.Name] is { } documentState
                && (documentState.PartsTooLarge > 0 || documentState.PartsOverLimit > 0)
            )
            {
                return new SettingsSyncPartsLeftLocal(
                    document.Name,
                    documentState.PartsTooLarge,
                    documentState.PartsOverLimit
                );
            }
        }

        return null;
    }

    private sealed class CompositeSession(
        SettingsSyncService service,
        SettingsSyncAccount account,
        SettingsSyncCompositeDocument document,
        SettingsSyncMergeContext context
    ) : SettingsSyncCompositeSession
    {
        public override SettingsSyncEnableChoice? EnableChoice => context.EnableChoice;

        public override async Task<SettingsSyncRemoteDocument?> ReadAsync(CancellationToken cancellationToken)
        {
            SettingsSyncRemoteDocument? remote = await account
                .Server.GetAsync(document.Name, cancellationToken)
                .ConfigureAwait(false);
            // Gone in a regular cycle: deleted from another environment, as for every other document.
            if (remote is null && !context.IsEnabling)
                throw new SettingsSyncStoppedException(SettingsSyncStopReason.CloudDataDeleted);

            if (remote is not null && !SettingsSyncDocument.IsSupported(remote.Content))
                throw new SettingsSyncException(SettingsSyncErrorKind.UnsupportedSchema, document.Name);

            EnsureCurrent();
            return remote;
        }

        public override Task<long> WriteAsync(
            long? baseRevision,
            JsonObject content,
            CancellationToken cancellationToken
        ) => account.Server.PutAsync(document.Name, baseRevision, content, cancellationToken);

        public override Task<SettingsSyncRemoteDocument?> ReadPartAsync(
            string name,
            CancellationToken cancellationToken
        ) => account.Server.GetAsync(Part(name), cancellationToken);

        public override Task<long> WritePartAsync(
            string name,
            long? baseRevision,
            JsonObject content,
            CancellationToken cancellationToken
        ) => account.Server.PutAsync(Part(name), baseRevision, content, cancellationToken);

        public override Task DeletePartAsync(string name, CancellationToken cancellationToken) =>
            account.Server.DeleteAsync(Part(name), cancellationToken);

        public override JsonObject? ReadSynced() =>
            service._store.Locked(() => service._store.ReadDocument(document.Name))?.Content;

        public override void WriteSynced(long revision, JsonObject content, int partsTooLarge, int partsOverLimit) =>
            service._store.Locked(() =>
            {
                // Under the lock, as a commit of any other document: another account signing in turns sync off under
                // it too, so nothing is written once that has begun.
                EnsureCurrent();
                service._store.WriteDocument(document.Name, revision, content);
                SettingsSyncStateFile state = service._store.ReadState();
                SettingsSyncDocumentState documentState = DocumentState(state, document.Name);
                documentState.Revision = revision;
                documentState.PartsTooLarge = partsTooLarge;
                documentState.PartsOverLimit = partsOverLimit;
                service._store.WriteState(state);
            });

        public override void EnsureCurrent() => service.EnsureStillSignedIn(account, document.Name);

        // Only a name under the document's prefix is a part of it.
        private string Part(string name) =>
            name.Length > document.PartPrefix.Length && name.StartsWith(document.PartPrefix, StringComparison.Ordinal)
                ? name
                : throw new ArgumentException($"{name} is no part of {document.Name}.", nameof(name));
    }
}
