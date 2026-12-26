using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Beutl.Api;
using Beutl.Api.Objects;
using Beutl.RemoteControl;
using Beutl.Utilities;

namespace Beutl.Services;

// A file the desktop offers a phone for download, such as a finished export (#49).
internal sealed record RemoteFileOffer(string Path, string Name, string MediaType);

internal interface IRemoteFileOfferSource
{
    Task<RemoteFileOffer?> FindDownloadAsync(string offerId, CancellationToken cancellationToken);

    Task<RemoteFileOffer?> FindDownloadAsync(
        string offerId,
        AuthenticatedUser? expectedUser,
        CancellationToken cancellationToken
    ) => FindDownloadAsync(offerId, cancellationToken);

    void ReleaseDownload(string offerId) { }
}

// Received files a phone can refer to by the ID from files/uploadFinish (#48).
internal interface IRemoteReceivedFiles
{
    bool TryGetReceived(string fileId, out RemoteFileReceived file);

    bool TryGetReceived(string fileId, string accountId, out RemoteFileReceived file) =>
        TryGetReceived(fileId, out file);
}

// Transfers files for phones (#5562): bounded chunks over a direct session transport, or encrypted temporary storage
// on Beutl Web when the session runs on the relay.
internal sealed class RemoteFiles : IDisposable, IRemoteReceivedFiles
{
    private const int ChunkSize = 64 * 1024;

    // Keeps direct chunks and relay byte buffers bounded; a phone can still send photos and short videos.
    private const long MaxFileSize = 64L * 1024 * 1024;

    // Direct downloads stream over the session, so a finished video larger than the relay cap can still be sent.
    private const long MaxDirectDownloadFileSize = 4L * 1024 * 1024 * 1024;
    private const long MaxReceivedBytes = 512L * 1024 * 1024;
    private const int MaxReceivedFolders = 256;
    private static readonly TimeSpan StaleUploadAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan IdleTransferTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DownloadIdleTimeout = TimeSpan.FromHours(1);
    private const int MaxPendingTransfers = 16;
    private const int MaxPendingTransfersPerSession = 8;
    private const long MaxPendingUploadBytes = 256L * 1024 * 1024;
    private readonly BeutlApiApplication _api;
    private readonly string _directory;
    private readonly IRemoteFileOfferSource? _offers;
    private readonly Func<RemoteSession, AuthenticatedUser?> _approvedUserOf;
    private readonly object _gate = new();
    private readonly object _deletesGate = new();
    private readonly SemaphoreSlim _finishGate = new(1, 1);
    private readonly Dictionary<string, Transfer> _transfers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (RemoteFileReceived File, string Account)> _received = new(
        StringComparer.Ordinal
    );
    private readonly Queue<string> _receivedOrder = new();
    private readonly Dictionary<string, AuthenticatedUser?> _pendingDeletes = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cleanupStop = new();
    private readonly SemaphoreSlim _deleteWake = new(0, int.MaxValue);
    private readonly HashSet<RemoteSession> _tracked = [];
    private Task _deleteTask = Task.CompletedTask;
    private bool _deletesRunning;
    private bool _disposed;

    public RemoteFiles(
        BeutlApiApplication api,
        string directory,
        IRemoteFileOfferSource? offers,
        Func<RemoteSession, AuthenticatedUser?>? approvedUserOf = null
    )
    {
        _api = api;
        _directory = directory;
        _offers = offers;
        _approvedUserOf = approvedUserOf ?? (_ => api.AuthenticatedUser.Value);
        DeleteStaleUploads();
    }

