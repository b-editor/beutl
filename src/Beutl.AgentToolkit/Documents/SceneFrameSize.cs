using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Documents;

// A scene's document holds its size twice: as FrameSize, and as Width and Height. Either one resizes the scene.
internal static class SceneFrameSize
{
    private const string Width = "Width";
    private const string Height = "Height";

    // Brings the three members of the document to the size that it asks for. A member that differs from the current size
    // is the one that was changed: a merge patch leaves the others as they were.
    public static void Reconcile(JsonObject document, PixelSize current)
    {
        if (document[nameof(Scene.FrameSize)] is not { } node)
        {
            return;
        }

        PixelSize frameSize = Read(node);
        if (!TryReadSide(document, Width, out int? desiredWidth) || !TryReadSide(document, Height, out int? desiredHeight))
        {
            // The applier refuses what is no number.
            return;
        }

        int width = Choose(Width, frameSize.Width, desiredWidth, current.Width);
        int height = Choose(Height, frameSize.Height, desiredHeight, current.Height);
        document[Width] = width;
        document[Height] = height;
        document[nameof(Scene.FrameSize)] = JsonSerializer.SerializeToNode(new PixelSize(width, height), JsonHelper.SerializerOptions);
    }

    // Every member of a patch is intended, so its members must agree even where one repeats the current size.
    public static void ThrowIfPatchConflicts(JsonObject patch)
    {
        if (patch[nameof(Scene.FrameSize)] is not { } node)
        {
            return;
        }

        PixelSize frameSize = Read(node);
        Check(Width, frameSize.Width);
        Check(Height, frameSize.Height);

        void Check(string name, int fromFrameSize)
        {
            if (TryReadSide(patch, name, out int? side) && side is { } value && value != fromFrameSize)
            {
                throw Conflict(name, fromFrameSize, value);
            }
        }
    }

    private static ReconcileException Conflict(string name, int fromFrameSize, int value)
        => ReconcileException.Rejected(
            $"FrameSize gives the scene a {name} of {fromFrameSize}, and {name} gives it {value}.",
            name,
            $"Change either FrameSize or {name}, or give both the same value.");

    private static int Choose(string name, int fromFrameSize, int? side, int current)
    {
        if (side is not { } value || value == current)
        {
            return fromFrameSize;
        }

        if (fromFrameSize != current && fromFrameSize != value)
        {
            throw Conflict(name, fromFrameSize, value);
        }

        return value;
    }

    private static bool TryReadSide(JsonObject document, string name, out int? side)
    {
        side = null;
        if (!document.TryGetPropertyValue(name, out JsonNode? node))
        {
            return true;
        }

        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue(out int number))
        {
            side = number;
            return true;
        }

        return false;
    }

    private static PixelSize Read(JsonNode node)
    {
        if (node is JsonValue value && value.TryGetValue(out string? text) && PixelSize.TryParse(text, out PixelSize size))
        {
            return size;
        }

        if (node is JsonObject obj && obj.Count == 2
            && TryReadSide(obj, Width, out int? width) && width is { } w
            && TryReadSide(obj, Height, out int? height) && height is { } h)
        {
            return new PixelSize(w, h);
        }

        throw ReconcileException.Rejected(
            $"Scene FrameSize '{node.ToJsonString()}' is not a size.",
            nameof(Scene.FrameSize),
            "Write FrameSize as \"width, height\", such as \"1920, 1080\", or set Width and Height.");
    }
}
