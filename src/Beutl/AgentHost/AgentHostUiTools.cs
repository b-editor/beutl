using System.ComponentModel;
using System.Text.Json;
using Beutl.Agents;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tools;
using ModelContextProtocol.Server;

namespace Beutl.AgentHost;

public sealed record PresentUiResponse(int UiVersion, JsonElement Surface);

[McpServerToolType]
public sealed class AgentHostUiTools : ToolBase
{
    public const string PresentUiToolName = "present_ui";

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
        + "Actions are discriminated by \"type\": "
        + "\"navigate\" ({type, label, uri: beutl://time|element|object|scene/..., primary?}), "
        + "\"sendPrompt\" ({type, label, prompt, primary?}), or "
        + "\"copy\" ({type, label, text, primary?}).")]
    public ToolResult<PresentUiResponse> PresentUi(
        [Description("Card title shown in the Agent tab.")]
        string title,
        [Description("Root declarative UI node object (must include \"kind\").")]
        JsonElement body,
        [Description("Optional short subtitle shown below the title.")]
        string? subtitle = null,
        [Description("Optional compact badge shown next to the title.")]
        string? badge = null,
        [Description("Optional footer action buttons array.")]
        JsonElement? actions = null,
        [Description("Optional stable identifier for this UI surface. Auto-generated when omitted.")]
        string? surfaceId = null)
        => Execute(() =>
        {
            AgentUiNode? parsedBody;
            try
            {
                parsedBody = AgentUiSurfaceCodec.DeserializeNode(body);
            }
            // A node without "kind" throws NotSupportedException (abstract target), not JsonException.
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                throw Invalid($"Invalid body node JSON: {ex.Message}", nameof(body),
                    "Provide a node object with a supported \"kind\" (stack, text, metrics, callout, actionList, divider, propertyEditor, optionGallery, compare).");
            }

            if (parsedBody is null)
            {
                throw Invalid("body must be a valid declarative UI node object.", nameof(body),
                    "Provide a node object with a supported \"kind\" (stack, text, metrics, callout, actionList, divider, propertyEditor, optionGallery, compare).");
            }

            IReadOnlyList<AgentUiAction>? parsedActions = null;
            if (actions is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } actionsElement)
            {
                if (actionsElement.ValueKind != JsonValueKind.Array)
                    throw Invalid("actions must be a JSON array.", nameof(actions));

                try
                {
                    parsedActions = AgentUiSurfaceCodec.DeserializeActions(actionsElement);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    throw Invalid($"Invalid actions JSON: {ex.Message}", nameof(actions),
                        "Provide action objects with \"type\" set to navigate, sendPrompt, or copy.");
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
                Version: AgentUiSurfaceLimits.CurrentSchemaVersion);

            IReadOnlyList<string> errors = AgentUiSurfaceValidator.Validate(surface);
            if (errors.Count > 0)
            {
                throw Invalid(
                    string.Join(" ", errors),
                    nameof(body),
                    "Fix the reported schema violations and call present_ui again.");
            }

            return new PresentUiResponse(
                AgentUiSurfaceLimits.CurrentSchemaVersion,
                AgentUiSurfaceCodec.ToJsonElement(surface));
        });

    private static Beutl.AgentToolkit.Reconciliation.ReconcileException Invalid(
        string message, string? target = null, string? hint = null)
        => new(new ToolError(ErrorCode.ValidationRejected, message, target, hint));
}
