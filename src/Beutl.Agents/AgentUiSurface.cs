using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Beutl.Agents;

public static class AgentUiSurfaceLimits
{
    // present_ui writes only CurrentSchemaVersion. Persisted surfaces from MinSupportedSchemaVersion up to it are still
    // read, through AgentUiSurfaceMigrations, so a schema bump does not drop the cards of existing threads.
    public const int CurrentSchemaVersion = 1;
    public const int MinSupportedSchemaVersion = 1;
    public const int MaxDepth = 8;
    public const int MaxNodeCount = 64;
    public const int MaxActionCount = 16;
    public const int MaxListItems = 50;
    public const int MaxTitleLength = 200;
    public const int MaxTextLength = 4000;
    public const int MaxPromptLength = 4000;
    public const int MaxPropertyEditorTargets = 8;
    public const int MinGalleryOptions = 2;
    public const int MaxGalleryOptions = 8;
    public const int MaxKeyFrameIndex = 9999;
    public const double MaxKeyTimeSeconds = 86400;
    // The control points of an easing spline may overshoot, but not so far that the curve leaves any useful plot.
    public const double MaxEasingSplineMagnitude = 10;
}

// Bare type names of the easings Beutl ships in Beutl.Animation.Easings, the same names apply_edit's keyframe shorthand
// takes. SplineEasing is not a preset: an easing card gives its control points instead.
public static class AgentUiEasingPresets
{
    private static readonly HashSet<string> s_names = new(StringComparer.Ordinal)
    {
        "LinearEasing",
        "HoldEasing",
        "SineEaseIn", "SineEaseOut", "SineEaseInOut",
        "QuadraticEaseIn", "QuadraticEaseOut", "QuadraticEaseInOut",
        "CubicEaseIn", "CubicEaseOut", "CubicEaseInOut",
        "QuarticEaseIn", "QuarticEaseOut", "QuarticEaseInOut",
        "QuinticEaseIn", "QuinticEaseOut", "QuinticEaseInOut",
        "ExponentialEaseIn", "ExponentialEaseOut", "ExponentialEaseInOut",
        "CircularEaseIn", "CircularEaseOut", "CircularEaseInOut",
        "BackEaseIn", "BackEaseOut", "BackEaseInOut",
        "ElasticEaseIn", "ElasticEaseOut", "ElasticEaseInOut",
        "BounceEaseIn", "BounceEaseOut", "BounceEaseInOut",
    };

    public static IReadOnlyCollection<string> Names => s_names;

    public static bool IsKnown(string? name) => name is not null && s_names.Contains(name);
}

public enum AgentUiOrientation
{
    Vertical,
    Horizontal
}

public enum AgentUiTextTone
{
    Default,
    Secondary,
    Caption,
    Heading
}

public enum AgentUiSeverity
{
    Info,
    Success,
    Warning,
    Error
}

public enum AgentUiCompareMode
{
    Split,
    SideBySide
}

public sealed record AgentUiSurface(
    string SurfaceId,
    string Title,
    AgentUiNode Body,
    string? Subtitle = null,
    string? Badge = null,
    IReadOnlyList<AgentUiAction>? Actions = null,
    int Version = AgentUiSurfaceLimits.CurrentSchemaVersion);

// Extension point for upcoming Generative UI sub-issues (#4819 toolTab).
// New node kinds register a JsonDerivedType here and a renderer in AgentUiNodeRenderer.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(AgentUiStackNode), "stack")]
[JsonDerivedType(typeof(AgentUiTextNode), "text")]
[JsonDerivedType(typeof(AgentUiMetricListNode), "metrics")]
[JsonDerivedType(typeof(AgentUiCalloutNode), "callout")]
[JsonDerivedType(typeof(AgentUiActionListNode), "actionList")]
[JsonDerivedType(typeof(AgentUiDividerNode), "divider")]
[JsonDerivedType(typeof(AgentUiPropertyEditorNode), "propertyEditor")]
[JsonDerivedType(typeof(AgentUiOptionGalleryNode), "optionGallery")]
[JsonDerivedType(typeof(AgentUiCompareNode), "compare")]
[JsonDerivedType(typeof(AgentUiEasingNode), "easing")]
public abstract record AgentUiNode;

public sealed record AgentUiStackNode(
    IReadOnlyList<AgentUiNode> Children,
    AgentUiOrientation Orientation = AgentUiOrientation.Vertical,
    double Spacing = 8) : AgentUiNode;