    private void DeleteStaleUploads()
    {
        if (!Directory.Exists(_directory))
            return;
        try
        {
            DateTime cutoff = DateTime.UtcNow - StaleUploadAge;
            foreach (string path in Directory.EnumerateFiles(_directory, ".upload-*"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(path) >= cutoff)
                        continue;
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A stale temporary upload is retried on the next startup.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Startup cleanup is best effort.
        }
    }

    public void Register(RemoteMethods methods)
    {
        const string capability = RemoteFileMethods.Capability;
        methods.Add<RemoteFileUploadParams, RemoteFileTransfer>(
            capability,
            RemoteFileMethods.UploadBegin,
            (session, parameters, cancellationToken) =>
                BeginUploadAsync(session, parameters, _approvedUserOf(session), cancellationToken)
        );
        methods.Add<RemoteFileChunkParams, object?>(
            capability,
            RemoteFileMethods.UploadChunk,
            (session, parameters, _token) =>
            {
                _ = _approvedUserOf(session);
                UploadChunk(session, parameters);
                return Task.FromResult<object?>(null);
            }
        );
        methods.Add<RemoteFileFinishParams, RemoteFileReceived>(
            capability,
            RemoteFileMethods.UploadFinish,
            (session, parameters, cancellationToken) =>
                FinishUploadAsync(session, parameters, _approvedUserOf(session), cancellationToken)
        );
        methods.Add<RemoteFileDownloadParams, RemoteFileTransfer>(
            capability,
            RemoteFileMethods.DownloadBegin,
            (session, parameters, cancellationToken) =>
                BeginDownloadAsync(session, parameters, _approvedUserOf(session), cancellationToken)
        );
        methods.Add<RemoteFileDownloadChunkParams, RemoteFileDownloadChunk>(
            capability,
            RemoteFileMethods.DownloadChunk,
            (session, parameters, _token) =>
            {
                _ = _approvedUserOf(session);
                return Task.FromResult(DownloadChunk(session, parameters));
            }
        );
        methods.Add<RemoteFileFinishParams, object?>(
            capability,
            RemoteFileMethods.DownloadFinish,
            (session, parameters, cancellationToken) =>
                FinishDownloadAsync(session, parameters, _approvedUserOf(session), cancellationToken)
        );
    }

    private async Task<RemoteFileTransfer> BeginUploadAsync(
        RemoteSession session,
        RemoteFileUploadParams parameters,
        AuthenticatedUser? expectedUser,
        CancellationToken cancellationToken
    )
    {
        PruneIdleTransfers();
        ValidateFile(parameters.Name, parameters.MediaType, parameters.Size);
        bool direct = session.IsDirect;
        if (!direct)
            EnsureSignedIn(expectedUser);
        string id = NewTransferId();
        var transfer = new Transfer
        {
            Id = id,
            Session = session,
            Mode = direct ? RemoteFileTransferMode.Direct : RemoteFileTransferMode.Relay,
            IsUpload = true,
            Name = SafeFileName(parameters.Name),
            MediaType = parameters.MediaType,
            Size = parameters.Size,
            User = expectedUser,
            LastActivity = DateTimeOffset.UtcNow,
            TempPath = direct ? Path.Combine(_directory, $".upload-{id}") : null,
        };
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long pendingUploadBytes = _transfers.Values.Where(item => item.IsUpload).Sum(item => item.Size);
            if (
                _transfers.Count >= MaxPendingTransfers
                || _transfers.Values.Count(item => ReferenceEquals(item.Session, session))
                    >= MaxPendingTransfersPerSession
                || pendingUploadBytes + parameters.Size > MaxPendingUploadBytes
            )
                throw new RemoteRpcException(
                    RemoteErrorCodes.InvalidParams,
                    "Too many file transfers are open. Finish or cancel one before starting another."
                );
            _transfers.Add(id, transfer);
        }
        try
        {
            if (direct)
            {
                Directory.CreateDirectory(_directory);
                await File.WriteAllBytesAsync(transfer.TempPath!, [], cancellationToken).ConfigureAwait(false);
            }
            else
            {
                transfer.Key = RandomNumberGenerator.GetBytes(32);
                transfer.Url = FileUrl(id);
            }
        }
        catch
        {
            lock (_gate)
                _transfers.Remove(id);
            DeleteTemp(transfer.TempPath);
            if (transfer.Url is not null)
                QueueWebDelete(transfer.Url, transfer.User);
            throw;
        }
        bool retained;
        lock (_gate)
        {
            retained = _transfers.ContainsKey(id) && !session.IsClosed;
            if (!retained)
                _transfers.Remove(id);
        }
        if (!retained)
        {
            DeleteTemp(transfer.TempPath);
            if (transfer.Url is not null)
                QueueWebDelete(transfer.Url, transfer.User);
            throw new RemoteSessionClosedException("The session ended.");
        }
        TrackSession(session);
        return Describe(transfer);
    }

