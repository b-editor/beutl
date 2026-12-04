using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;

namespace Beutl.AgentToolkit.Browser;

/// <summary>What the page script answered, and the address of the frame it ran in, or null for the page itself.</summary>
internal readonly record struct BrowserScriptAnswer(JsonElement Result, string? Frame);

// Runs an operation of the page script where its target is. The script in the page cannot reach into a frame of another
// site: it answers where that frame is, and the host runs the script in the frame itself. The page never carries the
// call or its answer, since it could read along.
internal static class BrowserFrames
{
    // Frames within frames, each of another site than the one around it.
    private const int MaxDepth = 8;

    private static readonly TimeSpan s_probeTimeout = TimeSpan.FromSeconds(2);

    internal static async ValueTask<BrowserScriptAnswer> CallAsync(
        IBrowserPage page, string operation, JsonObject arguments, CancellationToken cancellationToken)
    {
        Frame? frame = null;
        if (arguments["ref"]?.GetValue<string>() is ['f', ..] elementRef)
        {
            frame = await FindAsync(page, probe => probe.HasRef, elementRef, cancellationToken).ConfigureAwait(false)
                ?? throw new ReconcileException(new ToolError(
                    ErrorCode.StaleHandle, $"Element {elementRef} is no longer on the page.", "ref",
                    "Its frame may have gone to another address. Call browser_read_page with the ref of the frame again."));
        }

        for (int depth = 0; ; depth++)
        {
            IBrowserScriptTarget target = frame?.Target ?? page;
            JsonElement result = BrowserPageScript.Parse(await target
                .RunScriptAsync(BrowserPageScript.Call(operation, arguments, frame?.Host ?? page.Host), cancellationToken).ConfigureAwait(false));
            if (!result.TryGetProperty("frame", out JsonElement place) || place.ValueKind != JsonValueKind.Object || depth == MaxDepth)
                return new BrowserScriptAnswer(result, frame?.Url);

            int[] path = place.GetProperty("path").EnumerateArray().Select(index => index.GetInt32()).ToArray();
            frame = await FindAsync(page, probe => probe.Path.AsSpan().SequenceEqual(path), null, cancellationToken).ConfigureAwait(false)
                ?? throw new ReconcileException(new ToolError(
                    ErrorCode.BrowserUnavailable, "The frame cannot be reached. It may still be loading.", "ref",
                    "Try again in a moment, or navigate to the src of the frame and work there."));
            arguments = (JsonObject)arguments.DeepClone();
            arguments.Remove("ref");
            arguments.Remove("x");
            arguments.Remove("y");
            if (place.GetProperty("x") is { ValueKind: JsonValueKind.Number } x && place.GetProperty("y") is { ValueKind: JsonValueKind.Number } y)
            {
                arguments["x"] = x.GetDouble();
                arguments["y"] = y.GetDouble();
            }
        }
    }

    private static async ValueTask<Frame?> FindAsync(
        IBrowserPage page, Func<Frame, bool> isWanted, string? elementRef, CancellationToken cancellationToken)
    {
        IReadOnlyList<IBrowserScriptTarget> frames = await page.ListFramesAsync(cancellationToken).ConfigureAwait(false);
        string script = BrowserPageScript.FrameProbe(elementRef);
        using var probing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probing.CancelAfter(s_probeTimeout);
        Frame?[] probes = await Task.WhenAll(frames.Select(ProbeAsync)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return probes.LastOrDefault(frame => frame is not null && isWanted(frame));

        async Task<Frame?> ProbeAsync(IBrowserScriptTarget target)
        {
            try
            {
                string? raw = await target.RunScriptAsync(script, probing.Token).ConfigureAwait(false);
                return BrowserPageScript.TryParse(raw, out JsonElement probe)
                    ? new Frame(
                        target, probe.GetProperty("host").GetString()!, probe.GetProperty("url").GetString()!,
                        probe.GetProperty("path").EnumerateArray().Select(index => index.GetInt32()).ToArray(),
                        probe.GetProperty("hasRef").GetBoolean())
                    : null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // One of a page that has been left.
                return null;
            }
        }
    }

    private sealed record Frame(IBrowserScriptTarget Target, string Host, string Url, int[] Path, bool HasRef);
}