public sealed record AgentUiTextNode(
    string Text,
    AgentUiTextTone Tone = AgentUiTextTone.Default) : AgentUiNode;

public sealed record AgentUiMetricItem(
    string Label,
    string Value,
    string? Detail = null);

public sealed record AgentUiMetricListNode(
    IReadOnlyList<AgentUiMetricItem> Items) : AgentUiNode;

public sealed record AgentUiCalloutNode(
    string Message,
    AgentUiSeverity Severity = AgentUiSeverity.Info,
    string? Title = null) : AgentUiNode;

public sealed record AgentUiActionListItem(
    string Title,
    string? Detail = null,
    string? Badge = null,
    AgentUiAction? Action = null);

public sealed record AgentUiActionListNode(
    IReadOnlyList<AgentUiActionListItem> Items) : AgentUiNode;

public sealed record AgentUiDividerNode() : AgentUiNode;

// One property of a live scene object. Only these ids and names are stored; the editor binds to the object again
// whenever the card is shown.
public sealed record AgentUiPropertyTarget(
    string ObjectId,
    string PropertyName,
    string? ElementId = null,
    string? SceneId = null,
    string? Label = null);

// Embeds Beutl's own property editors for a few properties of objects in the open scene.
public sealed record AgentUiPropertyEditorNode(
    IReadOnlyList<AgentUiPropertyTarget> Targets) : AgentUiNode;

// One candidate of an optionGallery. Image is a local image file, such as a PNG that render_still wrote: an absolute path,
// a file:// URI, or a path relative to the project directory. Id is unique within the surface and is what the thread
// stores once the option is applied. Action runs when the user applies the option; without one, applying sends the
// selection back to the agent as a prompt.
public sealed record AgentUiOption(
    string Id,
    string Title,
    string Image,
    string? Detail = null,
    string? Badge = null,
    AgentUiAction? Action = null);

// Two to eight visual candidates side by side, each with its own Apply button. The applied option stays marked.
public sealed record AgentUiOptionGalleryNode(
    IReadOnlyList<AgentUiOption> Options) : AgentUiNode;

public sealed record AgentUiCompareImage(
    string Image,
    string? Label = null);

// Before/after comparison of two local images, with a draggable split or the two images side by side.
public sealed record AgentUiCompareNode(
    AgentUiCompareImage Before,
    AgentUiCompareImage After,
    AgentUiCompareMode Mode = AgentUiCompareMode.Split) : AgentUiNode;

// The keyframe of an animated property whose easing an easing card edits, found by its position in the property's keyframes
// or by its key time as the document reports it. Only these ids, the name and the number are stored.
public sealed record AgentUiEasingTarget(
    string ObjectId,
    string PropertyName,
    string? ElementId = null,
    string? SceneId = null,
    int? KeyFrameIndex = null,
    double? KeyTimeSeconds = null);

// An easing curve: a preset name or the control points [x1, y1, x2, y2] of a spline. The curve is what the card draws
// whenever it cannot edit the target's keyframe live, so it should be the easing that keyframe had when the card was made.
public sealed record AgentUiEasingNode(
    string? Preset = null,
    IReadOnlyList<double>? Spline = null,
    AgentUiEasingTarget? Target = null,
    string? Label = null) : AgentUiNode;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(AgentUiNavigateAction), "navigate")]
[JsonDerivedType(typeof(AgentUiPromptAction), "sendPrompt")]
[JsonDerivedType(typeof(AgentUiCopyAction), "copy")]
public abstract record AgentUiAction(string Label, bool Primary = false);

public sealed record AgentUiNavigateAction(string Label, string Uri, bool Primary = false)
    : AgentUiAction(Label, Primary);

public sealed record AgentUiPromptAction(string Label, string Prompt, bool Primary = false)
    : AgentUiAction(Label, Primary);

public sealed record AgentUiCopyAction(string Label, string Text, bool Primary = false)
    : AgentUiAction(Label, Primary);

