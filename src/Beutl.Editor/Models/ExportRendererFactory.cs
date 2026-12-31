using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Models;

/// <summary>
/// Creates the <see cref="SceneRenderer"/> used by delivery-grade output paths (video export, still
/// export, frame save).
/// </summary>
public static class ExportRendererFactory
{
    /// <summary>
    /// Creates a renderer configured for final output: <see cref="RenderIntent.Delivery"/> so an
    /// intermediate render-target allocation failure fails the export instead of silently dropping the
    /// affected content, <see cref="WorkingScaleCeiling.Export"/>, original media (the default
    /// PreferProxy setting would otherwise encode from preview proxies), an unshared resource graph so
    /// live preview resources are untouched, and no render caching.
    /// </summary>
    /// <param name="scene">The scene to render.</param>
    /// <param name="renderScale">Output scale in device px per logical unit.</param>
    public static SceneRenderer Create(Scene scene, FontManager fonts, DecoderRegistry decoders, float renderScale = 1f)
    {
        ArgumentNullException.ThrowIfNull(scene);

        var renderer = new SceneRenderer(
            scene, new SceneRenderServices(fonts, decoders),
            RenderIntent.Delivery,
            renderScale,
            disableResourceShare: true,
            maxWorkingScale: WorkingScaleCeiling.Export(),
            forceOriginalSource: true);
        try
        {
            renderer.CacheOptions = RenderCacheOptions.Disabled;
        }
        catch
        {
            DisposePreservingPrimaryFailure(renderer);
            throw;
        }

        return renderer;
    }

    /// <summary>
    /// Creates a composer configured for final output: audio must never read proxy media, even though
    /// audio opens skip the proxy resolver today.
    /// </summary>
    /// <param name="scene">The scene to compose.</param>
    /// <param name="sampleRate">Output sample rate in Hz.</param>
    public static SceneComposer CreateComposer(Scene scene, FontManager fonts, DecoderRegistry decoders, int sampleRate)
    {
        return new SceneComposer(scene, new SceneRenderServices(fonts, decoders), disableResourceShare: true, forceOriginalSource: true)
        {
            SampleRate = sampleRate,
            ChannelLayout = scene.GetChannelLayout(),
        };
    }

    // The mix with all of its peaks, for an export that sets its loudness itself.
    internal static SceneComposer CreateMixComposer(Scene scene, FontManager fonts, DecoderRegistry decoders, int sampleRate)
    {
        return new SceneComposer(scene, new SceneRenderServices(fonts, decoders), disableResourceShare: true, forceOriginalSource: true)
        {
            SampleRate = sampleRate,
            ChannelLayout = scene.GetChannelLayout(),
            HasMasterLimiter = false,
        };
    }

    private static void DisposePreservingPrimaryFailure(IDisposable? value)
    {
        try
        {
            value?.Dispose();
        }
        catch
        {
            // Cleanup must not replace the failure that triggered it.
        }
    }
}
