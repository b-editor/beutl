using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using Beutl.AgentToolkit.NodeGraphs;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Workspace;
using Beutl.IO;

namespace Beutl.AgentToolkit.Common;

internal static class ToolJsonFiles
{
    internal const long MaxReadBytes = 64L * 1024 * 1024;

    private static readonly JsonDocumentOptions s_parseOptions = new() { MaxDepth = 128 };

    private static readonly JsonSerializerOptions s_writeOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    public static JsonObject ReadObject(string path, string target, long maxBytes = MaxReadBytes)
    {
        JsonNode? node = ReadNode(path, target, maxBytes);
        if (node is JsonObject obj)
        {
            return obj;
        }

        throw ReconcileException.Rejected($"'{target}' must contain a JSON object at the root.", target);
    }

    public static NodeGraphOperation[] ReadOperations(string path, string target, long maxBytes = MaxReadBytes)
    {
        JsonNode? node = ReadNode(path, target, maxBytes);
        if (node is not JsonArray array)
        {
            throw ReconcileException.Rejected(
                $"'{target}' must contain a JSON array of operations at the root.",
                target
            );
        }

        var operations = new NodeGraphOperation[array.Count];
        for (int i = 0; i < array.Count; i++)
        {
            if (array[i] is not JsonObject item)
            {
                throw ReconcileException.Rejected(
                    $"operations[{i}] in '{target}' must be a JSON object.",
                    $"operations[{i}]"
                );
            }

            try
            {
                operations[i] = item.Deserialize<NodeGraphOperation>(JsonSerializerOptions.Web)
                    ?? throw ReconcileException.Rejected(
                        $"operations[{i}] in '{target}' must be a JSON object.",
                        $"operations[{i}]"
                    );
            }
            catch (JsonException ex)
            {
                throw ReconcileException.Rejected(
                    $"operations[{i}] in '{target}' could not be deserialized: {ex.Message}",
                    $"operations[{i}]"
                );
            }
        }

        return operations;
    }

    public static string PrepareWrite(
        string path,
        string target,
        DestructiveGuard destructiveGuard,
        bool confirmOverwrite
    )
    {
        string resolvedPath = ToolPaths.ResolveForWrite(path, target);
        if (Directory.Exists(resolvedPath))
        {
            throw ReconcileException.Rejected($"'{target}' points to a directory, not a file.", target);
        }

        destructiveGuard.EnsureOverwriteAllowed(resolvedPath, confirmOverwrite);
        return resolvedPath;
    }

    public static long WriteObject(
        string resolvedPath,
        JsonObject document,
        string target,
        DestructiveGuard destructiveGuard,
        bool confirmOverwrite,
        CancellationToken cancellationToken = default
    )
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(document, s_writeOptions);
        try
        {
            string? directory = Path.GetDirectoryName(resolvedPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            destructiveGuard.EnsureOverwriteAllowed(resolvedPath, confirmOverwrite);
            using var output = new StagedOutputFile(resolvedPath);
            File.WriteAllBytes(output.TemporaryPath, bytes);
            if (confirmOverwrite)
            {
                output.Commit(cancellationToken);
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(output.TemporaryPath, output.DestinationPath, overwrite: false);
            }

            return bytes.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            destructiveGuard.EnsureOverwriteAllowed(resolvedPath, confirmOverwrite);
            throw ReconcileException.Rejected($"Could not write JSON file to '{target}'.", target);
        }
    }

    private static JsonNode? ReadNode(string path, string target, long maxBytes)
    {
        string fullPath = ToolPaths.RequireAbsolute(path, target);
        if (Directory.Exists(fullPath))
        {
            throw ReconcileException.Rejected($"'{target}' points to a directory, not a JSON file.", target);
        }

        if (!File.Exists(fullPath))
        {
            throw new ReconcileException(
                new ToolError(ErrorCode.MediaNotFound, $"JSON file not found: {fullPath}", target)
            );
        }

        byte[] utf8Bytes;
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.CanSeek && stream.Length > maxBytes)
            {
                throw SizeLimitExceeded(target, maxBytes);
            }

            utf8Bytes = ReadBoundedBytes(stream, target, maxBytes);
        }
        catch (ReconcileException)
        {
            throw;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ReconcileException(
                new ToolError(ErrorCode.MediaNotFound, $"JSON file not found: {fullPath}", target)
            );
        }
        catch (UnauthorizedAccessException)
        {
            throw ReconcileException.Rejected($"Access denied reading '{target}'.", target);
        }
        catch (IOException)
        {
            throw ReconcileException.Rejected($"Could not read JSON file for '{target}'.", target);
        }

        ReadOnlySpan<byte> payload = StripUtf8Bom(utf8Bytes);
        if (!Utf8.IsValid(payload))
        {
            throw ReconcileException.Rejected($"'{target}' is not valid UTF-8.", target);
        }

        try
        {
            return JsonNode.Parse(payload, nodeOptions: null, s_parseOptions);
        }
        catch (JsonException ex)
        {
            throw ReconcileException.Rejected($"'{target}' does not contain valid JSON: {ex.Message}", target);
        }
    }

    private static byte[] ReadBoundedBytes(Stream stream, string target, long maxBytes)
    {
        int initialCapacity =
            stream.CanSeek && stream.Length is > 0 and <= int.MaxValue
                ? (int)Math.Min(stream.Length, Math.Min(maxBytes, 1024 * 1024))
                : 4096;
        using var buffer = new MemoryStream(initialCapacity);
        byte[] chunk = new byte[81920];
        long total = 0;
        while (true)
        {
            int read = stream.Read(chunk, 0, chunk.Length);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                throw SizeLimitExceeded(target, maxBytes);
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(byte[] bytes)
    {
        return bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsSpan(3)
            : bytes.AsSpan();
    }

    private static ReconcileException SizeLimitExceeded(string target, long maxBytes)
    {
        string limit =
            maxBytes >= 1024 * 1024 && maxBytes % (1024 * 1024) == 0
                ? $"{maxBytes / (1024 * 1024)} MiB"
                : $"{maxBytes} bytes";
        return ReconcileException.Rejected($"'{target}' exceeds the maximum allowed JSON file size ({limit}).", target);
    }
}
