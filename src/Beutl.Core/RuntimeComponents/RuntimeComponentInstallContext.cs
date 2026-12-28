using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Beutl.RuntimeComponents;

/// <summary>
/// One installation of a <see cref="RuntimeComponent"/>, for the component that is being installed: where it reports its progress, and
/// what an installation usually takes.
/// </summary>
/// <remarks>
/// An installation that prepares everything in a folder of <see cref="CreateWorkDirectory"/> and ends with
/// <see cref="MoveIntoPlaceAsync(string, string, CancellationToken)"/> leaves nothing behind when it fails or is canceled, and
/// never something that looks complete and is not.
/// </remarks>
public sealed class RuntimeComponentInstallContext : IDisposable
{
    private static readonly TimeSpan s_reportInterval = TimeSpan.FromMilliseconds(100);

    private readonly Action<RuntimeComponentProgress> _report;
    private readonly ILogger _logger;
    private readonly List<string> _workDirectories = [];

    internal RuntimeComponentInstallContext(
        HttpMessageHandler handler, Action<RuntimeComponentProgress> report, bool isReinstall, ILogger logger)
    {
        _report = report;
        _logger = logger;
        IsReinstall = isReinstall;
        HttpClient = CreateClient(new HostNotingHandler(this, handler));
    }

    /// <summary>A client for what the installation has to ask before it downloads, such as which version is the latest.</summary>
    public HttpClient HttpClient { get; }

    /// <summary>
    /// Whether the user asked to install it over what is there. Otherwise a complete installation that another program put there
    /// meanwhile is used as it is.
    /// </summary>
    public bool IsReinstall { get; }

    /// <summary>
    /// The size of all downloads together, for an installation that downloads several files. The progress then goes over all of them
    /// once, and not over each.
    /// </summary>
    public long? TotalDownloadSize { get; set; }

    // How much was downloaded, for the sentence that explains what took so long.
    internal long DownloadedBytes { get; private set; }

    // The server that was asked last, for the sentence that explains what failed.
    internal string? LastHost { get; private set; }

    // How long a server may send nothing.
    internal TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    // How long to wait before a download that broke off goes on, and again each time that this brings nothing more. After the last one it
    // has failed. A network that has changed can take some seconds to work again.
    internal TimeSpan[] ReconnectDelays { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    internal static HttpClient CreateClient(HttpMessageHandler handler)
    {
        // Covers a request up to its answer, or up to the end of a short one. A download has a limit of its own.
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(100) };
        // GitHub answers 403 to a request without one.
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Beutl");
        return client;
    }

    /// <summary>Says which step the installation is at. <see cref="DownloadAsync"/> and <see cref="ExtractAsync"/> say it themselves.</summary>
    public void Report(RuntimeComponentInstallStage stage) => Report(new RuntimeComponentProgress(stage));

    /// <summary>Says what the installation is doing, in the language of the editor, where none of the stages does.</summary>
    public void Report(string text) => Report(new RuntimeComponentProgress(RuntimeComponentInstallStage.Finishing, Text: text));

    /// <summary>Says how far the installation has got, for one that downloads in a way of its own.</summary>
    public void Report(RuntimeComponentProgress progress) => _report(progress);

    /// <summary>
    /// Makes a folder to download and to unpack in, which is deleted when the installation has ended, however it ends.
    /// </summary>
    /// <param name="parentDirectory">
    /// The folder that the installed one is in, so that the finished folder only has to be renamed. It is made if it is not there.
    /// </param>
    public string CreateWorkDirectory(string parentDirectory)
    {
        Directory.CreateDirectory(parentDirectory);
        RuntimeComponentFiles.DeleteLeftovers(parentDirectory, _logger);
        string directory = RuntimeComponentFiles.GetTemporaryPath(parentDirectory, RuntimeComponentFiles.WorkPrefix);
        Directory.CreateDirectory(directory);
        _workDirectories.Add(directory);
        return directory;
    }

