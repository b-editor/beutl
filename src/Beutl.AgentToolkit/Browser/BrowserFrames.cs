using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;

namespace Beutl.AgentToolkit.Browser;

/// <summary>What the page script answered, the address of the frame it ran in, or null for the page itself, and its site.</summary>
internal readonly record struct BrowserScriptAnswer(JsonElement Result, string? Frame, string Host)
{
    internal void Deconstruct(out JsonElement result, out string? frame) => (result, frame) = (Result, Frame);
}

// Runs an operation of the page script where its target is. The script in the page cannot reach into a frame of another
// site: it answers where that frame is, and the host runs the script in the frame itself. The page never carries the
// call or its answer, since it could read along.
//
// The frames of a page do not trust each other, so none may pass for another. A ref carries the ID the host gave the
// frame, and where a frame is in the page comes from FrameProbe, which a page cannot make lie.
internal static partial class BrowserFrames
{
    // Frames within frames, each of another site than the one around it.
    private const int MaxDepth = 8;

    private static readonly TimeSpan s_probeTimeout = TimeSpan.FromSeconds(2);

    // Whether a ref names an element in a frame of another site.
    internal static bool IsInFrame(string elementRef) => FrameRef().IsMatch(elementRef);

    // site is the one the call is for, when it was settled earlier. A frame that has gone to another by now gets nothing.
    internal static async ValueTask<BrowserScriptAnswer> CallAsync(
        IBrowserPage page,
        string operation,
        JsonObject arguments,
        CancellationToken cancellationToken,
        string? site = null
    )
    {
        Frame? frame = null;
        string? elementRef = arguments["ref"]?.GetValue<string>();
        if (elementRef is not null && FrameRef().Match(elementRef) is { Success: true } match)
        {
            int id = int.TryParse(
                match.Groups[1].ValueSpan,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int parsed
            )
                ? parsed
                : 0;
            frame = await FindAsync(page, known => known.Id == id, _ => true, cancellationToken).ConfigureAwait(false)
                ?? throw new ReconcileException(
                    new ToolError(
                        ErrorCode.StaleHandle,
                        $"Element {elementRef} is no longer on the page.",
                        "ref",
                        "Its frame is gone. Call browser_read_page to see what the page shows now."
                    )
                );
        }

        for (int depth = 0; ; depth++)
        {
            // The script checks this too. Here, what it carries is not even sent.
            if (site is not null && site != (frame?.Host ?? page.Host))
            {
                throw new ReconcileException(
                    new ToolError(
                        ErrorCode.BrowserPageChanged,
                        $"The frame no longer shows {site}.",
                        "ref",
                        "Call browser_read_page to see what it shows now."
                    )
                );
            }

            if (frame is not null)
            {
                arguments["frameId"] = frame.Target.Id;
                // An answer chosen for a dialog is for the next action, which is this one, though it is not given here.
                if (operation is "click" or "hover" or "type" or "pressKey" or "uploadEnd")
                    await page.RunScriptAsync(BrowserPageScript.Call("forgetAnswer", [], page.Host), cancellationToken)
                        .ConfigureAwait(false);
            }

            IBrowserScriptTarget target = frame is null ? page : frame.Target;
            JsonElement result = BrowserPageScript.Parse(
                await target
                    .RunScriptAsync(
                        BrowserPageScript.Call(operation, arguments, site ?? frame?.Host ?? page.Host),
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            );
            if (!result.TryGetProperty("frame", out JsonElement place) || place.ValueKind != JsonValueKind.Object)
                return new BrowserScriptAnswer(result, frame?.Url, frame?.Host ?? page.Host);
            // A page could answer this for anything. What is done to one of its elements must not end up in another site, and
            // it can only hand on to a frame inside itself.
            bool byPoint = arguments.ContainsKey("x");
            string path = string.Join(
                ',',
                place.GetProperty("path").EnumerateArray().Select(index => index.GetInt32())
            );
            if (
                depth == MaxDepth
                || (
                    arguments.ContainsKey("ref")
                    && operation
                        is "click"
                            or "hover"
                            or "type"
                            or "fill"
                            or "pressKey"
                            or "uploadTarget"
                            or "uploadPart"
                            or "uploadEnd"
                )
                || (frame is not null && !path.StartsWith(frame.Path + ",", StringComparison.Ordinal))
            )
            {
                throw new ReconcileException(
                    new ToolError(ErrorCode.BrowserScriptFailed, "The page gave no usable answer.")
                );
            }

            frame = await FindAsync(page, _ => true, probe => probe.Path == path, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new ReconcileException(
                    new ToolError(
                        ErrorCode.BrowserUnavailable,
                        "The frame cannot be reached. It may still be loading.",
                        "ref",
                        "Try again in a moment, or navigate to the src of the frame and work there."
                    )
                );
            arguments = (JsonObject)arguments.DeepClone();
            arguments.Remove("ref");
            arguments.Remove("x");
            arguments.Remove("y");
            if (byPoint)
            {
                arguments["x"] = place.GetProperty("x").GetDouble();
                arguments["y"] = place.GetProperty("y").GetDouble();
            }
        }
    }

    private static async ValueTask<Frame?> FindAsync(
        IBrowserPage page,
        Func<IBrowserFrame, bool> isCandidate,
        Func<Frame, bool> isWanted,
        CancellationToken cancellationToken
    )
    {
        IReadOnlyList<IBrowserFrame> frames = await page.ListFramesAsync(cancellationToken).ConfigureAwait(false);
        using var probing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probing.CancelAfter(s_probeTimeout);
        Frame?[] probes = await Task.WhenAll(frames.Where(isCandidate).Select(ProbeAsync)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return probes.LastOrDefault(frame => frame is not null && isWanted(frame));

        async Task<Frame?> ProbeAsync(IBrowserFrame target)
        {
            try
            {
                string? raw = await target
                    .RunScriptAsync(BrowserPageScript.FrameProbe, probing.Token)
                    .ConfigureAwait(false);
                return BrowserPageScript.ReadFrameProbe(raw) is { } probe
                    ? new Frame(target, probe.Path, probe.Host, probe.Url)
                    : null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // One of a page that has been left.
                return null;
            }
        }
    }

    // f, the frame's ID, and the ref in the frame.
    [GeneratedRegex(@"^f(\d{1,9})e\d+[a-z]{3}$", RegexOptions.CultureInvariant)]
    private static partial Regex FrameRef();

    private sealed record Frame(IBrowserFrame Target, string Path, string Host, string Url);
}