    private void UploadChunk(RemoteSession session, RemoteFileChunkParams parameters)
    {
        byte[] data;
        try
        {
            data = Convert.FromBase64String(parameters.Data);
        }
        catch (FormatException)
        {
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk data is not base64.");
        }
        if (data.Length > ChunkSize)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk is too large.");
        Transfer transfer = GetTransfer(session, parameters.TransferId, isUpload: true);
        if (transfer.Mode != RemoteFileTransferMode.Direct)
            throw new RemoteRpcException(
                RemoteErrorCodes.InvalidParams,
                "This transfer uses Beutl Web storage, not chunks."
            );
        lock (_gate)
        {
            if (parameters.Offset != transfer.Written || transfer.Written + data.Length > transfer.Size)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk offset or size is not valid.");
            using var stream = new FileStream(transfer.TempPath!, FileMode.Open, FileAccess.Write, FileShare.None);
            stream.Seek(parameters.Offset, SeekOrigin.Begin);
            stream.Write(data);
            transfer.Written += data.Length;
            transfer.LastActivity = DateTimeOffset.UtcNow;
        }
    }

    private async Task<RemoteFileReceived> FinishUploadAsync(
        RemoteSession session,
        RemoteFileFinishParams parameters,
        AuthenticatedUser? expectedUser,
        CancellationToken cancellationToken
    )
    {
        ValidateSha256(parameters.Sha256);
        RequireApproved(expectedUser);
        await _finishGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await FinishUploadCoreAsync(session, parameters, expectedUser, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _finishGate.Release();
        }
    }

