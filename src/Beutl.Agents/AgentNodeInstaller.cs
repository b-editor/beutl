using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Beutl.Agents;

public enum AgentNodeState { Idle, Downloading, Unpacking, Failed }

// What the download of Node.js is doing. The size is null until the server has said it.
public sealed record AgentNodeStatus(AgentNodeState State, long BytesDone = 0, long? BytesTotal = null, string? Failure = null)
{
    // Whether it failed because there was no connection, which the user can do something about.
    public bool IsOffline { get; init; }
}

// Node.js could not be downloaded, so no agent can run. The message is the Failure of the AgentNodeStatus.
public sealed class AgentNodeException(string message, Exception? innerException = null) : Exception(message, innerException);

// The library that the worker runs the adapters of the agents in. It would be the largest file of a package, and is of no use
// to those who never use an agent, so a published worker has only libnode.json, which names the NuGet package with it. That is
// downloaded when an agent first needs it, and unpacked below the Beutl home. One download serves everything that needs it.
internal sealed class AgentNodeInstaller(string beutlHome, ILogger logger, Func<HttpMessageHandler>? createHandler = null)
    : IAsyncDisposable
{
    // Written by the publish of Beutl.Agents.Worker.
    internal const string PackageFileName = "libnode.json";
    // Goes before the path of the library on the command line of the worker.
    internal const string WorkerOption = "--libnode";
    private const string PackageSource = "https://api.nuget.org/v3-flatcontainer";
    private static readonly TimeSpan s_reportInterval = TimeSpan.FromMilliseconds(100);
    private readonly string _root = Path.Combine(beutlHome, "node");
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _gate = new();
    private Task<string>? _running;

    // Raised on the threads of the download.
    internal event Action? StatusChanged;

    internal AgentNodeStatus Status { get; private set; } = new(AgentNodeState.Idle);

    // How long the server may send nothing.
    internal TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    // Whether the worker in this folder can start without a download.
    internal bool HasLibrary(string workerDirectory)
        => ReadPackage(workerDirectory) is not { } package || FindLibrary(Path.Combine(_root, package.FullName)) is not null;

    // The path of the library for the worker in this folder. Null for a worker that was only built, which has its own.
    // Cancelling stops the wait, and the download goes on for the next one who asks.
    internal async Task<string?> EnsureAsync(string workerDirectory, CancellationToken cancellationToken)
    {
        if (ReadPackage(workerDirectory) is not { } package)
            return null;

        string directory = Path.Combine(_root, package.FullName);
        if (FindLibrary(directory) is { } installed)
        {
            // Another Beutl has downloaded it since this one failed to.
            if (Status.State == AgentNodeState.Failed)
                Publish(new AgentNodeStatus(AgentNodeState.Idle));
            return installed;
        }

        Task<string> running;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_lifetime.IsCancellationRequested, this);
            running = _running ??= Task.Run(() => InstallAsync(package, directory));
        }
        return await running.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Package? ReadPackage(string workerDirectory)
    {
        string file = Path.Combine(workerDirectory, PackageFileName);
        return File.Exists(file) ? JsonSerializer.Deserialize<Package>(File.ReadAllBytes(file), AgentJson.Options) : null;
    }

    private static string? FindLibrary(string directory)
        => Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "libnode.*").FirstOrDefault() : null;

    private async Task<string> InstallAsync(Package package, string directory)
    {
        // Only what is complete gets the final name. The dot keeps the other out of the way of DeleteOthers.
        string work = Path.Combine(_root, $".{Guid.NewGuid():N}");
        var outcome = new AgentNodeStatus(AgentNodeState.Idle);
        try
        {
            logger.LogInformation("Downloading Node.js for the agents ({Package}).", package.FullName);
            Publish(new AgentNodeStatus(AgentNodeState.Downloading));
            Directory.CreateDirectory(work);
            string archive = Path.Combine(work, "package.zip");
            await DownloadAsync(package, archive).ConfigureAwait(false);

            Publish(new AgentNodeStatus(AgentNodeState.Unpacking));
            string unpacked = Path.Combine(work, "node");
            Unpack(archive, unpacked);
            string library = MoveInPlace(unpacked, directory);
            DeleteOthers(directory);
            return library;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_lifetime.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not download Node.js for the agents.");
            outcome = new AgentNodeStatus(AgentNodeState.Failed, Failure: ex.Message)
            {
                IsOffline = ex is HttpRequestException
                {
                    HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                }
            };
            throw new AgentNodeException(ex.Message, ex);
        }
        finally
        {
            TryDelete(work);
            Finish(outcome);
        }
    }

    private async Task DownloadAsync(Package package, string archive)
    {
        using var client = new HttpClient(createHandler?.Invoke() ?? new SocketsHttpHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        stall.CancelAfter(StallTimeout);
        try
        {
            using var response = await client.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            long? total = response.Content.Headers.ContentLength;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            await using (var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false))
            await using (var destination = File.Create(archive))
            {
                byte[] buffer = new byte[1 << 17];
                long done = 0;
                long reported = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
                {
                    stall.CancelAfter(StallTimeout);
                    hash.AppendData(buffer, 0, read);
                    await destination.WriteAsync(buffer.AsMemory(0, read), _lifetime.Token).ConfigureAwait(false);
                    done += read;
                    if (reported == 0 || Stopwatch.GetElapsedTime(reported) > s_reportInterval)
                    {
                        reported = Stopwatch.GetTimestamp();
                        Publish(new AgentNodeStatus(AgentNodeState.Downloading, done, total));
                    }
                }
            }
            if (Convert.ToBase64String(hash.GetHashAndReset()) != package.Sha512)
                throw new InvalidDataException("The download is damaged: its checksum is not the expected one.");
        }
        catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
        {
            throw new TimeoutException("The server stopped sending.");
        }
    }

    // The library, and the licenses that go with it.
    private static void Unpack(string archive, string directory)
    {
        Directory.CreateDirectory(directory);
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.StartsWith("runtimes/", StringComparison.Ordinal) || entry.FullName is "LICENSE" or "NOTICE.txt")
                entry.ExtractToFile(Path.Combine(directory, entry.Name));
        }
    }

    private static string MoveInPlace(string unpacked, string directory)
    {
        if (Directory.Exists(directory) && FindLibrary(directory) is null)
            Directory.Delete(directory, recursive: true);
        try
        {
            Directory.Move(unpacked, directory);
        }
        catch (IOException) when (FindLibrary(directory) is not null)
        {
            // Another Beutl was first.
        }
        return FindLibrary(directory) ?? throw new InvalidDataException("The download has no libnode.");
    }

    // Those of earlier versions, each of which takes more than 100 MB, and what a download that was cut off has left.
    private void DeleteOthers(string directory)
    {
        foreach (string other in Directory.EnumerateDirectories(_root))
        {
            if (other != directory
                && (!Path.GetFileName(other).StartsWith('.') || Directory.GetLastWriteTimeUtc(other) < DateTime.UtcNow.AddDays(-1)))
                TryDelete(other);
        }
    }

    private void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another version of Beutl can be using it.
            logger.LogDebug(ex, "Could not delete {Directory}.", directory);
        }
    }

    // The next one who asks starts over after a failure.
    private void Finish(AgentNodeStatus status)
    {
        lock (_gate)
        {
            _running = null;
            Status = status;
        }
        StatusChanged?.Invoke();
    }

    private void Publish(AgentNodeStatus status)
    {
        Status = status;
        StatusChanged?.Invoke();
    }

    // Stops the download, and waits until it has removed what it had written.
    public async ValueTask DisposeAsync()
    {
        Task? running;
        lock (_gate)
        {
            _lifetime.Cancel();
            running = _running;
        }
        if (running is not null)
            await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    // The checksum is the one that NuGet keeps beside a package it has unpacked: SHA-512 in Base64.
    private sealed record Package(string Id, string Version, string Sha512)
    {
        public string FullName => $"{Id}.{Version}".ToLowerInvariant();
        public string Url => $"{PackageSource}/{Id.ToLowerInvariant()}/{Version.ToLowerInvariant()}/{FullName}.nupkg";
    }
}
