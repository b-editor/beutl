using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using Beutl.Agents;
using Beutl.IO;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab;

internal sealed class AgentAttachmentStore(string beutlHome)
{
    internal const string ThreadsFolder = HomeLayout.AgentThreads;
    internal const string AttachmentsFolder = "attachments";
    // AgentAttachmentSweep knows the files of this store by these.
    internal const string FramePrefix = "frame-";
    internal const string PastedImagePrefix = "paste-";
    internal const string PastedTextPrefix = "pasted-text-";
    internal const string PastedTextMediaType = "text/plain";
    private static readonly ILogger s_logger = Log.CreateLogger<AgentAttachmentStore>();

    // What this store wrote in this session and no message has sent: a sent file belongs to its thread and forks (#4930).
    private readonly ConcurrentDictionary<string, byte> _unsent = new(AgentThreadSessionHub.PathComparer);

    public Task<AgentAttachedFile> SavePastedImageAsync(Bitmap image, CancellationToken cancellationToken) =>
        SaveAsync(PastedImagePrefix, ".png", "image/png", stream => image.Save(stream, PngBitmapEncoderOptions.Default),
            cancellationToken);

    public Task<AgentAttachedFile> SavePastedTextAsync(string text, CancellationToken cancellationToken) =>
        SaveAsync(PastedTextPrefix, ".txt", PastedTextMediaType, stream =>
        {
            using var writer = new StreamWriter(stream, leaveOpen: true);
            writer.Write(text);
        }, cancellationToken);

    public Task<AgentAttachedFile> SaveFrameJpegAsync(Action<Stream> write, CancellationToken cancellationToken) =>
        SaveAsync(FramePrefix, ".jpg", "image/jpeg", write, cancellationToken);

    public Task<AgentAttachedFile> SaveAsync(
        string prefix, string extension, string mediaType, Action<Stream> write, CancellationToken cancellationToken)
        => Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            string directory = Path.Combine(HomeLayout.GetPath(beutlHome, ThreadsFolder), AttachmentsFolder);
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, $"{prefix}{Guid.NewGuid():N}{extension}");
            using var output = new StagedOutputFile(path);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(output.TemporaryPath, options))
                write(stream);
            output.Commit(cancellationToken);
            _unsent.TryAdd(path, 0);
            return new AgentAttachedFile(path, mediaType);
        }, cancellationToken);

    public void MarkSent(IEnumerable<string> paths)
    {
        foreach (string path in paths)
            _unsent.TryRemove(path, out _);
    }

    // Deletes a file the composer let go of, but only one this store wrote and no message sent.
    public void DeleteUnsent(string path)
    {
        if (!_unsent.TryRemove(path, out _))
            return;

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Could not delete an agent attachment that was never sent.");
        }
    }
}
