using Beutl.Configuration;
using Beutl.Media;

namespace Beutl.Graphics.Backend.Vulkan;

/// <summary>
/// Parameters for bitmap rendering.
/// </summary>
/// <param name="DisplayGamut">What FitToDisplay maps colors into on an HDR swapchain, which can carry colors outside
/// sRGB; <see cref="PreviewGamutMapping.None"/> leaves them for the display to clip.</param>
/// <param name="DisplayPeakLuminance">The peak in nit FitToDisplay rolls highlights off into on a Windows HDR display
/// in place of the one it reports, or 0 to use that.</param>
/// <param name="Destination">Where the frame goes, in fractions of the swapchain's size from its top left corner, or
/// null to place it by <paramref name="Stretch"/>. It can reach past the swapchain, as a zoomed-in frame does.</param>
/// <param name="SampleNearest">Whether each pixel takes the texel it falls in rather than filtering the texels around
/// it, so the frame's pixels show as sharp squares when it is zoomed in.</param>
/// <param name="Checkerboard">The size of a square of <see cref="PreviewCheckerboard"/>, shown behind the frame's
/// transparent parts, in fractions of the swapchain's size; or null to show them over black.</param>
internal readonly record struct RenderParams(
    float SourceWidth,
    float SourceHeight,
    Stretch Stretch,
    UIToneMappingOperator ToneMapping,
    float Exposure,
    bool IsSourceLinear,
    PreviewGamutMapping DisplayGamut = default,
    float DisplayPeakLuminance = 0f,
    Rect? Destination = null,
    bool SampleNearest = false,
    Size? Checkerboard = null
);