    /// <summary>
    /// Downloads a file and checks its size and its checksum, from the first place that has it. A download that breaks off goes on from
    /// there. Without a checksum it starts again, as nothing would tell whether both parts are of the same file.
    /// </summary>
    /// <exception cref="RuntimeComponentException">It could not be downloaded, or was not the expected file.</exception>
    public async Task DownloadAsync(RuntimeComponentDownload download, string filePath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(download);
        long before = DownloadedBytes;
        while (true)
        {
            try
            {
                await DownloadFromAsync(download, filePath, before, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (RuntimeComponentException ex)
            {
                DownloadedBytes = before;
                if (download.Fallback is null)
                    throw;
                _logger.LogWarning(ex, "Could not download {Url}; asking {Fallback} for it", download.Url, download.Fallback.Url);
                download = download.Fallback;
            }
        }
    }

    // From one place, with another request each time that the download breaks off.
    private async Task DownloadFromAsync(
        RuntimeComponentDownload download, string filePath, long before, CancellationToken cancellationToken)
    {
        using var file = new PartialFile(filePath, download.Checksum);
        // A request can start again, so what counts is whether it gets further than any before.
        long furthest = 0;
        int failures = 0;
        while (true)
        {
            try
            {
                await RequestAsync(download, file, before, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (RuntimeComponentException ex) when (ex.Kind != RuntimeComponentFailureKind.Damaged)
            {
                failures = file.Length > furthest ? 0 : failures + 1;
                furthest = Math.Max(furthest, file.Length);
                if (furthest == 0 || failures == ReconnectDelays.Length)
                    throw;
                _logger.LogWarning(ex, "The download of {Url} broke off after {Bytes} bytes; asking for it again", download.Url, file.Length);
                await Task.Delay(ReconnectDelays[failures], cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // One request, for the file or for the rest of it, and the check of the file once it is complete.
    private async Task RequestAsync(RuntimeComponentDownload download, PartialFile file, long before, CancellationToken cancellationToken)
    {
        string host = new Uri(download.Url).Host;
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(StallTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, download.Url);
            if (download.Accept is { } accept)
                request.Headers.Accept.ParseAdd(accept);
            // The server can have another file by now, which only the checksum tells.
            if (file.Length > 0 && download.Checksum is not null)
                request.Headers.Range = new RangeHeaderValue(file.Length, null);
            using HttpResponseMessage response = await HttpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new RuntimeComponentException($"The download failed with HTTP {(int)response.StatusCode} from {download.Url}.")
                {
                    Kind = RuntimeComponentFailureKind.ServerError,
                    Host = host,
                    StatusCode = response.StatusCode,
                };
            }

            // A server that does not know ranges answers with the whole file.
            bool isRest = request.Headers.Range is not null && response.StatusCode == HttpStatusCode.PartialContent;
            long? announced = (isRest ? file.Length : 0) + response.Content.Headers.ContentLength;
            if (download.Size is { } expected && announced is { } length && length != expected)
            {
                // The checksum belongs to another file, so there is no point in downloading this one.
                throw Damaged($"The server announces {length} bytes for {download.Url}, but {expected} were expected.");
            }

            if (!isRest)
                file.Clear();
            long? size = announced ?? download.Size;
            ReportDownload(before, file.Length, size);
            await using (Stream source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false))
            {
                byte[] buffer = new byte[1 << 17];
                long reportedAt = Stopwatch.GetTimestamp();
                int read;
                while ((read = await ReadAsync(source, buffer).ConfigureAwait(false)) > 0)
                {
                    stall.CancelAfter(StallTimeout);
                    await file.AppendAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    DownloadedBytes = before + file.Length;
                    if (Stopwatch.GetElapsedTime(reportedAt) > s_reportInterval)
                    {
                        reportedAt = Stopwatch.GetTimestamp();
                        ReportDownload(before, file.Length, size);
                    }
                }

                ReportDownload(before, file.Length, size);
            }

            // A server that does not say how much it sends can stop early without anyone noticing.
            if (download.Size is { } whole && file.Length != whole)
                throw Damaged($"{file.Length} bytes arrived from {download.Url}, but {whole} were expected.");

            if (download.Checksum is { } checksum)
            {
                // One of several files is checked while the display goes on with the next.
                if (TotalDownloadSize is null)
                    Report(RuntimeComponentInstallStage.Verifying);
                byte[] actual = file.GetHash();
                if (!checksum.Matches(actual))
                {
                    throw Damaged(
                        $"The checksum of the file from {download.Url} is {Convert.ToHexStringLower(actual)}, not the expected {checksum}. The file was discarded.");
                }
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw Stalled(ex);
        }
        catch (HttpRequestException ex)
        {
            throw new RuntimeComponentException($"{download.Url} could not be downloaded: {ex.Message}", ex)
            {
                Kind = RuntimeComponentFailure.IsOffline(ex) ? RuntimeComponentFailureKind.Offline : RuntimeComponentFailureKind.Other,
                Host = host,
            };
        }

        // Those of the disk are IOExceptions too, but no reason to ask the server again.
        async ValueTask<int> ReadAsync(Stream source, Memory<byte> buffer)
        {
            try
            {
                return await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                throw Stalled(ex);
            }
        }

        RuntimeComponentException Damaged(string message)
            => new(message) { Kind = RuntimeComponentFailureKind.Damaged, Host = host };

        RuntimeComponentException Stalled(Exception inner)
            => new($"The server stopped sending {download.Url}.", inner) { Kind = RuntimeComponentFailureKind.Stalled, Host = host };
    }

    private void ReportDownload(long before, long done, long? size)
        => _report(TotalDownloadSize is { } all
            ? new RuntimeComponentProgress(RuntimeComponentInstallStage.Downloading, before + done, all)
            : new RuntimeComponentProgress(RuntimeComponentInstallStage.Downloading, done, size));

    /// <summary>
    /// Unpacks a <c>.zip</c>, <c>.nupkg</c>, <c>.tar.gz</c>, <c>.tgz</c> or <c>.tar.xz</c> into a folder, which is made if it is not
    /// there. The last one is unpacked by the <c>tar</c> of the operating system.
    /// </summary>
    /// <exception cref="RuntimeComponentException">The archive could not be unpacked.</exception>
    public async Task ExtractAsync(string archivePath, string directory, CancellationToken cancellationToken)
    {
        if (TotalDownloadSize is null)
            Report(RuntimeComponentInstallStage.Extracting);
        Directory.CreateDirectory(directory);
        string name = Path.GetFileName(archivePath);
        try
        {
            if (Ends(".zip") || Ends(".nupkg"))
            {
                await ZipFile.ExtractToDirectoryAsync(archivePath, directory, overwriteFiles: true, cancellationToken).ConfigureAwait(false);
            }
            else if (Ends(".tar.gz") || Ends(".tgz"))
            {
                await using FileStream file = File.OpenRead(archivePath);
                await using var tar = new GZipStream(file, CompressionMode.Decompress);
                await TarFile.ExtractToDirectoryAsync(tar, directory, overwriteFiles: true, cancellationToken).ConfigureAwait(false);
            }
            else if (Ends(".tar.xz"))
            {
                await ExtractWithTarAsync(archivePath, directory, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                throw new NotSupportedException($"{name} is not an archive that can be unpacked.");
            }
        }
        catch (InvalidDataException ex)
        {
            throw new RuntimeComponentException($"{name} could not be unpacked: {ex.Message}", ex) { Kind = RuntimeComponentFailureKind.Damaged };
        }

        bool Ends(string extension) => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task ExtractWithTarAsync(string archivePath, string directory, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo("tar")
        {
            ArgumentList = { "-xJf", archivePath, "-C", directory },
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        (int exitCode, _, string error) = await RuntimeComponentProcess.RunAsync(info, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new RuntimeComponentException(
                $"tar could not unpack {Path.GetFileName(archivePath)} (exit code {exitCode}): {error.Trim()}");
        }
    }

    /// <summary>
    /// Moves a finished folder to its place in one step, in place of the one that is there. When it cannot be moved, the one that was
    /// there is there again.
    /// </summary>
    /// <param name="source">The finished folder, below a folder of <see cref="CreateWorkDirectory"/>.</param>
    /// <param name="destination">Where it is to be.</param>
    /// <exception cref="RuntimeComponentException">Files of the folder that is there are in use.</exception>
    public Task MoveIntoPlaceAsync(string source, string destination, CancellationToken cancellationToken)
        => MoveIntoPlaceAsync(source, destination, keepExisting: null, verify: null, cancellationToken);

    /// <inheritdoc cref="MoveIntoPlaceAsync(string, string, CancellationToken)"/>
    /// <param name="verify">
    /// Tries the software out where it is now. When it throws, the folder that was there before is put back. It must have stopped what it
    /// started by then.
    /// </param>
    public Task MoveIntoPlaceAsync(string source, string destination, Func<Task> verify, CancellationToken cancellationToken)
        => MoveIntoPlaceAsync(source, destination, keepExisting: null, verify, cancellationToken);

    // keepExisting says whether what is there by now, put there by another program meanwhile, is to stay. Another program may be
    // running from it. So this checks and moves for one caller at a time, across processes.
    internal async Task MoveIntoPlaceAsync(
        string source, string destination, Func<bool>? keepExisting, Func<Task>? verify, CancellationToken cancellationToken)
    {
        string parent = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(parent);
        using FileStream _ = await RuntimeComponentFiles.LockAsync(parent, cancellationToken).ConfigureAwait(false);
        if (keepExisting?.Invoke() == true)
        {
            _logger.LogInformation("{Directory} was installed by another caller meanwhile", destination);
            return;
        }

        string? previous = null;
        if (Directory.Exists(destination))
        {
            previous = RuntimeComponentFiles.GetTemporaryPath(parent, RuntimeComponentFiles.OldPrefix);
            // It keeps this date, and another installation deletes what is old, as a program that crashed left it.
            Directory.SetLastWriteTimeUtc(destination, DateTime.UtcNow);
            await RuntimeComponentFiles.MoveAsync(destination, previous, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await RuntimeComponentFiles.MoveAsync(source, destination, cancellationToken).ConfigureAwait(false);
            if (verify is not null)
                await verify().ConfigureAwait(false);
        }
        catch
        {
            await PutBackAsync(destination, previous).ConfigureAwait(false);
            throw;
        }

        if (previous is not null)
            RuntimeComponentFiles.TryDelete(previous, _logger);
    }

    // The new one is moved out of the way first, as Windows does not delete a library in it that is still loaded.
    private async Task PutBackAsync(string destination, string? previous)
    {
        try
        {
            string removed = RuntimeComponentFiles.GetTemporaryPath(Path.GetDirectoryName(destination)!, RuntimeComponentFiles.RemovedPrefix);
            if (Directory.Exists(destination))
                await RuntimeComponentFiles.MoveAsync(destination, removed, CancellationToken.None).ConfigureAwait(false);
            if (previous is not null)
                await RuntimeComponentFiles.MoveAsync(previous, destination, CancellationToken.None).ConfigureAwait(false);
            RuntimeComponentFiles.TryDelete(removed, _logger);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not put back what was in {Directory}", destination);
        }
    }

    public void Dispose()
    {
        HttpClient.Dispose();
        foreach (string directory in _workDirectories)
            RuntimeComponentFiles.TryDelete(directory, _logger);
    }

    // What has arrived of a file. It stays open between two requests, as Windows does not open it again while a virus scanner reads it.
    private sealed class PartialFile(string path, RuntimeComponentChecksum? checksum) : IDisposable
    {
        private readonly IncrementalHash? _hash = checksum is null ? null : IncrementalHash.CreateHash(checksum.Algorithm);
        private FileStream? _stream;

        public long Length { get; private set; }

        public void Clear()
        {
            _stream ??= new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1, useAsync: true);
            _stream.SetLength(0);
            _hash?.GetHashAndReset();
            Length = 0;
        }

        public async ValueTask AppendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            _hash?.AppendData(data.Span);
            await _stream!.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            Length += data.Length;
        }

        public byte[] GetHash() => _hash!.GetHashAndReset();

        public void Dispose()
        {
            _stream?.Dispose();
            _hash?.Dispose();
        }
    }

    private sealed class HostNotingHandler(RuntimeComponentInstallContext context, HttpMessageHandler innerHandler)
        : DelegatingHandler(innerHandler)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            context.LastHost = request.RequestUri?.Host;
            return base.SendAsync(request, cancellationToken);
        }
    }
}
