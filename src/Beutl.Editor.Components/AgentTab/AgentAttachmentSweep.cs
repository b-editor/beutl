using System.Text.Json;
using System.Text.RegularExpressions;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab;

// Sent files can be shared across forks and projects, including messages queued only in memory. Sweep once the
// last window has drained its turns and drafts. Another window or process still using the store holds a shared lease.
internal static partial class AgentAttachmentSweep
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentThreadSessionHub>();

    internal static FileStream? OpenLease(string home)
    {
        try
        {
            // Beside the threads: only processes that use the same threads have to wait for each other.
            string directory = Path.GetDirectoryName(HomeLayout.GetPath(home, HomeLayout.AgentThreads))!;
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, HomeLayout.AgentAttachmentsLock);
            while (true)
            {
                try
                {
                    // A read-only handle requests a shared lock even on Unix, where an unrestricted
                    // read/write share can skip locking entirely.
                    return File.Open(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);
                }
                catch (IOException ex) when (IsContention(ex))
                {
                    // A closing window is sweeping on a background thread. Wait for its exclusive
                    // lease, or the new window's queued attachments would be exposed to later sweeps.
                    Thread.Sleep(25);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogDebug(ex, "Could not open the agent attachment lease.");
            return null;
        }
    }

    // .NET reports ERROR_SHARING_VIOLATION on Windows and EWOULDBLOCK on Unix.
    private static bool IsContention(IOException exception)
        => exception.HResult == (OperatingSystem.IsWindows() ? unchecked((int)0x80070020)
            : OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 35 : 11);

    internal static void Run(string leasePath)
    {
        try
        {
            string root = Path.Combine(Path.GetDirectoryName(leasePath)!, AgentAttachmentStore.ThreadsFolder);
            var attachments = new DirectoryInfo(Path.Combine(root, AgentAttachmentStore.AttachmentsFolder));
            if (!attachments.Exists || attachments.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || attachments.Parent!.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;

            var candidates = attachments.EnumerateFiles()
                .Where(file => !file.Attributes.HasFlag(FileAttributes.ReparsePoint) && GeneratedName().IsMatch(file.Name))
                .ToDictionary(file => file.Name, StringComparer.OrdinalIgnoreCase);
            if (candidates.Count == 0) return;

            using var lease = File.Open(leasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            foreach (var project in new DirectoryInfo(root).EnumerateDirectories())
            {
                if (project.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
                if (project.Name.Equals(attachments.Name, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var file in project.EnumerateFiles())
                {
                    bool draft = file.Name.Equals("drafts.json", StringComparison.OrdinalIgnoreCase);
                    if (!draft && !file.Extension.Equals(".jsonl", StringComparison.OrdinalIgnoreCase)) continue;
                    if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
                    if (draft)
                        KeepReferences(File.ReadAllText(file.FullName));
                    else
                        foreach (string line in File.ReadLines(file.FullName))
                            if (!string.IsNullOrWhiteSpace(line)) KeepReferences(line);
                    if (candidates.Count == 0) return;
                }
            }

            foreach (var file in candidates.Values)
                file.Delete();

            // Inspect even events a newer agent wrote. On unreadable data leave every file in place.
            void KeepReferences(string json)
            {
                using var document = JsonDocument.Parse(json);
                Visit(document.RootElement);
            }

            void Visit(JsonElement element)
            {
                switch (element.ValueKind)
                {
                    case JsonValueKind.Object:
                        foreach (var property in element.EnumerateObject()) Visit(property.Value);
                        break;
                    case JsonValueKind.Array:
                        foreach (var child in element.EnumerateArray()) Visit(child);
                        break;
                    case JsonValueKind.String:
                        string value = element.GetString()!;
                        foreach (Match match in ReferenceName().Matches(value))
                            candidates.Remove(match.Value);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            s_logger.LogDebug(ex, "The agent attachment sweep could not finish.");
        }
    }

    private const string FilePattern = "(?:" + AgentAttachmentStore.FramePrefix + @"[0-9a-f]{32}\.(?:png|jpg)|"
        + AgentAttachmentStore.PastedImagePrefix + @"[0-9a-f]{32}\.png|"
        + AgentAttachmentStore.PastedTextPrefix + @"[0-9a-f]{32}\.txt)";

    [GeneratedRegex(@"\A" + FilePattern + @"\z", RegexOptions.CultureInvariant)]
    private static partial Regex GeneratedName();

    [GeneratedRegex(FilePattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ReferenceName();
}
