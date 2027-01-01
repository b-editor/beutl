using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.ProjectSystem;

namespace Beutl;

public sealed class SceneRenderer : Renderer
{
    private readonly SceneCompositor _compositor;
    private readonly bool _sharesCompositor;

    /// <inheritdoc cref="Renderer(int, int, RenderIntent, float, float, RenderCacheOptions)" path="/param[@name='intent']"/>
    public SceneRenderer(
        Scene scene,
        SceneRenderServices services,
        RenderIntent intent,
        float renderScale = 1f,
        bool disableResourceShare = false,
        float maxWorkingScale = float.PositiveInfinity,
        bool forceOriginalSource = false)
        : base(scene.FrameSize.Value.Width, scene.FrameSize.Value.Height, intent, renderScale, maxWorkingScale,
            (services ?? throw new ArgumentNullException(nameof(services))).EditorConfig is { } editorConfig
                ? RenderCacheOptions.CreateFromConfiguration(editorConfig)
                : RenderCacheOptions.Default)
    {
        _compositor = new SceneCompositor(scene, services)
        {
            DisableResourceShare = disableResourceShare,
            ForceOriginalSource = forceOriginalSource,
            OutputScale = renderScale,
        };
    }

    // Draws the frames of source's compositor at a scale of its own, so that no media is opened twice and what an effect or a
    // web page keeps from frame to frame goes on. source keeps the compositor and has to live as long as this renderer.
    internal SceneRenderer(SceneRenderer source, float renderScale, float maxWorkingScale)
        : base(source.FrameSize.Width, source.FrameSize.Height, source.Intent, renderScale, maxWorkingScale, source.CacheOptions)
    {
        _compositor = source._compositor;
        _sharesCompositor = true;
    }

    public SceneCompositor Compositor => _compositor;

    protected override void OnDispose(bool disposing)
    {
        base.OnDispose(disposing);
        if (disposing && !_sharesCompositor)
            _compositor.Dispose();
    }
}
