using System.Security.Cryptography;
using Beutl.Api;
using System.Net.Http.Headers;
using Beutl.RemoteControl;
using Beutl.Utilities;

namespace Beutl.Services;

// A file the desktop offers a phone for download, such as a finished export (#49).
internal sealed record RemoteFileOffer(string Path, string Name, string MediaType);

internal interface IRemoteFileOfferSource
{
    Task<RemoteFileOffer?> FindDownloadAsync(string offerId, CancellationToken cancellationToken);
}

// Transfers files for phones (#5562): bounded chunks over a direct session transport, or encrypted temporary storage
// on Beutl Web when the session runs on the relay.
internal sealed class RemoteFiles : IDisposable
{
    private const int ChunkSize = 64 * 1024;
    // Keeps direct chunks and relay byte buffers bounded; a phone can still send photos and short videos.
    private const long MaxFileSize = 64L * 1024 * 1024;
    private readonly BeutlApiApplication _api;
    private readonly string _directory;
    private readonly IRemoteFileOfferSource? _offers;
    private readonly object _gate = new();
    private readonly Dictionary<string, Transfer> _transfers = new(StringComparer.Ordinal);
    private readonly HashSet<RemoteSession> _tracked = [];
    private bool _disposed;

    public RemoteFiles(BeutlApiApplication api, string directory, IRemoteFileOfferSource? offers)
    {
        _api = api;
        _directory = directory;
        _offers = offers;
    }

    public void Register(RemoteMethods methods)
    {
        const string capability = RemoteFileMethods.Capability;
        methods.Add<RemoteFileUploadParams, RemoteFileTransfer>(capability, RemoteFileMethods.UploadBegin,
            (session, parameters, cancellationToken) => BeginUploadAsync(session, parameters, cancellationToken));
        methods.Add<RemoteFileChunkParams, object?>(capability, RemoteFileMethods.UploadChunk,
            (session, parameters, _) =>
            {
                UploadChunk(session, parameters);
                return Task.FromResult<object?>(null);
            });
        methods.Add<RemoteFileFinishParams, RemoteFileReceived>(capability, RemoteFileMethods.UploadFinish,
            (session, parameters, cancellationToken) => FinishUploadAsync(session, parameters, cancellationToken));
        methods.Add<RemoteFileDownloadParams, RemoteFileTransfer>(capability, RemoteFileMethods.DownloadBegin,
            (session, parameters, cancellationToken) => BeginDownloadAsync(session, parameters, cancellationToken));
        methods.Add<RemoteFileDownloadChunkParams, RemoteFileDownloadChunk>(capability, RemoteFileMethods.DownloadChunk,
            (session, parameters, _) => Task.FromResult(DownloadChunk(session, parameters)));
        methods.Add<RemoteFileFinishParams, object?>(capability, RemoteFileMethods.DownloadFinish,
            (session, parameters, cancellationToken) => FinishDownloadAsync(session, parameters, cancellationToken));
    }

