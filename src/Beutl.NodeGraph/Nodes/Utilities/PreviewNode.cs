using System.Reactive.Disposables;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.NodeGraph.Composition;

namespace Beutl.NodeGraph.Nodes.Utilities;

public partial class PreviewNode : GraphNode
{
    private readonly object _previewLock = new();
    private readonly NodeMonitor<Ref<Bitmap>?> _preview;

    private int _viewers;
    private int _renderers;
    private Ref<Bitmap>? _picture;
    private volatile PreviewSession? _session;

    // IsEnabled is saved with the graph. A viewer belongs only to this live instance.
    internal IDisposable AcquirePreview(bool render = true)
    {
        lock (_previewLock)
        {
            _viewers++;
            if (render && ++_renderers == 1)
                _session = new PreviewSession(this);
        }

        return Disposable.Create(() =>
        {
            lock (_previewLock)
            {
                // During playback keep the picture, but reject any outstanding render callbacks.
                if (render && --_renderers == 0)
                    _session = null;
                if (--_viewers != 0) return;

                var picture = _picture;
                _picture = null;
                if (picture != null && ReferenceEquals(_preview.Value, picture))
                {
                    try
                    {
                        _preview.Value = null;
                    }
                    finally
                    {
                        picture.Dispose();
                    }
                }
            }
        });
    }

    public PreviewNode()
    {
        Input = AddInput<RenderNode>("Input", NodePortDisplays.Input);
        _preview = AddImageMonitor("Preview", NodePortDisplays.Preview);
    }

    public InputPort<RenderNode> Input { get; }

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context)
        {
            var node = RequireOriginal();
            // Older projects may have saved IsEnabled=false during playback or collapse.
            if (node._session is not { } session)
                return;

            if (FilterEffectInputBinding.TryGetCurrent(out FilterEffectInputBinding binding))
            {
                binding.RegisterPreview(Input, session.SwapPreview);
            }
            else if (Input is RenderNode renderNode)
            {
                // A TargetDomain also widens the output extent, so it serves only as a fallback
                // owner for graphs whose Full target access cannot resolve without one.
                try
                {
                    session.ReplacePreview(TargetDomainFallback.Render(
                        renderNode,
                        new RenderNodeRenderRequest { Intent = RenderIntent.Preview, ManageCacheLifecycle = false },
                        context.TargetDomain,
                        static renderer =>
                        {
                            using RenderNodeRasterization rasterization = renderer.Rasterize();
                            return rasterization.Bitmap?.Clone();
                        }));
                }
                catch (RenderTargetDomainRequiredException) when (context.TargetDomain is null)
                {
                    session.ReplacePreview(null);
                }
            }
            else
            {
                session.ReplacePreview(null);
            }
        }
    }

    private sealed class PreviewSession(PreviewNode node)
    {
        internal void ReplacePreview(Bitmap? bitmap)
        {
            Ref<Bitmap>? replacement = bitmap is null ? null : Ref<Bitmap>.Create(bitmap);
            Ref<Bitmap>? previous = null;
            try
            {
                previous = SwapPreview(replacement);
                replacement = null;
            }
            finally
            {
                replacement?.Dispose();
                previous?.Dispose();
            }
        }

        internal Ref<Bitmap>? SwapPreview(Ref<Bitmap>? replacement)
        {
            lock (node._previewLock)
            {
                // A deferred filter preview can finish after the graph closes and reopens.
                if (!ReferenceEquals(node._session, this)) return replacement;

                Ref<Bitmap>? previous = node._preview.Value;
                try
                {
                    node._preview.Value = replacement;
                }
                catch (Exception assignmentFailure)
                {
                    try
                    {
                        node._preview.Value = previous;
                    }
                    catch (Exception restoreFailure)
                    {
                        throw new AggregateException(
                            "The preview monitor rejected both the replacement and restoration notifications.",
                            assignmentFailure,
                            restoreFailure);
                    }

                    throw;
                }

                node._picture = replacement;
                return previous;
            }
        }
    }
}
