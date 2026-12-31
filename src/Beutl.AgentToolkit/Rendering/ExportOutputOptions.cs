using System.Text.Json.Nodes;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.Models;

namespace Beutl.AgentToolkit.Rendering;

/// <summary>What an export makes of the scene beyond the settings of its encoder.</summary>
public sealed record ExportOutputOptions
{
    // The size of the picture that is written, or null for the frame size of the scene.
    internal PixelSize? Size { get; init; }

    internal FrameFitMode Fit { get; init; }

    // How loud the sound is to be, or null for as it is mixed.
    internal LoudnessTarget? Loudness { get; init; }

    // The only encoder to export with, or null for the first one that can.
    internal ControllableEncodingExtension? Encoder { get; init; }

    // What the settings of the encoder start from, and what they are changed to.
    internal ExportPreset? Preset { get; init; }

    internal JsonObject? VideoSettings { get; init; }

    internal JsonObject? AudioSettings { get; init; }

    // No file may be replaced, whatever the encoder names what it writes.
    internal bool KeepsExistingFiles { get; init; }
}