public static class AgentUiSurfaceValidator
{
    public static IReadOnlyList<string> Validate(AgentUiSurface? surface)
    {
        var errors = new List<string>();
        if (surface is null)
        {
            errors.Add("Surface is required.");
            return errors;
        }

        if (surface.Version != AgentUiSurfaceLimits.CurrentSchemaVersion)
            errors.Add($"Unsupported uiVersion '{surface.Version}'. Expected {AgentUiSurfaceLimits.CurrentSchemaVersion}.");

        if (string.IsNullOrWhiteSpace(surface.SurfaceId))
            errors.Add("surfaceId must not be empty.");
        else if (surface.SurfaceId.Length > AgentUiSurfaceLimits.MaxTitleLength)
            errors.Add($"surfaceId exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");

        if (string.IsNullOrWhiteSpace(surface.Title))
            errors.Add("title must not be empty.");
        else if (surface.Title.Length > AgentUiSurfaceLimits.MaxTitleLength)
            errors.Add($"title exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");

        if (surface.Subtitle is { Length: > AgentUiSurfaceLimits.MaxTextLength })
            errors.Add($"subtitle exceeds {AgentUiSurfaceLimits.MaxTextLength} characters.");

        if (surface.Badge is { Length: > 64 })
            errors.Add("badge exceeds 64 characters.");

        var state = new ValidationState();
        if (surface.Body is null)
            errors.Add("body is required.");
        else
            ValidateNode(surface.Body, "body", 0, state, errors);

        if (surface.Actions is { } actions)
        {
            if (actions.Count > AgentUiSurfaceLimits.MaxActionCount)
                errors.Add($"actions exceeds maximum of {AgentUiSurfaceLimits.MaxActionCount} items.");
            for (int i = 0; i < actions.Count; i++)
                ValidateAction(actions[i], $"actions[{i}]", state, errors);
        }

        return errors;
    }