    private async Task<RemoteFileReceived> FinishUploadCoreAsync(
        RemoteSession session,
        RemoteFileFinishParams parameters,
        AuthenticatedUser? expectedUser,
        CancellationToken cancellationToken
    )
    {
        Transfer transfer = GetTransfer(session, parameters.TransferId, isUpload: true);
        lock (_gate)
        {
            if (transfer.Finishing)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file transfer is already finishing.");
            transfer.Finishing = true;
        }
        try
        {
            byte[] bytes;
            if (transfer.Mode == RemoteFileTransferMode.Direct)
            {
                transfer = RemoveTransfer(session, parameters.TransferId, isUpload: true);
                bytes = await File.ReadAllBytesAsync(transfer.TempPath!, cancellationToken).ConfigureAwait(false);
                File.Delete(transfer.TempPath!);
            }
            else
            {
                // On a failed GET keep the transfer so the phone can retry uploadFinish; the object stays in the
                // session's cleanup lifecycle if the phone gives up instead.
                byte[] encrypted = await GetWebFileAsync(
                        transfer.Url!,
                        transfer.User,
                        MaxFileSize + 28,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                transfer = RemoveTransfer(session, parameters.TransferId, isUpload: true);
                // The receiver owns the object once it has the bytes; retry deletion even if validation below fails.
                QueueWebDelete(transfer.Url!, transfer.User);
                bytes = Decrypt(encrypted, transfer.Key!);
            }
            if (bytes.LongLength != transfer.Size)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file's size does not match.");
            string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(sha256, parameters.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file's SHA-256 does not match.");
            cancellationToken.ThrowIfCancellationRequested();
            RequireApproved(expectedUser);
            string? path = SaveReceived(transfer, bytes);
            var received = new RemoteFileReceived(
                transfer.Id,
                transfer.Id,
                transfer.Name,
                transfer.MediaType,
                transfer.Size,
                sha256,
                path
            );
            lock (_gate)
            {
                _received[received.Id] = (received, expectedUser?.Profile.Id ?? string.Empty);
                _receivedOrder.Enqueue(received.Id);
                while (_receivedOrder.Count > 256)
                {
                    string oldest = _receivedOrder.Dequeue();
                    _received.Remove(oldest);
                }
            }
            return received;
        }
        catch
        {
            DeleteTemp(transfer.TempPath);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (
                    _transfers.TryGetValue(parameters.TransferId, out Transfer? current)
                    && ReferenceEquals(current, transfer)
                )
                    transfer.Finishing = false;
            }
        }
    }

    private async Task<RemoteFileTransfer> BeginDownloadAsync(
        RemoteSession session,
        RemoteFileDownloadParams parameters,
        AuthenticatedUser? expectedUser,
        CancellationToken cancellationToken
    )
    {
        PruneIdleTransfers();
        if (_offers is null)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The desktop has no files to download.");
        RemoteFileOffer offer = await _offers
            .FindDownloadAsync(parameters.OfferId, expectedUser, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file is not offered any more.");
        return await StartDownloadAsync(session, parameters, offer, parameters.OfferId, expectedUser, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<RemoteFileTransfer> StartDownloadAsync(
        RemoteSession session,
        RemoteFileDownloadParams parameters,
        RemoteFileOffer offer,
        string offerId,
        AuthenticatedUser? expectedUser,
        CancellationToken cancellationToken
    )
    {
        Transfer? transfer = null;
        try
        {
            var info = new FileInfo(offer.Path);
            if (!info.Exists)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file is missing.");
            string name = SafeFileName(string.IsNullOrWhiteSpace(offer.Name) ? info.Name : offer.Name);
            bool direct = session.IsDirect;
            ValidateFile(name, offer.MediaType, info.Length, direct ? MaxDirectDownloadFileSize : MaxFileSize);
            string id = NewTransferId();
            transfer = new Transfer
            {
                Id = id,
                Session = session,
                Mode = direct ? RemoteFileTransferMode.Direct : RemoteFileTransferMode.Relay,
                IsUpload = false,
                Name = name,
                MediaType = offer.MediaType,
                Size = info.Length,
                SourcePath = offer.Path,
                OfferId = offerId,
                User = expectedUser,
                LastActivity = DateTimeOffset.UtcNow,
            };
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (
                    _transfers.Count >= MaxPendingTransfers
                    || _transfers.Values.Count(item => ReferenceEquals(item.Session, session))
                        >= MaxPendingTransfersPerSession
                )
                    throw new RemoteRpcException(
                        RemoteErrorCodes.InvalidParams,
                        "Too many file transfers are open. Finish or cancel one before starting another."
                    );
                _transfers.Add(id, transfer);
            }
            try
            {
                if (!direct)
                {
                    EnsureSignedIn(expectedUser);
                    transfer.Key = RandomNumberGenerator.GetBytes(32);
                    transfer.Url = FileUrl(id);
                    byte[] bytes = await File.ReadAllBytesAsync(offer.Path, cancellationToken).ConfigureAwait(false);
                    await PutWebFileAsync(transfer.Url, transfer.User, Encrypt(bytes, transfer.Key), cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch
            {
                lock (_gate)
                    _transfers.Remove(id);
                if (transfer.Url is not null)
                    QueueWebDelete(transfer.Url, transfer.User);
                throw;
            }
            bool retained;
            lock (_gate)
            {
                retained = _transfers.ContainsKey(id) && !session.IsClosed;
                if (!retained)
                    _transfers.Remove(id);
            }
            if (!retained)
            {
                if (transfer.Url is not null)
                    QueueWebDelete(transfer.Url, transfer.User);
                throw new RemoteSessionClosedException("The session ended.");
            }
            TrackSession(session);
            return Describe(transfer);
        }
        catch
        {
            if (transfer is not null)
                ReleaseOffer(transfer);
            else
                _offers.ReleaseDownload(offerId);
            throw;
        }
    }

    private RemoteFileDownloadChunk DownloadChunk(RemoteSession session, RemoteFileDownloadChunkParams parameters)
    {
        if (parameters.Offset < 0 || parameters.Length <= 0 || parameters.Length > ChunkSize)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk offset or length is not valid.");
        Transfer transfer = GetTransfer(session, parameters.TransferId, isUpload: false);
        if (transfer.Mode != RemoteFileTransferMode.Direct)
            throw new RemoteRpcException(
                RemoteErrorCodes.InvalidParams,
                "This transfer uses Beutl Web storage, not chunks."
            );
        lock (_gate)
        {
            if (parameters.Offset != transfer.Written)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk offset is not valid.");
            if (transfer.Written >= transfer.Size)
                return new RemoteFileDownloadChunk(string.Empty, true);
            int count = (int)Math.Min(Math.Min(parameters.Length, ChunkSize), transfer.Size - transfer.Written);
            byte[] buffer = new byte[count];
            using (
                var stream = new FileStream(transfer.SourcePath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
            )
            {
                stream.Seek(parameters.Offset, SeekOrigin.Begin);
                if (stream.Read(buffer) != count)
                    throw new RemoteRpcException(
                        RemoteErrorCodes.InternalError,
                        "The file changed during the transfer."
                    );
            }
            transfer.Written += count;
            transfer.LastActivity = DateTimeOffset.UtcNow;
            return new RemoteFileDownloadChunk(Convert.ToBase64String(buffer), transfer.Written >= transfer.Size);
        }
    }

    private async Task<object?> FinishDownloadAsync(
        RemoteSession session,
        RemoteFileFinishParams parameters,
        AuthenticatedUser? expectedUser,
        CancellationToken cancellationToken
    )
    {
        RequireApproved(expectedUser);
        Transfer transfer = RemoveTransfer(session, parameters.TransferId, isUpload: false);
        if (transfer.Mode == RemoteFileTransferMode.Direct && transfer.Written < transfer.Size)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The transfer has not finished.");
        if (transfer.Url is not null)
            QueueWebDelete(transfer.Url, transfer.User);
        return null;
    }

    private RemoteFileTransfer Describe(Transfer transfer) =>
        new(
            transfer.Id,
            transfer.Mode,
            transfer.Key is null ? null : Convert.ToBase64String(transfer.Key),
            transfer.Url,
            ChunkSize,
            transfer.IsUpload ? null : transfer.Name,
            transfer.IsUpload ? null : transfer.MediaType,
            transfer.IsUpload ? 0 : transfer.Size
        );

    private Transfer GetTransfer(RemoteSession session, string id, bool isUpload)
    {
        lock (_gate)
        {
            if (
                !_transfers.TryGetValue(id, out Transfer? transfer)
                || !ReferenceEquals(transfer.Session, session)
                || transfer.IsUpload != isUpload
            )
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file transfer is not available.");
            return transfer;
        }
    }

    private Transfer RemoveTransfer(RemoteSession session, string id, bool isUpload)
    {
        Transfer transfer;
        lock (_gate)
        {
            if (
                !_transfers.TryGetValue(id, out transfer!)
                || !ReferenceEquals(transfer.Session, session)
                || transfer.IsUpload != isUpload
            )
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file transfer is not available.");
            _transfers.Remove(id);
        }
        ReleaseOffer(transfer);
        return transfer;
    }

    private void ReleaseOffer(Transfer transfer)
    {
        if (transfer.OfferId is { } offerId && Interlocked.Exchange(ref transfer.OfferReleased, 1) == 0)
            _offers?.ReleaseDownload(offerId);
    }

    private void TrackSession(RemoteSession session)
    {
        lock (_gate)
        {
            if (!_tracked.Add(session))
                return;
        }
        session.Closed += (_, _) => CleanupSession(session);
        if (session.IsClosed)
            CleanupSession(session);
    }

    private void CleanupSession(RemoteSession session)
    {
        Transfer[] removed;
        lock (_gate)
        {
            removed = [.. _transfers.Values.Where(transfer => ReferenceEquals(transfer.Session, session))];
            foreach (Transfer transfer in removed)
                _transfers.Remove(transfer.Id);
            _tracked.Remove(session);
        }
        foreach (Transfer transfer in removed)
        {
            DeleteTemp(transfer.TempPath);
            if (transfer.Url is { } url)
                QueueWebDelete(url, transfer.User);
            ReleaseOffer(transfer);
        }
    }

    private void EnsureSignedIn(AuthenticatedUser? expectedUser)
    {
        if (expectedUser is null)
            throw new RemoteRpcException(
                RemoteErrorCodes.InvalidParams,
                "Sign in to Beutl on the desktop to transfer files through Beutl Web."
            );
        RequireApproved(expectedUser);
    }

    private void RequireApproved(AuthenticatedUser? expectedUser)
    {
        if (!ReferenceEquals(expectedUser, _api.AuthenticatedUser.Value))
            throw new RemoteRpcException(
                RemoteErrorCodes.InvalidParams,
                "The desktop account changed. Reconnect to this desktop."
            );
    }

    private string FileUrl(string id) => $"{BeutlApiApplication.BaseUrl.TrimEnd('/')}/api/v3/remote/files/{id}";

    private async Task<byte[]> GetWebFileAsync(
        string url,
        AuthenticatedUser? expectedUser,
        long maxBytes,
        CancellationToken cancellationToken
    )
    {
        EnsureSignedIn(expectedUser);
        var result = await _api.SendAuthenticatedAsync(
                async (authorization, token) =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
                    using HttpResponseMessage response = await _api
                        .HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                        .ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        throw new RemoteRpcException(
                            RemoteErrorCodes.InvalidParams,
                            $"The temporary file is not available on Beutl Web ({response.StatusCode})."
                        );
                    if (response.Content.Headers.ContentLength is { } length && length > maxBytes)
                        throw new RemoteRpcException(
                            RemoteErrorCodes.InvalidParams,
                            "The temporary file is larger than the transfer allows."
                        );
                    await using Stream stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    using var buffer = new MemoryStream();
                    byte[] chunk = new byte[81920];
                    int read;
                    while ((read = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
                    {
                        if (buffer.Length + read > maxBytes)
                            throw new RemoteRpcException(
                                RemoteErrorCodes.InvalidParams,
                                "The temporary file is larger than the transfer allows."
                            );
                        buffer.Write(chunk, 0, read);
                    }
                    return buffer.ToArray();
                },
                cancellationToken,
                expectedUser
            )
            .ConfigureAwait(false);
        return result.Value;
    }

    private async Task PutWebFileAsync(
        string url,
        AuthenticatedUser? expectedUser,
        byte[] bytes,
        CancellationToken cancellationToken
    )
    {
        EnsureSignedIn(expectedUser);
        await _api.SendAuthenticatedAsync(
                async (authorization, token) =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Put, url)
                    {
                        Content = new ByteArrayContent(bytes),
                    };
                    request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
                    using HttpResponseMessage response = await _api
                        .HttpClient.SendAsync(request, token)
                        .ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        throw new RemoteRpcException(
                            RemoteErrorCodes.InternalError,
                            $"Beutl Web could not store the temporary file ({response.StatusCode})."
                        );
                    return true;
                },
                cancellationToken,
                expectedUser
            )
            .ConfigureAwait(false);
    }

    private async Task<bool> DeleteWebFileAsync(string url, AuthenticatedUser? expectedUser)
    {
        try
        {
            EnsureSignedIn(expectedUser);
            var result = await _api.SendAuthenticatedAsync(
                    async (authorization, token) =>
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Delete, url);
                        request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
                        using HttpResponseMessage response = await _api
                            .HttpClient.SendAsync(request, token)
                            .ConfigureAwait(false);
                        return response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound;
                    },
                    CancellationToken.None,
                    expectedUser
                )
                .ConfigureAwait(false);
            return result.Value;
        }
        catch (OperationCanceledException)
        {
            // An HTTP timeout is transient; retain the URL in the retry queue.
            return false;
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            // Keep failed cleanup for a later retry; an abandoned object also expires by lifecycle rule.
            return false;
        }
    }

    private void QueueWebDelete(string url, AuthenticatedUser? expectedUser)
    {
        bool running;
        lock (_deletesGate)
        {
            _pendingDeletes[url] = expectedUser;
            running = _deletesRunning;
            if (!running)
                _deletesRunning = true;
        }
        if (running)
        {
            _deleteWake.Release();
            return;
        }
        _deleteTask = RunPendingDeletesAsync();
    }

    private void PruneIdleTransfers()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - IdleTransferTimeout;
        Transfer[] expired;
        lock (_gate)
        {
            expired =
            [
                .. _transfers.Values.Where(transfer =>
                    (
                        transfer.IsUpload
                        && transfer.Mode == RemoteFileTransferMode.Direct
                        && transfer.LastActivity < cutoff
                    ) || (!transfer.IsUpload && transfer.LastActivity < DateTimeOffset.UtcNow - DownloadIdleTimeout)
                ),
            ];
            foreach (Transfer transfer in expired)
                _transfers.Remove(transfer.Id);
        }
        foreach (Transfer transfer in expired)
        {
            DeleteTemp(transfer.TempPath);
            if (transfer.Url is { } url)
                QueueWebDelete(url, transfer.User);
            ReleaseOffer(transfer);
        }
    }

    private async Task RunPendingDeletesAsync()
    {
        while (true)
        {
            KeyValuePair<string, AuthenticatedUser?>[] batch;
            lock (_deletesGate)
            {
                if (_pendingDeletes.Count == 0)
                {
                    // Clear under the same lock as the empty check so a concurrent queue cannot be stranded.
                    _deletesRunning = false;
                    return;
                }
                batch = [.. _pendingDeletes];
            }
            try
            {
                bool failed = await RunDeleteBatchAsync(batch).ConfigureAwait(false);
                if (!failed)
                    continue;
                while (_deleteWake.Wait(0))
                {
                    // Discard wake signals accumulated while successful batches were already processing.
                }
                await _deleteWake.WaitAsync(TimeSpan.FromSeconds(30), _cleanupStop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lock (_deletesGate)
                    _deletesRunning = false;
                return;
            }
            catch
            {
                lock (_deletesGate)
                    _deletesRunning = false;
                throw;
            }
        }
    }

    private async Task<bool> RunDeleteBatchAsync(KeyValuePair<string, AuthenticatedUser?>[] batch)
    {
        Task<bool>[] tasks = batch
            .Select(async item =>
            {
                bool deleted = await DeleteWebFileAsync(item.Key, item.Value).ConfigureAwait(false);
                if (deleted)
                {
                    lock (_deletesGate)
                    {
                        if (
                            _pendingDeletes.TryGetValue(item.Key, out AuthenticatedUser? current)
                            && ReferenceEquals(current, item.Value)
                        )
                            _pendingDeletes.Remove(item.Key);
                    }
                }
                return !deleted;
            })
            .ToArray();
        return (await Task.WhenAll(tasks).ConfigureAwait(false)).Any(failed => failed);
    }

    private Task<bool> AttemptPendingDeletesAsync()
    {
        KeyValuePair<string, AuthenticatedUser?>[] batch;
        lock (_deletesGate)
            batch = [.. _pendingDeletes];
        return batch.Length == 0 ? Task.FromResult(false) : RunDeleteBatchAsync(batch);
    }

    private string SaveReceived(Transfer transfer, byte[] bytes)
    {
        string root = Path.Combine(_directory, "received");
        string folder = Path.Combine(root, transfer.Id);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, transfer.Name);
        try
        {
            File.WriteAllBytes(path, bytes);
        }
        catch
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The failed upload folder is removed by the next prune.
            }
            throw;
        }
        PruneReceived(root, transfer.Id);
        return path;
    }

    private static void PruneReceived(string root, string keepTransferId)
    {
        try
        {
            DirectoryInfo[] folders =
            [
                .. new DirectoryInfo(root).EnumerateDirectories().OrderBy(folder => folder.LastWriteTimeUtc),
            ];
            long total = 0;
            foreach (DirectoryInfo folder in folders)
                total += DirectorySize(folder);
            int count = folders.Length;
            foreach (DirectoryInfo folder in folders)
            {
                if (folder.Name == keepTransferId)
                    continue;
                if (total <= MaxReceivedBytes && count <= MaxReceivedFolders)
                    break;
                long size = DirectorySize(folder);
                try
                {
                    folder.Delete(recursive: true);
                    total -= size;
                    count--;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // An undeletable old upload is left for the next prune attempt.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Pruning is best-effort; the new upload is already stored.
        }
    }

    private static long DirectorySize(DirectoryInfo folder)
    {
        try
        {
            return folder.EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static void ValidateFile(string name, string mediaType, long size, long maxSize = MaxFileSize)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.Any(char.IsControl))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file name is not valid.");
        if (string.IsNullOrWhiteSpace(mediaType) || mediaType.Length > 255 || mediaType.Any(char.IsControl))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The media type is not valid.");
        if (size < 0 || size > maxSize)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file size is not valid.");
    }

    private static void ValidateSha256(string? sha256)
    {
        if (sha256 is not { Length: 64 } || sha256.Any(character => !Uri.IsHexDigit(character)))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The SHA-256 is not valid.");
    }

    private static string SafeFileName(string name)
    {
        string file = Path.GetFileName(name);
        char[] invalid = Path.GetInvalidFileNameChars();
        string sanitized = new string(
            file.Where(character => !char.IsControl(character) && !invalid.Contains(character)).ToArray()
        )
            .Trim()
            .TrimEnd('.');
        return sanitized.Length == 0 ? "file" : sanitized;
    }

    private static string NewTransferId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static byte[] Encrypt(byte[] plaintext, byte[] key)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plaintext, ciphertext, tag);
        return [.. nonce, .. ciphertext, .. tag];
    }

    private static byte[] Decrypt(byte[] sealedBytes, byte[] key)
    {
        if (sealedBytes.Length < 28)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The temporary file is malformed.");
        ReadOnlySpan<byte> nonce = sealedBytes.AsSpan(0, 12);
        ReadOnlySpan<byte> tag = sealedBytes.AsSpan(sealedBytes.Length - 16, 16);
        ReadOnlySpan<byte> ciphertext = sealedBytes.AsSpan(12, sealedBytes.Length - 28);
        byte[] plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(key, 16);
        try
        {
            aes.Decrypt(nonce, ciphertext, tag, plaintext);
        }
        catch (CryptographicException)
        {
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The temporary file could not be decrypted.");
        }
        return plaintext;
    }

    private static void DeleteTemp(string? path)
    {
        if (path is null)
            return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The temp file is best-effort; the received copy is already written.
        }
    }

