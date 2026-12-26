using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Headless.NUnit;
using Beutl.RemoteControl;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

// Transferring files for phones (#5562).
[TestFixture]
[NonParallelizable]
public sealed class RemoteFileTransferTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp() =>
        _directory = Path.Combine(Path.GetTempPath(), "beutl-remote-files", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [AvaloniaTest]
    public async Task A_phone_transfers_files_directly_over_a_direct_session()
    {
        var offers = new Offers();
        await using var api = RemoteTestPhone.CreateApi();
        await using var service = new RemoteControlService(api, new NotificationService(), _directory, null, offers);
        using var phone = RemoteIdentity.Create();
        await RemoteTestPhone.StartAsync(service, phone);
        await using var client = RemoteTestPhone.CreateClient(service, phone, [RemoteFileMethods.Capability]);
        var connection = await RemoteTestPhone.ConnectAsync(service, client, direct: true);
        var session = connection.Session;
        byte[] payload = new byte[200_000];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)(i % 251);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(payload));

        RemoteFileTransfer upload = await RequestAsync<RemoteFileUploadParams, RemoteFileTransfer>(
            session,
            RemoteFileMethods.UploadBegin,
            new RemoteFileUploadParams("photo.bin", "application/octet-stream", payload.Length)
        );
        Assert.That(upload.Mode, Is.EqualTo(RemoteFileTransferMode.Direct));
        for (int offset = 0; offset < payload.Length; offset += upload.ChunkSize)
        {
            int length = Math.Min(upload.ChunkSize, payload.Length - offset);
            await RequestAsync<RemoteFileChunkParams, JsonElement>(
                session,
                RemoteFileMethods.UploadChunk,
                new RemoteFileChunkParams(upload.TransferId, offset, Convert.ToBase64String(payload, offset, length))
            );
        }
        RemoteFileReceived received = await RequestAsync<RemoteFileFinishParams, RemoteFileReceived>(
            session,
            RemoteFileMethods.UploadFinish,
            new RemoteFileFinishParams(upload.TransferId, sha256)
        );
        Assert.Multiple(() =>
        {
            Assert.That(received.Size, Is.EqualTo(payload.Length));
            Assert.That(received.Sha256, Is.EqualTo(sha256));
            Assert.That(File.ReadAllBytes(received.Path), Is.EqualTo(payload));
        });

        offers.Files["export"] = new RemoteFileOffer(received.Path, "export.bin", "application/octet-stream");
        RemoteFileTransfer download = await RequestAsync<RemoteFileDownloadParams, RemoteFileTransfer>(
            session,
            RemoteFileMethods.DownloadBegin,
            new RemoteFileDownloadParams("export")
        );
        Assert.That(download.Mode, Is.EqualTo(RemoteFileTransferMode.Direct));
        using var assembled = new MemoryStream();
        int downloaded = 0;
        bool done = false;
        while (!done)
        {
            RemoteFileDownloadChunk chunk = await RequestAsync<RemoteFileDownloadChunkParams, RemoteFileDownloadChunk>(
                session,
                RemoteFileMethods.DownloadChunk,
                new RemoteFileDownloadChunkParams(download.TransferId, downloaded, download.ChunkSize)
            );
            byte[] bytes = Convert.FromBase64String(chunk.Data);
            assembled.Write(bytes);
            downloaded += bytes.Length;
            done = chunk.Done;
        }
        await RequestAsync<RemoteFileFinishParams, JsonElement>(
            session,
            RemoteFileMethods.DownloadFinish,
            new RemoteFileFinishParams(download.TransferId)
        );
        Assert.That(assembled.ToArray(), Is.EqualTo(payload));

        string emptyPath = Path.Combine(_directory, "empty.bin");
        File.WriteAllBytes(emptyPath, []);
        offers.Files["empty"] = new RemoteFileOffer(emptyPath, "empty.bin", "application/octet-stream");
        RemoteFileTransfer empty = await RequestAsync<RemoteFileDownloadParams, RemoteFileTransfer>(
            session,
            RemoteFileMethods.DownloadBegin,
            new RemoteFileDownloadParams("empty")
        );
        RemoteFileDownloadChunk finalChunk = await RequestAsync<RemoteFileDownloadChunkParams, RemoteFileDownloadChunk>(
            session,
            RemoteFileMethods.DownloadChunk,
            new RemoteFileDownloadChunkParams(empty.TransferId, 0, empty.ChunkSize)
        );
        Assert.Multiple(() =>
        {
            Assert.That(finalChunk.Data, Is.Empty);
            Assert.That(finalChunk.Done, Is.True);
        });
        await RequestAsync<RemoteFileFinishParams, JsonElement>(
            session,
            RemoteFileMethods.DownloadFinish,
            new RemoteFileFinishParams(empty.TransferId)
        );
    }

    [AvaloniaTest]
    public async Task Bad_chunks_hashes_and_session_ends_clean_up_transfers()
    {
        var offers = new Offers();
        await using var api = RemoteTestPhone.CreateApi();
        await using var service = new RemoteControlService(api, new NotificationService(), _directory, null, offers);
        using var phone = RemoteIdentity.Create();
        await RemoteTestPhone.StartAsync(service, phone);
        await using var client = RemoteTestPhone.CreateClient(service, phone, [RemoteFileMethods.Capability]);
        var connection = await RemoteTestPhone.ConnectAsync(service, client, direct: true);
        var session = connection.Session;
        byte[] payload = [1, 2, 3, 4];

        RemoteFileTransfer upload = await RequestAsync<RemoteFileUploadParams, RemoteFileTransfer>(
            session,
            RemoteFileMethods.UploadBegin,
            new RemoteFileUploadParams("bad.bin", "application/octet-stream", payload.Length)
        );
        RemoteRpcException badOffset = await Assert.ThrowsAsync<RemoteRpcException>(() =>
            RequestAsync<RemoteFileChunkParams, JsonElement>(
                session,
                RemoteFileMethods.UploadChunk,
                new RemoteFileChunkParams(upload.TransferId, 2, Convert.ToBase64String(payload))
            )
        );
        Assert.That(badOffset.Code, Is.EqualTo(RemoteErrorCodes.InvalidParams));
        await RequestAsync<RemoteFileChunkParams, JsonElement>(
            session,
            RemoteFileMethods.UploadChunk,
            new RemoteFileChunkParams(upload.TransferId, 0, Convert.ToBase64String(payload))
        );
        RemoteRpcException badHash = await Assert.ThrowsAsync<RemoteRpcException>(() =>
            RequestAsync<RemoteFileFinishParams, RemoteFileReceived>(
                session,
                RemoteFileMethods.UploadFinish,
                new RemoteFileFinishParams(upload.TransferId, new string('0', 64))
            )
        );
        Assert.That(badHash.Code, Is.EqualTo(RemoteErrorCodes.InvalidParams));
        RemoteRpcException again = await Assert.ThrowsAsync<RemoteRpcException>(() =>
            RequestAsync<RemoteFileFinishParams, RemoteFileReceived>(
                session,
                RemoteFileMethods.UploadFinish,
                new RemoteFileFinishParams(upload.TransferId, new string('0', 64))
            )
        );
        Assert.That(again.Code, Is.EqualTo(RemoteErrorCodes.InvalidParams));

        RemoteFileTransfer pending = await RequestAsync<RemoteFileUploadParams, RemoteFileTransfer>(
            session,
            RemoteFileMethods.UploadBegin,
            new RemoteFileUploadParams("pending.bin", "application/octet-stream", payload.Length)
        );
        string filesDir = Path.Combine(_directory, "files");
        Assert.That(Directory.GetFiles(filesDir, $".upload-{pending.TransferId}"), Has.Length.EqualTo(1));
        await session.CloseAsync();
        for (int attempt = 0; attempt < 200 && Directory.GetFiles(filesDir, ".upload-*").Length != 0; attempt++)
        {
            await Task.Delay(10);
        }
        Assert.That(Directory.GetFiles(filesDir, ".upload-*"), Is.Empty);
    }

    private static async Task<TResult> RequestAsync<TParams, TResult>(
        RemoteSession session,
        string method,
        TParams parameters
    )
    {
        JsonElement result = await session
            .RequestAsync(method, JsonSerializer.SerializeToElement(parameters, RemoteJson.Options))
            .WaitAsync(RemoteTestPhone.Timeout);
        return result.Deserialize<TResult>(RemoteJson.Options)!;
    }

    private sealed class Offers : IRemoteFileOfferSource
    {
        public Dictionary<string, RemoteFileOffer> Files { get; } = new(StringComparer.Ordinal);

        public Task<RemoteFileOffer?> FindDownloadAsync(string offerId, CancellationToken cancellationToken) =>
            Task.FromResult(Files.TryGetValue(offerId, out RemoteFileOffer? offer) ? offer : null);
    }
}
