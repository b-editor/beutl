using System.ComponentModel;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record FreezeFrameResponse(IReadOnlyList<string> StillElementIds, IReadOnlyList<string> CreatedElementIds);

public sealed partial class TimelineEditTools
{
    [McpServerTool(Name = "freeze_frame")]
    [Description("Lets the picture of a video stand still from a moment on, as Freeze Frame on the timeline does. With durationSeconds, a still of that length is put in at timeSeconds and everything after it moves back on every layer; the sound linked with the video is silent for as long, and music, titles and groups that go on over the moment last as much longer. Without durationSeconds, the picture stops up to the end of the element, its sound goes on, and nothing moves. The still is the same video at a Speed of 0, so it keeps its place and effects and can be made any length. Returns the elements that stand still, the picture first, and every element that the edit created. One undo step.")]
    public ValueTask<ToolResult<FreezeFrameResponse>> FreezeFrame(
        [Description("ID of an element with a video, from read_document_summary.")]
        string elementId,
        [Description("When the picture stops, in seconds from timeline zero, rounded to the nearest frame. The element must be playing its video then.")]
        double timeSeconds,
        [Description("Length of the still to put in, in seconds, rounded to the nearest frame. Omit to stop the picture up to the end of the element instead.")]
        double? durationSeconds = null,
        CancellationToken cancellationToken = default)
        => EditScene(durationSeconds is null ? CommandNames.FreezeToEnd : CommandNames.InsertFreezeFrame, (scene, history) =>
        {
            Element element = ReadElement(scene, elementId);
            MediaTime at = ReadFrameTime(scene, timeSeconds, nameof(timeSeconds));
            MediaTime? length = durationSeconds is { } seconds ? ReadFrameTime(scene, seconds, nameof(durationSeconds)) : null;
            if (length == MediaTime.Zero)
                throw ReconcileException.Rejected("durationSeconds must be at least one frame.", nameof(durationSeconds));
            if (scene.IsElementLocked(element)) throw LockedEdit(scene, element);
            if (!FreezeFrameService.CanFreeze(scene, element, at))
            {
                throw ReconcileException.Rejected(
                    "The element plays no video at that time, or stands still there already.", nameof(timeSeconds),
                    "Pass an element with a video and a time inside it, in seconds from timeline zero.");
            }

            HashSet<Element> before = [.. scene.Children];
            var service = new FreezeFrameService(history, configuration.EditorConfig, decoders);
            IReadOnlyList<Element> stills = length is { } inserted
                ? service.Insert(scene, element, at, inserted)
                    ?? throw new ReconcileException(new ToolError(ErrorCode.ValidationRejected,
                        "A locked element or layer keeps what comes after that moment from moving back.", elementId,
                        "Ask the user to unlock it, or omit durationSeconds to stop the picture without moving anything."))
                : [service.FreezeToEnd(scene, element, at)];
            return new FreezeFrameResponse(ElementIds(stills), ElementIds(scene.Children.Where(child => !before.Contains(child))));
        }, cancellationToken);
}