    public static bool IsSafeNavigationUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
            return false;
        if (!string.Equals(uri.Scheme, "beutl", StringComparison.OrdinalIgnoreCase))
            return false;
        if (uri.UserInfo.Length != 0 || !uri.IsDefaultPort || uri.Fragment.Length != 0 || uri.AbsolutePath.Length < 2)
            return false;
        return uri.Host is "time" or "element" or "object" or "scene";
    }

    private static void ValidateNode(AgentUiNode? node, string path, int depth, ValidationState state, List<string> errors)
    {
        if (node is null)
        {
            errors.Add($"{path} must not be null.");
            return;
        }

        if (depth > AgentUiSurfaceLimits.MaxDepth)
        {
            errors.Add($"{path} exceeds maximum nesting depth of {AgentUiSurfaceLimits.MaxDepth}.");
            return;
        }

        state.NodeCount++;
        if (state.NodeCount > AgentUiSurfaceLimits.MaxNodeCount)
        {
            if (!state.ReportedNodeLimit)
            {
                state.ReportedNodeLimit = true;
                errors.Add($"Surface exceeds maximum of {AgentUiSurfaceLimits.MaxNodeCount} nodes.");
            }
            return;
        }

        switch (node)
        {
            case AgentUiStackNode stack:
                if (stack.Children is null)
                {
                    errors.Add($"{path}.children is required.");
                    break;
                }
                if (stack.Spacing < 0 || stack.Spacing > 64 || !double.IsFinite(stack.Spacing))
                    errors.Add($"{path}.spacing must be between 0 and 64.");
                for (int i = 0; i < stack.Children.Count; i++)
                    ValidateNode(stack.Children[i], $"{path}.children[{i}]", depth + 1, state, errors);
                break;

            case AgentUiTextNode text:
                if (string.IsNullOrWhiteSpace(text.Text))
                    errors.Add($"{path}.text must not be empty.");
                else if (text.Text.Length > AgentUiSurfaceLimits.MaxTextLength)
                    errors.Add($"{path}.text exceeds {AgentUiSurfaceLimits.MaxTextLength} characters.");
                break;

            case AgentUiMetricListNode metrics:
                if (metrics.Items is null || metrics.Items.Count == 0)
                {
                    errors.Add($"{path}.items must contain at least one metric.");
                    break;
                }
                if (metrics.Items.Count > AgentUiSurfaceLimits.MaxListItems)
                    errors.Add($"{path}.items exceeds maximum of {AgentUiSurfaceLimits.MaxListItems} items.");
                for (int i = 0; i < metrics.Items.Count; i++)
                {
                    var item = metrics.Items[i];
                    if (item is null)
                    {
                        errors.Add($"{path}.items[{i}] must not be null.");
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(item.Label))
                        errors.Add($"{path}.items[{i}].label must not be empty.");
                    else if (item.Label.Length > AgentUiSurfaceLimits.MaxTitleLength)
                        errors.Add($"{path}.items[{i}].label exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");
                    if (string.IsNullOrWhiteSpace(item.Value))
                        errors.Add($"{path}.items[{i}].value must not be empty.");
                    else if (item.Value.Length > AgentUiSurfaceLimits.MaxTextLength)
                        errors.Add($"{path}.items[{i}].value exceeds {AgentUiSurfaceLimits.MaxTextLength} characters.");
                    if (item.Detail is { Length: > AgentUiSurfaceLimits.MaxTextLength })
                        errors.Add($"{path}.items[{i}].detail exceeds {AgentUiSurfaceLimits.MaxTextLength} characters.");
                }
                break;

            case AgentUiCalloutNode callout:
                if (string.IsNullOrWhiteSpace(callout.Message))
                    errors.Add($"{path}.message must not be empty.");
                else if (callout.Message.Length > AgentUiSurfaceLimits.MaxTextLength)
                    errors.Add($"{path}.message exceeds {AgentUiSurfaceLimits.MaxTextLength} characters.");
                if (callout.Title is { Length: > AgentUiSurfaceLimits.MaxTitleLength })
                    errors.Add($"{path}.title exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");
                break;

            case AgentUiActionListNode list:
                if (list.Items is null)
                {
                    errors.Add($"{path}.items is required.");
                    break;
                }
                if (list.Items.Count > AgentUiSurfaceLimits.MaxListItems)
                    errors.Add($"{path}.items exceeds maximum of {AgentUiSurfaceLimits.MaxListItems} items.");
                for (int i = 0; i < list.Items.Count; i++)
                {
                    var item = list.Items[i];
                    if (item is null)
                    {
                        errors.Add($"{path}.items[{i}] must not be null.");
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(item.Title))
                        errors.Add($"{path}.items[{i}].title must not be empty.");
                    else if (item.Title.Length > AgentUiSurfaceLimits.MaxTitleLength)
                        errors.Add($"{path}.items[{i}].title exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");
                    if (item.Detail is { Length: > AgentUiSurfaceLimits.MaxTextLength })
                        errors.Add($"{path}.items[{i}].detail exceeds {AgentUiSurfaceLimits.MaxTextLength} characters.");
                    if (item.Badge is { Length: > AgentUiSurfaceLimits.MaxTitleLength })
                        errors.Add($"{path}.items[{i}].badge exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");
                    if (item.Action is { } itemAction)
                        ValidateAction(itemAction, $"{path}.items[{i}].action", state, errors);
                }
                break;

            case AgentUiDividerNode:
                break;

            case AgentUiPropertyEditorNode editor:
                ValidatePropertyEditor(editor, path, errors);
                break;

            case AgentUiOptionGalleryNode gallery:
                ValidateOptionGallery(gallery, path, state, errors);
                break;

            case AgentUiCompareNode compare:
                ValidateCompareImage(compare.Before, $"{path}.before", errors);
                ValidateCompareImage(compare.After, $"{path}.after", errors);
                break;

            case AgentUiEasingNode easing:
                ValidateEasing(easing, path, errors);
                break;

            default:
                errors.Add($"{path} uses an unsupported node type '{node.GetType().Name}'.");
                break;
        }
    }

    private static void ValidatePropertyEditor(AgentUiPropertyEditorNode editor, string path, List<string> errors)
    {
        if (editor.Targets is null || editor.Targets.Count == 0)
        {
            errors.Add($"{path}.targets must contain at least one target.");
            return;
        }
        if (editor.Targets.Count > AgentUiSurfaceLimits.MaxPropertyEditorTargets)
            errors.Add($"{path}.targets exceeds maximum of {AgentUiSurfaceLimits.MaxPropertyEditorTargets} items.");

        for (int i = 0; i < editor.Targets.Count; i++)
        {
            string itemPath = $"{path}.targets[{i}]";
            AgentUiPropertyTarget? target = editor.Targets[i];
            if (target is null)
            {
                errors.Add($"{itemPath} must not be null.");
                continue;
            }

            if (!IsId(target.ObjectId))
                errors.Add($"{itemPath}.objectId must be a non-empty GUID.");
            if (target.ElementId is not null && !IsId(target.ElementId))
                errors.Add($"{itemPath}.elementId must be a non-empty GUID.");
            if (target.SceneId is not null && !IsId(target.SceneId))
                errors.Add($"{itemPath}.sceneId must be a non-empty GUID.");

            if (string.IsNullOrWhiteSpace(target.PropertyName))
                errors.Add($"{itemPath}.propertyName must not be empty.");
            else if (target.PropertyName.Length > AgentUiSurfaceLimits.MaxTitleLength)
                errors.Add($"{itemPath}.propertyName exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");
            else if (!IsPropertyName(target.PropertyName))
                errors.Add($"{itemPath}.propertyName must be a property name such as \"Opacity\".");

            if (target.Label is not null && string.IsNullOrWhiteSpace(target.Label))
                errors.Add($"{itemPath}.label must not be blank.");
            else if (target.Label is { Length: > AgentUiSurfaceLimits.MaxTitleLength })
                errors.Add($"{itemPath}.label exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");
        }
    }

    private static void ValidateOptionGallery(AgentUiOptionGalleryNode gallery, string path, ValidationState state, List<string> errors)
    {
        if (gallery.Options is null || gallery.Options.Count < AgentUiSurfaceLimits.MinGalleryOptions)
        {
            errors.Add($"{path}.options must contain at least {AgentUiSurfaceLimits.MinGalleryOptions} options.");
            return;
        }
        if (gallery.Options.Count > AgentUiSurfaceLimits.MaxGalleryOptions)
            errors.Add($"{path}.options exceeds maximum of {AgentUiSurfaceLimits.MaxGalleryOptions} items.");

        for (int i = 0; i < gallery.Options.Count; i++)
        {
            string itemPath = $"{path}.options[{i}]";
            AgentUiOption? option = gallery.Options[i];
            if (option is null)
            {
                errors.Add($"{itemPath} must not be null.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(option.Id))
                errors.Add($"{itemPath}.id must not be empty.");
            else if (option.Id.Length > AgentUiSurfaceLimits.MaxTitleLength)
                errors.Add($"{itemPath}.id exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");
            else if (!state.OptionIds.Add(option.Id))
                errors.Add($"{itemPath}.id '{option.Id}' is used by another option; option ids must be unique within the surface.");

            if (string.IsNullOrWhiteSpace(option.Title))
                errors.Add($"{itemPath}.title must not be empty.");
            else if (option.Title.Length > AgentUiSurfaceLimits.MaxTitleLength)
                errors.Add($"{itemPath}.title exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");
            if (option.Detail is { Length: > AgentUiSurfaceLimits.MaxTextLength })
                errors.Add($"{itemPath}.detail exceeds {AgentUiSurfaceLimits.MaxTextLength} characters.");
            if (option.Badge is { Length: > 64 })
                errors.Add($"{itemPath}.badge exceeds 64 characters.");

            ValidateImage(option.Image, $"{itemPath}.image", errors);

            if (option.Action is AgentUiCopyAction)
                errors.Add($"{itemPath}.action must be a navigate or sendPrompt action.");
            else if (option.Action is { } action)
                ValidateAction(action, $"{itemPath}.action", state, errors);
        }
    }

    private static void ValidateEasing(AgentUiEasingNode easing, string path, List<string> errors)
    {
        if (easing.Preset is null && easing.Spline is null)
            errors.Add($"{path} must give the curve as a preset or a spline.");
        else if (easing.Preset is not null && easing.Spline is not null)
            errors.Add($"{path} must give either a preset or a spline, not both.");

        if (easing.Preset is { } preset && !AgentUiEasingPresets.IsKnown(preset))
        {
            errors.Add($"{path}.preset '{(preset.Length > 64 ? preset[..64] : preset)}' is not a Beutl easing. Use a bare name such as "
                       + "LinearEasing, SineEaseOut, CubicEaseInOut, BackEaseOut, or BounceEaseOut, or give a spline.");
        }

        if (easing.Spline is { } spline)
        {
            if (spline.Count != 4)
            {
                errors.Add($"{path}.spline must be four numbers [x1, y1, x2, y2].");
            }
            else
            {
                for (int i = 0; i < 4; i++)
                {
                    double value = spline[i];
                    if (!double.IsFinite(value))
                        errors.Add($"{path}.spline[{i}] must be a finite number.");
                    else if (i % 2 == 0 && value is < 0 or > 1)
                        errors.Add($"{path}.spline[{i}] is an x coordinate and must be between 0 and 1.");
                    else if (Math.Abs(value) > AgentUiSurfaceLimits.MaxEasingSplineMagnitude)
                        errors.Add($"{path}.spline[{i}] must be between -{AgentUiSurfaceLimits.MaxEasingSplineMagnitude} and {AgentUiSurfaceLimits.MaxEasingSplineMagnitude}.");
                }
            }
        }

        if (easing.Label is not null && string.IsNullOrWhiteSpace(easing.Label))
            errors.Add($"{path}.label must not be blank.");
        else if (easing.Label is { Length: > AgentUiSurfaceLimits.MaxTitleLength })
            errors.Add($"{path}.label exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");

        if (easing.Target is not { } target)
            return;

        string targetPath = $"{path}.target";
        if (!IsId(target.ObjectId))
            errors.Add($"{targetPath}.objectId must be a non-empty GUID.");
        if (target.ElementId is not null && !IsId(target.ElementId))
            errors.Add($"{targetPath}.elementId must be a non-empty GUID.");
        if (target.SceneId is not null && !IsId(target.SceneId))
            errors.Add($"{targetPath}.sceneId must be a non-empty GUID.");

        if (string.IsNullOrWhiteSpace(target.PropertyName))
            errors.Add($"{targetPath}.propertyName must not be empty.");
        else if (target.PropertyName.Length > AgentUiSurfaceLimits.MaxTitleLength)
            errors.Add($"{targetPath}.propertyName exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");
        else if (!IsPropertyName(target.PropertyName))
            errors.Add($"{targetPath}.propertyName must be a property name such as \"Opacity\".");

        if (target.KeyFrameIndex is null && target.KeyTimeSeconds is null)
            errors.Add($"{targetPath} must name its keyframe with keyFrameIndex or keyTimeSeconds.");
        else if (target.KeyFrameIndex is not null && target.KeyTimeSeconds is not null)
            errors.Add($"{targetPath} must name its keyframe with either keyFrameIndex or keyTimeSeconds, not both.");

        if (target.KeyFrameIndex is { } index && index is < 0 or > AgentUiSurfaceLimits.MaxKeyFrameIndex)
            errors.Add($"{targetPath}.keyFrameIndex must be between 0 and {AgentUiSurfaceLimits.MaxKeyFrameIndex}.");
        if (target.KeyTimeSeconds is { } seconds
            && (!double.IsFinite(seconds) || Math.Abs(seconds) > AgentUiSurfaceLimits.MaxKeyTimeSeconds))
        {
            errors.Add($"{targetPath}.keyTimeSeconds must be a finite number of seconds within ±{AgentUiSurfaceLimits.MaxKeyTimeSeconds}.");
        }
    }

    private static void ValidateCompareImage(AgentUiCompareImage? image, string path, List<string> errors)
    {
        if (image is null)
        {
            errors.Add($"{path} is required.");
            return;
        }
        ValidateImage(image.Image, $"{path}.image", errors);
        if (image.Label is not null && string.IsNullOrWhiteSpace(image.Label))
            errors.Add($"{path}.label must not be blank.");
        else if (image.Label is { Length: > AgentUiSurfaceLimits.MaxTitleLength })
            errors.Add($"{path}.label exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");
    }

    // The Agent tab opens the file only if it passes the same local image policy as Markdown images; this only rejects
    // values that can never be a local file.
    private static void ValidateImage(string? image, string path, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(image))
            errors.Add($"{path} must not be empty.");
        else if (image.Length > AgentUiSurfaceLimits.MaxTextLength)
            errors.Add($"{path} exceeds {AgentUiSurfaceLimits.MaxTextLength} characters.");
        else if (!IsLocalImageReference(image))
            errors.Add($"{path} must be a local image file path (absolute, file://, or relative to the project), not a URL or data URI.");
    }

    private static bool IsLocalImageReference(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0'))
            return false;
        int colon = value.IndexOf(':');
        // A one-letter scheme is a Windows drive ("C:\..."); any other scheme but file:// is remote or inline data.
        if (colon > 1 && Uri.CheckSchemeName(value[..colon]))
            return value.StartsWith("file://", StringComparison.OrdinalIgnoreCase);
        return true;
    }

    private static bool IsId(string? value)
        => Guid.TryParse(value, out Guid id) && id != Guid.Empty;

    private static bool IsPropertyName(string value)
    {
        if (!char.IsLetter(value[0]) && value[0] != '_')
            return false;
        foreach (char c in value)
        {
            if (!char.IsLetterOrDigit(c) && c != '_')
                return false;
        }
        return true;
    }

    private static void ValidateAction(AgentUiAction? action, string path, ValidationState state, List<string> errors)
    {
        if (action is null)
        {
            errors.Add($"{path} must not be null.");
            return;
        }

        state.ActionCount++;
        if (state.ActionCount > AgentUiSurfaceLimits.MaxActionCount + AgentUiSurfaceLimits.MaxListItems)
        {
            if (!state.ReportedActionLimit)
            {
                state.ReportedActionLimit = true;
                errors.Add("Surface exceeds maximum total action count.");
            }
            return;
        }

        if (string.IsNullOrWhiteSpace(action.Label))
            errors.Add($"{path}.label must not be empty.");
        else if (action.Label.Length > 100)
            errors.Add($"{path}.label exceeds 100 characters.");

        switch (action)
        {
            case AgentUiNavigateAction navigate:
                if (!IsSafeNavigationUri(navigate.Uri))
                    errors.Add($"{path}.uri must be a valid beutl://time, beutl://element, beutl://object, or beutl://scene URI.");
                break;
            case AgentUiPromptAction prompt:
                if (string.IsNullOrWhiteSpace(prompt.Prompt))
                    errors.Add($"{path}.prompt must not be empty.");
                else if (prompt.Prompt.Length > AgentUiSurfaceLimits.MaxPromptLength)
                    errors.Add($"{path}.prompt exceeds {AgentUiSurfaceLimits.MaxPromptLength} characters.");
                break;
            case AgentUiCopyAction copy:
                if (string.IsNullOrEmpty(copy.Text))
                    errors.Add($"{path}.text must not be empty.");
                else if (copy.Text.Length > AgentUiSurfaceLimits.MaxTextLength)
                    errors.Add($"{path}.text exceeds {AgentUiSurfaceLimits.MaxTextLength} characters.");
                break;
            default:
                errors.Add($"{path} uses an unsupported action type '{action.GetType().Name}'.");
                break;
        }
    }

    private sealed class ValidationState
    {
        public int NodeCount { get; set; }
        public int ActionCount { get; set; }
        public bool ReportedNodeLimit { get; set; }
        public bool ReportedActionLimit { get; set; }
        public HashSet<string> OptionIds { get; } = new(StringComparer.Ordinal);
    }
}