    public void Dispose()
    {
        Transfer[] removed;
        lock (_gate)
        {
            _disposed = true;
            removed = [.. _transfers.Values];
            _transfers.Clear();
            _tracked.Clear();
        }
        foreach (Transfer transfer in removed)
        {
            DeleteTemp(transfer.TempPath);
            if (transfer.Url is { } url)
                QueueWebDelete(url, transfer.User);
            ReleaseOffer(transfer);
        }
        try
        {
            Task drain = AttemptPendingDeletesAsync();
            _deleteWake.Release();
            Task.WhenAny(Task.WhenAll(_deleteTask, drain), Task.Delay(TimeSpan.FromSeconds(5)))
                .GetAwaiter()
                .GetResult();
        }
        catch (AggregateException)
        {
            // Deletion failures are retained for the lifecycle rule after shutdown.
        }
        _cleanupStop.Cancel();
    }

    private sealed class Transfer
    {
        public required string Id { get; init; }
        public required RemoteSession Session { get; init; }
        public required RemoteFileTransferMode Mode { get; init; }
        public required bool IsUpload { get; init; }
        public required string Name { get; init; }
        public required string MediaType { get; init; }
        public required long Size { get; init; }
        public string? TempPath { get; set; }
        public string? SourcePath { get; init; }
        public byte[]? Key { get; set; }
        public string? Url { get; set; }
        public AuthenticatedUser? User { get; init; }
        public string? OfferId { get; init; }
        public int OfferReleased;
        public bool Finishing { get; set; }
        public DateTimeOffset LastActivity { get; set; }
        public long Written { get; set; }
    }

    public bool TryGetReceived(string fileId, out RemoteFileReceived file) => TryGetReceived(fileId, null, out file);

    public bool TryGetReceived(string fileId, string? accountId, out RemoteFileReceived file)
    {
        lock (_gate)
        {
            if (
                _received.TryGetValue(fileId, out var entry)
                && (accountId is null || string.Equals(entry.Account, accountId, StringComparison.Ordinal))
                && File.Exists(entry.File.Path)
            )
            {
                file = entry.File;
                return true;
            }
            if (_received.TryGetValue(fileId, out var stale) && !File.Exists(stale.File.Path))
                _received.Remove(fileId);
            file = null!;
            return false;
        }
    }
}
