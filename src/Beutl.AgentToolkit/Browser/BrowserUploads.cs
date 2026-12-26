using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Reconciliation;

namespace Beutl.AgentToolkit.Browser;

// Sends files into a page in parts, as arguments of the page script. All of it goes to the site the user was asked about,
// and to the document that took the first part.
internal static class BrowserUploads
{
    internal const int MaxFiles = 20;

    // Each part is text in a script, and the page holds all of them in memory.
    internal const long MaxBytes = 100L * 1024 * 1024;

    private const int PartBytes = 1024 * 1024;

    private static readonly Dictionary<string, string> s_types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp4"] = "video/mp4",
        [".m4v"] = "video/x-m4v",
        [".mov"] = "video/quicktime",
        [".webm"] = "video/webm",
        [".mkv"] = "video/x-matroska",
        [".avi"] = "video/x-msvideo",
        [".mp3"] = "audio/mpeg",
        [".m4a"] = "audio/mp4",
        [".wav"] = "audio/wav",
        [".flac"] = "audio/flac",
        [".aac"] = "audio/aac",
        [".opus"] = "audio/ogg",
        [".ogg"] = "audio/ogg",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".avif"] = "image/avif",
        [".bmp"] = "image/bmp",
        [".svg"] = "image/svg+xml",
        [".pdf"] = "application/pdf",
        [".zip"] = "application/zip",
        [".json"] = "application/json",
        [".txt"] = "text/plain",
        [".csv"] = "text/csv",
        [".srt"] = "application/x-subrip",
        [".vtt"] = "text/vtt",
    };

    internal static async ValueTask<BrowserScriptAnswer> SendAsync(
        IBrowserPage page,
        string elementRef,
        string site,
        IReadOnlyList<BrowserUpload> files,
        CancellationToken cancellationToken
    )
    {
        string run = Guid.NewGuid().ToString("N");
        var names = new JsonArray(
            files
                .Select(file =>
                    (JsonNode)
                        new JsonObject
                        {
                            ["name"] = file.Name,
                            ["type"] = s_types.GetValueOrDefault(Path.GetExtension(file.Name), ""),
                        }
                )
                .ToArray()
        );
        await BrowserFrames
            .CallAsync(
                page,
                "uploadPart",
                new JsonObject
                {
                    ["ref"] = elementRef,
                    ["run"] = run,
                    ["first"] = true,
                    ["files"] = names,
                },
                cancellationToken,
                site
            )
            .ConfigureAwait(false);

        byte[] buffer = new byte[PartBytes];
        for (int index = 0; index < files.Count; index++)
        {
            long left = files[index].Length;
            while (left > 0)
            {
                int read = await files[index]
                    .Content.ReadAtLeastAsync(
                        buffer.AsMemory(0, (int)Math.Min(left, buffer.Length)),
                        (int)Math.Min(left, buffer.Length),
                        false,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (read == 0)
                    throw ReconcileException.Rejected(
                        $"'{files[index].Name}' became shorter while it was read.",
                        "paths"
                    );
                left -= read;
                await BrowserFrames
                    .CallAsync(
                        page,
                        "uploadPart",
                        new JsonObject
                        {
                            ["ref"] = elementRef,
                            ["run"] = run,
                            ["index"] = index,
                            ["data"] = Convert.ToBase64String(buffer, 0, read),
                        },
                        cancellationToken,
                        site
                    )
                    .ConfigureAwait(false);
            }
        }

        return await BrowserFrames
            .CallAsync(
                page,
                "uploadEnd",
                new JsonObject { ["ref"] = elementRef, ["run"] = run },
                cancellationToken,
                site
            )
            .ConfigureAwait(false);
    }
}
