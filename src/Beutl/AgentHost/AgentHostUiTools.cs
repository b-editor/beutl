using System.ComponentModel;
using System.Text.Json;
using Beutl.Agents;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Tools;
using ModelContextProtocol.Server;

namespace Beutl.AgentHost;

public sealed record PresentUiResponse(int UiVersion, JsonElement Surface);

[McpServerToolType]
public sealed class AgentHostUiTools : ToolBase
{
    public const string PresentUiToolName = "present_ui";
    private const string BodyHint =
        "Provide a node object with a supported \"kind\" (stack, text, metrics, callout, actionList, divider, propertyEditor, optionGallery, compare, easing, form, tool).";

    [McpServerTool(Name = PresentUiToolName, ReadOnly = true)]
    [Description(
        "Presents a declarative native UI card inline in Beutl's Agent tab. "
            + "body is a JSON node discriminated by \"kind\": "
            + "\"stack\" ({kind, orientation?: vertical|horizontal, spacing?, children}), "
            + "\"text\" ({kind, text, tone?: default|secondary|caption|heading}), "
            + "\"metrics\" ({kind, items: [{label, value, detail?}]}), "
            + "\"callout\" ({kind, severity?: info|success|warning|error, title?, message}), "
            + "\"actionList\" ({kind, items: [{title, detail?, badge?, action?}]}), "
            + "\"divider\" ({kind}), "
            + "\"propertyEditor\" ({kind, targets: [{objectId, propertyName, elementId?, sceneId?, label?}]}, at most 8 targets), "
            + "which embeds Beutl's live property editors so the user can fine-tune values the agent just set without another "
            + "turn; objectId/elementId/sceneId are GUIDs of objects in the scene open in this editor and propertyName is the "
            + "property's name as the document reports it (for example Opacity or Width). Edits are ordinary undoable user edits. "
            + "\"optionGallery\" ({kind, options: [{id, title, image, detail?, badge?, action?}]}, 2 to 8 options) shows visual "
            + "candidates side by side, each with an Apply button; id is unique within the card, image is the absolute path of a "
            + "local image file such as a PNG from render_still or render_composition_patch (no URLs or data URIs), and action is "
            + "a navigate or sendPrompt action run on Apply. Without an action, Apply sends the user's selection back to you as a "
            + "prompt naming the option's title and id. The applied option stays marked when the thread is reopened. "
            + "\"compare\" ({kind, before: {image, label?}, after: {image, label?}, mode?: split|sideBySide}) shows two local "
            + "images, such as frames before and after an edit, under a draggable split or side by side. "
            + "\"easing\" ({kind, preset? | spline?: [x1, y1, x2, y2], label?, target?: {objectId, propertyName, elementId?, sceneId?, "
            + "keyFrameIndex? | keyTimeSeconds?}}) draws an easing curve. Give exactly one of preset, a bare easing type name such as "
            + "LinearEasing, HoldEasing, SineEaseOut, CubicEaseInOut, BackEaseOut, ElasticEaseOut or BounceEaseOut (the names the "
            + "keyframe shorthand takes; easings that extensions add are not accepted), or spline, the control points of a cubic "
            + "Bezier with x1 and x2 between 0 and 1. With a "
            + "target naming a keyframe of an animated property (its zero-based position in the property's keyframes, or its key "
            + "time in seconds as the keyframe shorthand gives it), the card edits that keyframe's easing live: the user can pick another "
            + "preset or drag the spline handles as ordinary undoable edits, jump to the keyframe and open the Graph Editor. A "
            + "keyframe's easing shapes the motion from the previous keyframe into it. Give the keyframe's current easing as the "
            + "preset or spline: it is drawn read-only when the keyframe can no longer be edited, such as after it was deleted. "
            + "\"form\" ({kind, fields, submitLabel?, skipLabel?}, 1 to 8 fields, at most one form per card) asks the user for "
            + "structured input: use it instead of a plain question when you need typed values such as numbers, colors, times, "
            + "fonts or picks among visual options, then end your turn without waiting. The answer arrives as the user's next "
            + "message: a short summary and a ```json block keyed by field id, with numbers as numbers, colors as #AARRGGBB, "
            + "durations in seconds, multiple choices as arrays of option ids and unanswered fields as null; a skipped form "
            + "arrives as a short note instead. Each field has {type, id, label, help?, required?} plus by type: "
            + "\"choice\" ({options: [{id, label, detail?, image? | color? | aspect?}], multiple?, default?: option id or ids}, "
            + "2 to 12 options; image is a local image path as in optionGallery, color is #RRGGBB or #AARRGGBB, aspect is a "
            + "ratio chip such as 16:9, 9:16 or 1:1), "
            + "\"number\" ({min, max, step?, unit?, default?}, a slider; unit such as dB, ms or %), "
            + "\"color\" ({default?}), \"palette\" ({default?: [colors], maxColors?: 1 to 12, default 5}), "
            + "\"duration\" ({default?, min?, max?} in seconds; the user types Beutl timecodes such as 00:00:02.50, "
            + "00:00:02:15, 75f or 2.5s at the scene's frame rate), "
            + "\"font\" ({options: [family names], default?}, 2 to 12 families, such as ones list_fonts reports), "
            + "\"toggle\" ({default?: bool}) and \"text\" ({default?, placeholder?, maxLength?: 1 to 1000, default 200}). "
            + "Field ids are unique within the form and start with a letter. Do not ask for passwords or secrets. "
            + "\"tool\" ({kind, toolId, config?, target?: {objectId, elementId?, sceneId?}, followSelection?, label?}, at most 2 "
            + "per card) embeds one of Beutl's tool tabs live in the card, with an Open in tab button that opens it in the dock "
            + "with the same settings. toolId is \"color_scopes\" (config: scopeType waveform|histogram|vectorscope|falseColor|zebra, "
            + "waveformMode luma|rgbOverlay|rgbParade, histogramMode overlay|parade, colorSpace gamma|linear, zebraHighThreshold "
            + "and zebraLowThreshold from 0 to 1), \"audio_visualizer\" (config: mode waveform|spectrum|meter|spectrogram|phaseScope, "
            + "fftSize 256 to 8192, minDecibels -120 to below 0, smoothing 0 to 95, spectrumShape bar|line|filledArea|mirroredBars) or \"color_grading\" (config: wheelMode "
            + "shadowsMidtonesHighlights|liftGammaGainOffset, showAdjustments). Scopes and the audio visualizer show the preview "
            + "as it plays and take no target. color_grading edits a ColorGrading effect: target names it, or an element or "
            + "drawable whose effects hold one, and the card stays on it while the selection changes; followSelection: true "
            + "edits the selected element's instead (give one or both). Its edits are ordinary undoable user edits. Put a "
            + "color_scopes and a color_grading tool in a vertical stack for a color workbench that shows the scopes react "
            + "while the user adjusts. "
            + "Actions are discriminated by \"type\": "
            + "\"navigate\" ({type, label, uri: beutl://time|element|object|scene/..., primary?}), "
            + "\"sendPrompt\" ({type, label, prompt, primary?}), or "
            + "\"copy\" ({type, label, text, primary?})."
    )]
    public ToolResult<PresentUiResponse> PresentUi(
        [Description("Card title shown in the Agent tab.")] string title,
        [Description("Root declarative UI node object (must include \"kind\").")] JsonElement body,
        [Description("Optional short subtitle shown below the title.")] string? subtitle = null,
        [Description("Optional compact badge shown next to the title.")] string? badge = null,
        [Description("Optional footer action buttons array.")] JsonElement? actions = null,
        [Description("Optional stable identifier for this UI surface. Auto-generated when omitted.")]
            string? surfaceId = null
    ) =>
        Execute(() =>
        {
            AgentUiNode? parsedBody;
            try
            {
                parsedBody = AgentUiSurfaceCodec.DeserializeNode(body);
            }
            // A node without "kind" throws NotSupportedException (abstract target), not JsonException.
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                throw ReconcileException.Rejected($"Invalid body node JSON: {ex.Message}", nameof(body), BodyHint);
            }

            if (parsedBody is null)
            {
                throw ReconcileException.Rejected(
                    "body must be a valid declarative UI node object.",
                    nameof(body),
                    BodyHint
                );
            }

            IReadOnlyList<AgentUiAction>? parsedActions = null;
            if (actions is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } actionsElement)
            {
                if (actionsElement.ValueKind != JsonValueKind.Array)
                    throw ReconcileException.Rejected("actions must be a JSON array.", nameof(actions));

                try
                {
                    parsedActions = AgentUiSurfaceCodec.DeserializeActions(actionsElement);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    throw ReconcileException.Rejected(
                        $"Invalid actions JSON: {ex.Message}",
                        nameof(actions),
                        "Provide action objects with \"type\" set to navigate, sendPrompt, or copy."
                    );
                }
            }

            string resolvedId = string.IsNullOrWhiteSpace(surfaceId) ? Guid.NewGuid().ToString("N") : surfaceId.Trim();
            var surface = new AgentUiSurface(
                SurfaceId: resolvedId,
                Title: title,
                Body: parsedBody,
                Subtitle: string.IsNullOrWhiteSpace(subtitle) ? null : subtitle,
                Badge: string.IsNullOrWhiteSpace(badge) ? null : badge,
                Actions: parsedActions is { Count: > 0 } ? parsedActions : null,
                Version: AgentUiSurfaceLimits.CurrentSchemaVersion
            );

            IReadOnlyList<string> errors = AgentUiSurfaceValidator.Validate(surface);
            if (errors.Count > 0)
            {
                throw ReconcileException.Rejected(
                    string.Join(" ", errors),
                    nameof(body),
                    "Fix the reported schema violations and call present_ui again."
                );
            }

            return new PresentUiResponse(
                AgentUiSurfaceLimits.CurrentSchemaVersion,
                AgentUiSurfaceCodec.ToJsonElement(surface)
            );
        });
}