    private async Task<RemoteFileTransfer> BeginUploadAsync(RemoteSession session, RemoteFileUploadParams parameters,
        CancellationToken cancellationToken)
    {
        ValidateFile(parameters.Name, parameters.MediaType, parameters.Size);
        bool direct = session.IsDirect;
        if (!direct)
            EnsureSignedIn();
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
        };
        if (direct)
        {
            Directory.CreateDirectory(_directory);
            transfer.TempPath = Path.Combine(_directory, $".upload-{id}");
            await File.WriteAllBytesAsync(transfer.TempPath, [], cancellationToken).ConfigureAwait(false);
        }
        else
        {
            transfer.Key = RandomNumberGenerator.GetBytes(32);
            transfer.Url = FileUrl(id);
        }
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _transfers.Add(id, transfer);
        }
        TrackSession(session);
        return Describe(transfer);
    }

    private void UploadChunk(RemoteSession session, RemoteFileChunkParams parameters)
    {
        byte[] data;
        try { data = Convert.FromBase64String(parameters.Data); }
        catch (FormatException) { throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk data is not base64."); }
        if (data.Length > ChunkSize)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk is too large.");
        Transfer transfer = GetTransfer(session, parameters.TransferId, isUpload: true);
        if (transfer.Mode != RemoteFileTransferMode.Direct)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "This transfer uses Beutl Web storage, not chunks.");
        lock (_gate)
        {
            if (parameters.Offset != transfer.Written || transfer.Written + data.Length > transfer.Size)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk offset or size is not valid.");
            using var stream = new FileStream(transfer.TempPath!, FileMode.Open, FileAccess.Write, FileShare.None);
            stream.Seek(parameters.Offset, SeekOrigin.Begin);
            stream.Write(data);
            transfer.Written += data.Length;
        }
    }

    private async Task<RemoteFileReceived> FinishUploadAsync(RemoteSession session, RemoteFileFinishParams parameters,
        CancellationToken cancellationToken)
    {
        ValidateSha256(parameters.Sha256);
        Transfer transfer = RemoveTransfer(session, parameters.TransferId, isUpload: true);
        try
        {
            byte[] bytes;
            if (transfer.Mode == RemoteFileTransferMode.Direct)
            {
                bytes = await File.ReadAllBytesAsync(transfer.TempPath!, cancellationToken).ConfigureAwait(false);
                File.Delete(transfer.TempPath!);
            }
            else
            {
                byte[] encrypted = await GetWebFileAsync(transfer.Url!, cancellationToken).ConfigureAwait(false);
                // The receiver owns the object once it has the bytes; DELETE it even if validation below fails.
                await DeleteWebFileAsync(transfer.Url!).ConfigureAwait(false);
                bytes = Decrypt(encrypted, transfer.Key!);
            }
            if (bytes.LongLength != transfer.Size)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file's size does not match.");
            string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(sha256, parameters.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file's SHA-256 does not match.");
            string? path = SaveReceived(transfer, bytes);
            return new RemoteFileReceived(transfer.Id, transfer.Id, transfer.Name, transfer.MediaType, transfer.Size,
                sha256, path);
        }
        catch
        {
            DeleteTemp(transfer.TempPath);
            throw;
        }
    }

    private async Task<RemoteFileTransfer> BeginDownloadAsync(RemoteSession session, RemoteFileDownloadParams parameters,
        CancellationToken cancellationToken)
    {
        if (_offers is null)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The desktop has no files to download.");
        RemoteFileOffer offer = await _offers.FindDownloadAsync(parameters.OfferId, cancellationToken).ConfigureAwait(false)
            ?? throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file is not offered any more.");
        var info = new FileInfo(offer.Path);
        if (!info.Exists)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file is missing.");
        string name = SafeFileName(string.IsNullOrWhiteSpace(offer.Name) ? info.Name : offer.Name);
        ValidateFile(name, offer.MediaType, info.Length);
        bool direct = session.IsDirect;
        string id = NewTransferId();
        var transfer = new Transfer
        {
            Id = id,
            Session = session,
            Mode = direct ? RemoteFileTransferMode.Direct : RemoteFileTransferMode.Relay,
            IsUpload = false,
            Name = name,
            MediaType = offer.MediaType,
            Size = info.Length,
            SourcePath = offer.Path,
        };
        if (!direct)
        {
            EnsureSignedIn();
            transfer.Key = RandomNumberGenerator.GetBytes(32);
            transfer.Url = FileUrl(id);
            byte[] bytes = await File.ReadAllBytesAsync(offer.Path, cancellationToken).ConfigureAwait(false);
            await PutWebFileAsync(transfer.Url, Encrypt(bytes, transfer.Key), cancellationToken).ConfigureAwait(false);
        }
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _transfers.Add(id, transfer);
        }
        TrackSession(session);
        return Describe(transfer);
    }

    private RemoteFileDownloadChunk DownloadChunk(RemoteSession session, RemoteFileDownloadChunkParams parameters)
    {
        if (parameters.Offset < 0 || parameters.Length <= 0 || parameters.Length > ChunkSize)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk offset or length is not valid.");
        Transfer transfer = GetTransfer(session, parameters.TransferId, isUpload: false);
        if (transfer.Mode != RemoteFileTransferMode.Direct)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "This transfer uses Beutl Web storage, not chunks.");
        lock (_gate)
        {
            if (parameters.Offset != transfer.Written || transfer.Written >= transfer.Size)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk offset is not valid.");
            int count = (int)Math.Min(Math.Min(parameters.Length, ChunkSize), transfer.Size - transfer.Written);
            byte[] buffer = new byte[count];
            using (var stream = new FileStream(transfer.SourcePath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                stream.Seek(parameters.Offset, SeekOrigin.Begin);
                if (stream.Read(buffer) != count)
                    throw new RemoteRpcException(RemoteErrorCodes.InternalError, "The file changed during the transfer.");
            }
            transfer.Written += count;
            return new RemoteFileDownloadChunk(Convert.ToBase64String(buffer), transfer.Written >= transfer.Size);
        }
    }

    private async Task<object?> FinishDownloadAsync(RemoteSession session, RemoteFileFinishParams parameters,
        CancellationToken cancellationToken)
    {
        Transfer transfer = RemoveTransfer(session, parameters.TransferId, isUpload: false);
        if (transfer.Mode == RemoteFileTransferMode.Direct && transfer.Written < transfer.Size)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The transfer has not finished.");
        if (transfer.Url is not null)
            await DeleteWebFileAsync(transfer.Url).ConfigureAwait(false);
        return null;
    }

    private RemoteFileTransfer Describe(Transfer transfer)
        => new(transfer.Id, transfer.Mode,
            transfer.Key is null ? null : Convert.ToBase64String(transfer.Key),
            transfer.Url, ChunkSize,
            transfer.IsUpload ? null : transfer.Name,
            transfer.IsUpload ? null : transfer.MediaType,
            transfer.IsUpload ? 0 : transfer.Size);

    private Transfer GetTransfer(RemoteSession session, string id, bool isUpload)
    {
        lock (_gate)
        {
            if (!_transfers.TryGetValue(id, out Transfer? transfer) || !ReferenceEquals(transfer.Session, session)
                || transfer.IsUpload != isUpload)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file transfer is not available.");
            return transfer;
        }
    }

    private Transfer RemoveTransfer(RemoteSession session, string id, bool isUpload)
    {
        lock (_gate)
        {
            if (!_transfers.TryGetValue(id, out Transfer? transfer) || !ReferenceEquals(transfer.Session, session)
                || transfer.IsUpload != isUpload)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file transfer is not available.");
            _transfers.Remove(id);
            return transfer;
        }
    }

    private void TrackSession(RemoteSession session)
    {
        lock (_gate)
        {
            if (!_tracked.Add(session)) return;
        }
        session.Closed += (_, _) => CleanupSession(session);
        if (session.IsClosed) CleanupSession(session);
    }

    private void CleanupSession(RemoteSession session)
    {
        Transfer[] removed;
        lock (_gate)
        {
            removed = [.. _transfers.Values.Where(transfer => ReferenceEquals(transfer.Session, session))];
            foreach (Transfer transfer in removed) _transfers.Remove(transfer.Id);
            _tracked.Remove(session);
        }
        foreach (Transfer transfer in removed)
        {
            DeleteTemp(transfer.TempPath);
            if (transfer.Url is { } url) _ = DeleteWebFileAsync(url);
        }
    }

    private void EnsureSignedIn()
    {
        if (_api.AuthenticatedUser.Value is null)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                "Sign in to Beutl on the desktop to transfer files through Beutl Web.");
    }

    private string FileUrl(string id) => $"{BeutlApiApplication.BaseUrl.TrimEnd('/')}/api/v3/remote/files/{id}";

    private async Task<byte[]> GetWebFileAsync(string url, CancellationToken cancellationToken)
    {
        var result = await _api.SendAuthenticatedAsync(async (authorization, token) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
            using HttpResponseMessage response = await _api.HttpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                    $"The temporary file is not available on Beutl Web ({response.StatusCode}).");
            return await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return result.Value;
    }

    private async Task PutWebFileAsync(string url, byte[] bytes, CancellationToken cancellationToken)
    {
        await _api.SendAuthenticatedAsync(async (authorization, token) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = new ByteArrayContent(bytes) };
            request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
            using HttpResponseMessage response = await _api.HttpClient.SendAsync(request, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new RemoteRpcException(RemoteErrorCodes.InternalError,
                    $"Beutl Web could not store the temporary file ({response.StatusCode}).");
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteWebFileAsync(string url)
    {
        try
        {
            await _api.SendAuthenticatedAsync(async (authorization, token) =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Delete, url);
                request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
                using HttpResponseMessage response = await _api.HttpClient.SendAsync(request, token).ConfigureAwait(false);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            // The temporary object is deleted when read anyway; a failed cleanup must not fail the transfer.
        }
    }

    private string SaveReceived(Transfer transfer, byte[] bytes)
    {
        string folder = Path.Combine(_directory, "received", transfer.Id);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, transfer.Name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void ValidateFile(string name, string mediaType, long size)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.Any(char.IsControl))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file name is not valid.");
        if (string.IsNullOrWhiteSpace(mediaType) || mediaType.Length > 255 || mediaType.Any(char.IsControl))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The media type is not valid.");
        if (size < 0 || size > MaxFileSize)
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
        string sanitized = new string(file.Where(character => !char.IsControl(character) && !invalid.Contains(character)).ToArray())
            .Trim().TrimEnd('.');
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
        try { aes.Decrypt(nonce, ciphertext, tag, plaintext); }
        catch (CryptographicException)
        {
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The temporary file could not be decrypted.");
        }
        return plaintext;
    }

    private static void DeleteTemp(string? path)
    {
        if (path is null) return;
        try { if (File.Exists(path)) File.Delete(path); }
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
            if (transfer.Url is { } url) _ = DeleteWebFileAsync(url);
        }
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
        public long Written { get; set; }
    }
}
