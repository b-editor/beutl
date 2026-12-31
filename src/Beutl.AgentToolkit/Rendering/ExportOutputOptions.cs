using Beutl.Editor.Services;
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
}