// Upgrades the JSON of a persisted surface to the current schema, one version at a time.
internal static class AgentUiSurfaceMigrations
{
    // Steps[n] turns a version-n surface object into a version n + 1 one. A schema bump to version n + 1 adds that one
    // step here, so threads saved by older builds keep their cards. Version 1 is current, so there are none yet.
    internal static readonly IReadOnlyDictionary<int, Func<JsonObject, JsonObject>> Steps =
        new Dictionary<int, Func<JsonObject, JsonObject>>();

    // Returns null when a step between the two versions is missing.
    internal static JsonObject? Upgrade(
        JsonObject surface, int fromVersion, int toVersion, IReadOnlyDictionary<int, Func<JsonObject, JsonObject>> steps)
    {
        for (int version = fromVersion; version < toVersion; version++)
        {
            if (!steps.TryGetValue(version, out var step))
                return null;
            surface = step(surface);
        }

        surface["version"] = toVersion;
        return surface;
    }
}

public static class AgentUiSurfaceCodec
{
    // A surface object without a "version" property predates every schema bump.
    private const int UnversionedSchemaVersion = 1;

    public static string Serialize(AgentUiSurface surface)
        => JsonSerializer.Serialize(surface, AgentJson.Options);

    public static JsonElement ToJsonElement(AgentUiSurface surface)
        => JsonSerializer.SerializeToElement(surface, AgentJson.Options);

