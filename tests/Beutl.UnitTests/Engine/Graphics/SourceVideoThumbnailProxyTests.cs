using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.Media.Source;
using Beutl.UnitTests.Engine.Graphics.Rendering;

namespace Beutl.UnitTests.Engine.Graphics;

// The timeline filmstrip must honor the scene's PreferProxy intent. Passing preferProxy:true
// to GetVisibleThumbnailLeasesAsync must route the decode through the proxy resolver (so a 4K/8K clip decodes
// its filmstrip from the smaller proxy), while preferProxy:false must never consult the resolver.
[TestFixture]
[NonParallelizable]
public class SourceVideoThumbnailProxyTests
{
    private DecoderRegistry _decoders = null!;

    [SetUp]
    public void SetUp()
    {
        _decoders = TestMediaHelper.CreateRegistry();
    }

    [Test]
    public async Task ThumbnailLeases_WhenPreferProxy_ConsultsProxyResolver()
    {
        using var scope = ProxyTestScope.Create(new PixelSize(100, 100), new PixelSize(50, 50), ProxyPreset.Quarter);
        var resolver = new SpyProxyResolver(new ProxyResolver(scope.Store));
        _decoders.ProxyResolver = resolver;

        await ConsumeThumbnailProbeAsync(scope.OriginalPath, preferProxy: true);

        Assert.That(resolver.ResolveCallCount, Is.GreaterThan(0));
    }

    [Test]
    public async Task ThumbnailLeases_WhenNotPreferProxy_DoesNotConsultProxyResolver()
    {
        using var scope = ProxyTestScope.Create(new PixelSize(100, 100), new PixelSize(50, 50), ProxyPreset.Quarter);
        var resolver = new SpyProxyResolver(new ProxyResolver(scope.Store));
        _decoders.ProxyResolver = resolver;

        await ConsumeThumbnailProbeAsync(scope.OriginalPath, preferProxy: false);

        Assert.That(resolver.ResolveCallCount, Is.Zero);
    }

    [Test]
    public void PreferProxy_SecondFreshResource_ReusesSharedReaderWithoutReopening()
    {
        using var scope = ProxyTestScope.Create(new PixelSize(100, 100), new PixelSize(50, 50), ProxyPreset.Quarter);
        var resolver = new SpyProxyResolver(new ProxyResolver(scope.Store));
        _decoders.ProxyResolver = resolver;

        var source = new VideoSource();
        source.ReadFrom(new Uri(scope.OriginalPath));
        var context = new CompositionContext(MediaTime.Zero) { Decoders = _decoders, PreferProxy = true };

        using var first = source.ToResource(context);
        int resolvesAfterFirst = resolver.ResolveCallCount;

        using var second = source.ToResource(context);

        // A fresh Resource must reuse the source's shared proxy reader rather than opening (and
        // resolving) a second one; before the fix its default-valued loaded fields blocked reuse.
        Assert.Multiple(() =>
        {
            Assert.That(resolvesAfterFirst, Is.GreaterThan(0), "the first resource should open a proxy reader");
            Assert.That(resolver.ResolveCallCount, Is.EqualTo(resolvesAfterFirst));
        });
    }

    // A proxy register/delete must drop the filmstrip cache under every preset key and the original key: the strip
    // is stored under a suffixed key, and nothing is stored under the unsuffixed base key.
    [Test]
    public void InvalidateThumbnailCacheKeys_DropsBothModePartitions()
    {
        var cache = new RecordingThumbnailCacheService();

        SourceVideo.InvalidateThumbnailCacheKeys(cache, "clip");

        Assert.Multiple(() =>
        {
            Assert.That(
                cache.Invalidated,
                Is.EquivalentTo(
                    new[]
                    {
                        "clip" + SourceVideo.GetProxyThumbnailCacheKeySuffix(ProxyPreset.Half),
                        "clip" + SourceVideo.GetProxyThumbnailCacheKeySuffix(ProxyPreset.Quarter),
                        "clip" + SourceVideo.GetProxyThumbnailCacheKeySuffix(ProxyPreset.Eighth),
                        "clip" + SourceVideo.OriginalThumbnailCacheKeySuffix,
                    }
                )
            );
            Assert.That(
                cache.Invalidated.Contains("clip"),
                Is.False,
                "the unsuffixed base key is never stored and must not be the only key invalidated"
            );
        });
    }

    [Test]
    public void ProxyThumbnailCacheKeySuffix_IncludesPreferredPreset()
    {
        Assert.That(
            SourceVideo.GetProxyThumbnailCacheKeySuffix(ProxyPreset.Half),
            Is.Not.EqualTo(SourceVideo.GetProxyThumbnailCacheKeySuffix(ProxyPreset.Quarter))
        );
    }

    [Test]
    public void InvalidateThumbnailCacheKeys_NullBaseKey_IsNoOp()
    {
        var cache = new RecordingThumbnailCacheService();
        SourceVideo.InvalidateThumbnailCacheKeys(cache, null);
        Assert.That(cache.Invalidated, Is.Empty);
    }

    // Selecting no slots skips the per-frame rasterization loop (which needs a GPU), so only the
    // media-open seam runs — enough to observe whether the proxy resolver was consulted GPU-free.
    private async Task ConsumeThumbnailProbeAsync(string originalPath, bool preferProxy)
    {
        var media = new VideoSource();
        media.ReadFrom(new Uri(originalPath));
        var drawable = new SourceVideo
        {
            TimeRange = { Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)) },
        };
        drawable.Source.Value = media;

        await foreach (
            var (_, _, thumbnail) in drawable.GetVisibleThumbnailLeasesAsync(
                TestFonts.Manager,
                width: 100,
                height: 25,
                new RecordingThumbnailCacheService(),
                CancellationToken.None,
                preferProxy,
                ProxyPreset.Quarter,
                _decoders,
                _ => ValueTask.FromResult<IReadOnlyList<int>>([])
            )
        )
        {
            thumbnail?.Dispose();
        }
    }

    private sealed class SpyProxyResolver(IProxyResolver inner) : IProxyResolver
    {
        public int ResolveCallCount { get; private set; }

        public long GetSourceVersion(string absolutePath) => inner.GetSourceVersion(absolutePath);

        public ProxyResolution? Resolve(Uri sourceUri, ProxyPreset preferredPreset)
        {
            ResolveCallCount++;
            return inner.Resolve(sourceUri, preferredPreset);
        }

        public IDisposable Pin(ProxyResolution resolution) => inner.Pin(resolution);

        public bool IsPinned(string absoluteProxyFilePath) => inner.IsPinned(absoluteProxyFilePath);
    }

    private sealed class RecordingThumbnailCacheService : IThumbnailCacheService
    {
        public List<string> Invalidated { get; } = [];

        public Ref<Bitmap>? AcquireVideo(string cacheKey, MediaTime time) => null;

        public void SaveVideo(string cacheKey, MediaTime time, Ref<Bitmap> bitmap) { }

        public bool TryGetWaveform(
            string cacheKey,
            MediaTime time,
            MediaTime threshold,
            out float minValue,
            out float maxValue
        )
        {
            minValue = 0;
            maxValue = 0;
            return false;
        }

        public void SaveWaveform(string cacheKey, MediaTime time, float minValue, float maxValue) { }

        public void Invalidate(string cacheKey) => Invalidated.Add(cacheKey);
    }
}