    public static AgentUiNode? DeserializeNode(JsonElement element)
        => element.Deserialize<AgentUiNode>(AgentJson.Options);

    public static IReadOnlyList<AgentUiAction>? DeserializeActions(JsonElement element)
        => element.Deserialize<IReadOnlyList<AgentUiAction>>(AgentJson.Options);

    public static bool TryDeserialize(string json, out AgentUiSurface? surface)
    {
        surface = null;
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            return TryDeserialize(doc.RootElement, out surface);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads a surface that was stored by this or an older build: any version from
    /// <see cref="AgentUiSurfaceLimits.MinSupportedSchemaVersion"/> to <see cref="AgentUiSurfaceLimits.CurrentSchemaVersion"/>
    /// is upgraded to the current model and then validated. <see cref="TryDeserialize(JsonElement, out AgentUiSurface?)"/>
    /// stays strict and accepts only the current version.
    /// </summary>
    public static bool TryReadPersisted(JsonElement element, out AgentUiSurface? surface)
    {
        surface = null;
        if (element.ValueKind != JsonValueKind.Object)
            return false;

        int? version = ReadVersion(element, "version", UnversionedSchemaVersion);
        if (version is not { } from || !IsSupportedVersion(from))
            return false;
        if (from == AgentUiSurfaceLimits.CurrentSchemaVersion)
            return TryDeserialize(element, out surface);

        try
        {
            JsonObject? upgraded = AgentUiSurfaceMigrations.Upgrade(
                JsonObject.Create(element.Clone())!, from, AgentUiSurfaceLimits.CurrentSchemaVersion, AgentUiSurfaceMigrations.Steps);
            return upgraded is not null
                && TryDeserialize(JsonSerializer.SerializeToElement(upgraded, AgentJson.Options), out surface);
        }
        // A step reading a value of an unexpected JSON type throws InvalidOperationException.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    public static bool TryDeserialize(JsonElement element, out AgentUiSurface? surface)
    {
        surface = null;
        if (element.ValueKind != JsonValueKind.Object)
            return false;

        try
        {
            var candidate = element.Deserialize<AgentUiSurface>(AgentJson.Options);
            if (candidate is null || AgentUiSurfaceValidator.Validate(candidate).Count > 0)
                return false;

            surface = candidate;
            return true;
        }
        // A node or action without its "kind"/"type" discriminator targets an abstract record, which
        // System.Text.Json rejects with NotSupportedException rather than JsonException.
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Extracts a validated <see cref="AgentUiSurface"/> from a tool output JSON string through the persisted read path
    /// (<see cref="TryReadPersisted"/>), because the same output is parsed again whenever a thread is reloaded.
    /// Supports both Beutl <c>ToolResult</c> envelopes (<c>{ "ok": true, "data": { "surface": ... } }</c>)
    /// and direct payloads (<c>{ "surface": ... }</c> or raw <see cref="AgentUiSurface"/>).
    /// </summary>
    public static bool TryParseFromToolOutput(string? text, out AgentUiSurface? surface)
        => TryParseFromToolOutput(text, out surface, out _);

    /// <summary>
    /// Same as <see cref="TryParseFromToolOutput(string?, out AgentUiSurface?)"/>. <paramref name="hasSurfacePayload"/>
    /// is true when a successful output carries a <c>surface</c> or <c>uiVersion</c> envelope, even one this build cannot
    /// read (a newer schema version, an unknown node kind, or invalid content).
    /// </summary>
    public static bool TryParseFromToolOutput(string? text, out AgentUiSurface? surface, out bool hasSurfacePayload)
    {
        surface = null;
        hasSurfacePayload = false;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(text);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (root.TryGetProperty("isSuccess", out JsonElement isSuccess) && isSuccess.ValueKind == JsonValueKind.False)
                return false;
            if (root.TryGetProperty("ok", out JsonElement ok) && ok.ValueKind == JsonValueKind.False)
                return false;

            if (root.TryGetProperty("value", out JsonElement value) && value.ValueKind == JsonValueKind.Object)
                root = value;
            else if (root.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Object)
                root = data;

            bool hasUiVersion = root.TryGetProperty("uiVersion", out _);
            bool hasSurface = root.TryGetProperty("surface", out JsonElement wrapped);
            if (!hasUiVersion && !hasSurface)
                return TryReadPersisted(root, out surface);

            // The envelope's uiVersion must be readable too; the surface's own version picks the migration steps.
            hasSurfacePayload = true;
            if (hasUiVersion
                && (ReadVersion(root, "uiVersion", UnversionedSchemaVersion) is not { } uiVersion || !IsSupportedVersion(uiVersion)))
                return false;

            return hasSurface && TryReadPersisted(wrapped, out surface);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsSupportedVersion(int version)
        => version is >= AgentUiSurfaceLimits.MinSupportedSchemaVersion and <= AgentUiSurfaceLimits.CurrentSchemaVersion;

    // Returns the integer version, the fallback when the property is absent, or null when it is not an integer.
    private static int? ReadVersion(JsonElement obj, string propertyName, int fallback)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement value))
            return fallback;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int version) ? version : null;
    }
}
