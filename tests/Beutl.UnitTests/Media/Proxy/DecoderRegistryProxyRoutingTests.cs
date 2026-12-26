using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.UnitTests.Engine.Graphics.Rendering;

namespace Beutl.UnitTests.Media.Proxy;

[TestFixture]
[NonParallelizable]
public class DecoderRegistryProxyRoutingTests
{
    private DecoderRegistry _decoders = null!;

    [SetUp]
    public void SetUp()
    {
        _decoders = TestMediaHelper.CreateRegistry();
    }

    [Test]
    public void OpenMediaFile_WhenPreferProxyAndReadyProxy_OpensProxy()
    {
        using var scope = ProxyTestScope.Create(new PixelSize(100, 100), new PixelSize(50, 50), ProxyPreset.Quarter);
        _decoders.ProxyResolver = new ProxyResolver(scope.Store);

        using MediaReader? reader = _decoders.OpenMediaFile(
            scope.OriginalPath,
            new MediaOptions(MediaMode.Video) { PreferProxy = true }
        );

        Assert.Multiple(() =>
        {
            Assert.That(reader, Is.Not.Null);
            Assert.That(reader!.VideoInfo.FrameSize, Is.EqualTo(new PixelSize(50, 50)));
            Assert.That(reader.ProxyResolution, Is.Not.Null);
            Assert.That(reader.ProxyResolution!.OriginalLogicalFrameSize, Is.EqualTo(new PixelSize(100, 100)));
        });
    }

    [Test]
    public void OpenMediaFile_UsesPreferredProxyPreset()
    {
        using var scope = ProxyTestScope.CreateWithoutProxy(new PixelSize(100, 100));
        ProxyTestScope.RegisterTestVideoProxy(
            scope.Store,
            scope.OriginalPath,
            new PixelSize(100, 100),
            new PixelSize(50, 50),
            ProxyPreset.Half
        );
        ProxyTestScope.RegisterTestVideoProxy(
            scope.Store,
            scope.OriginalPath,
            new PixelSize(100, 100),
            new PixelSize(25, 25),
            ProxyPreset.Quarter
        );
        _decoders.ProxyResolver = new ProxyResolver(scope.Store);

        using MediaReader? reader = _decoders.OpenMediaFile(
            scope.OriginalPath,
            new MediaOptions(MediaMode.Video) { PreferProxy = true, PreferredProxyPreset = ProxyPreset.Half }
        );

        Assert.Multiple(() =>
        {
            Assert.That(reader, Is.Not.Null);
            Assert.That(reader!.VideoInfo.FrameSize, Is.EqualTo(new PixelSize(50, 50)));
            Assert.That(reader.ProxyResolution?.Preset, Is.EqualTo(ProxyPreset.Half));
        });
    }

    [Test]
    public void OpenMediaFile_WhenProxyOpenFails_FallsBackToOriginal()
    {
        using var scope = ProxyTestScope.CreateWithoutProxy(new PixelSize(100, 100));
        RegisterUndecodableProxy(scope);
        var resolver = new ProxyResolver(scope.Store);
        _decoders.ProxyResolver = resolver;

        using MediaReader? reader = _decoders.OpenMediaFile(
            scope.OriginalPath,
            new MediaOptions(MediaMode.Video) { PreferProxy = true }
        );

        ProxyEntry entry = scope.Store.Enumerate().Single();
        string proxyPath = ProxyPathUtilities.ResolveRelativePath(scope.Store.StoreRootPath, entry.ProxyFileRelative);
        Assert.Multiple(() =>
        {
            Assert.That(reader, Is.Not.Null);
            Assert.That(reader!.VideoInfo.FrameSize, Is.EqualTo(new PixelSize(100, 100)));
            Assert.That(reader.ProxyResolution, Is.Null);
            // A leaked pin would permanently block eviction of that proxy file.
            Assert.That(resolver.IsPinned(proxyPath), Is.False);
        });
    }

    [Test]
    public void OpenMediaFile_WhenPreferProxyAndNoProxy_OpensOriginal()
    {
        string original = CreateTestVideoFileWithBytes(100, 100);

        using MediaReader? reader = _decoders.OpenMediaFile(
            original,
            new MediaOptions(MediaMode.Video) { PreferProxy = true }
        );

        Assert.Multiple(() =>
        {
            Assert.That(reader, Is.Not.Null);
            Assert.That(reader!.VideoInfo.FrameSize, Is.EqualTo(new PixelSize(100, 100)));
            Assert.That(reader.ProxyResolution, Is.Null);
        });
    }

    [Test]
    public void OpenMediaFile_WhenPreferProxyFalse_OpensOriginalEvenWhenProxyExists()
    {
        using var scope = ProxyTestScope.Create(new PixelSize(100, 100), new PixelSize(50, 50), ProxyPreset.Quarter);
        _decoders.ProxyResolver = new ProxyResolver(scope.Store);

        using MediaReader? reader = _decoders.OpenMediaFile(
            scope.OriginalPath,
            new MediaOptions(MediaMode.Video) { PreferProxy = false }
        );

        Assert.Multiple(() =>
        {
            Assert.That(reader, Is.Not.Null);
            Assert.That(reader!.VideoInfo.FrameSize, Is.EqualTo(new PixelSize(100, 100)));
            Assert.That(reader.ProxyResolution, Is.Null);
        });
    }

    // A Ready proxy stands in for a moved/deleted original in PreferProxy mode. The original
    // can no longer be fingerprinted, so the resolver falls back to a path-keyed lookup.
    [Test]
    public void OpenMediaFile_WhenOriginalMissingAndPreferProxy_OpensProxy()
    {
        using var scope = ProxyTestScope.Create(new PixelSize(100, 100), new PixelSize(50, 50), ProxyPreset.Quarter);
        _decoders.ProxyResolver = new ProxyResolver(scope.Store);
        File.Delete(scope.OriginalPath);

        using MediaReader? reader = _decoders.OpenMediaFile(
            scope.OriginalPath,
            new MediaOptions(MediaMode.Video) { PreferProxy = true }
        );

        Assert.Multiple(() =>
        {
            Assert.That(reader, Is.Not.Null);
            Assert.That(reader!.VideoInfo.FrameSize, Is.EqualTo(new PixelSize(50, 50)));
            Assert.That(reader.ProxyResolution, Is.Not.Null);
            // The resolution's source key equals the store's version-bump key for this path, so
            // a reader that adopts it (VideoSource) still observes proxy register/replace/delete events.
            Assert.That(
                reader.ProxyResolution!.Source.AbsolutePath,
                Is.EqualTo(ProxyFingerprint.ResolveComparableKey(scope.OriginalPath))
            );
        });
    }

    // The same missing original must NOT substitute a proxy when proxy is not preferred (e.g.
    // export/save-frame forces the original) — there is nothing to open, so the result is null.
    [Test]
    public void OpenMediaFile_WhenOriginalMissingAndPreferProxyFalse_ReturnsNull()
    {
        using var scope = ProxyTestScope.Create(new PixelSize(100, 100), new PixelSize(50, 50), ProxyPreset.Quarter);
        _decoders.ProxyResolver = new ProxyResolver(scope.Store);
        File.Delete(scope.OriginalPath);

        using MediaReader? reader = _decoders.OpenMediaFile(
            scope.OriginalPath,
            new MediaOptions(MediaMode.Video) { PreferProxy = false }
        );

        Assert.That(reader, Is.Null);
    }

    // MediaReader.Open defers the existence check in PreferProxy mode so the proxy fallback can run;
    // without a preferred proxy a missing original throws FileNotFoundException.
    [Test]
    public void MediaReaderOpen_WhenOriginalMissing_ProxyPreferenceControlsFallback()
    {
        using var scope = ProxyTestScope.Create(new PixelSize(100, 100), new PixelSize(50, 50), ProxyPreset.Quarter);
        _decoders.ProxyResolver = new ProxyResolver(scope.Store);
        File.Delete(scope.OriginalPath);

        using MediaReader reader = MediaReader.Open(
            scope.OriginalPath,
            new MediaOptions(MediaMode.Video) { PreferProxy = true },
            _decoders
        );

        Assert.Multiple(() =>
        {
            Assert.That(reader.ProxyResolution, Is.Not.Null);
            Assert.That(
                () =>
                    MediaReader.Open(
                        scope.OriginalPath,
                        new MediaOptions(MediaMode.Video) { PreferProxy = false },
                        _decoders
                    ),
                Throws.InstanceOf<FileNotFoundException>()
            );
        });
    }

    [Test]
    public void OpenMediaFile_WhenResolverThrows_FallsBackToOriginal()
    {
        string original = CreateTestVideoFileWithBytes(100, 100);
        _decoders.ProxyResolver = new ThrowingProxyResolver(throwOnPin: false);

        using MediaReader? reader = _decoders.OpenMediaFile(
            original,
            new MediaOptions(MediaMode.Video) { PreferProxy = true }
        );

        Assert.Multiple(() =>
        {
            Assert.That(reader, Is.Not.Null);
            Assert.That(reader!.VideoInfo.FrameSize, Is.EqualTo(new PixelSize(100, 100)));
            Assert.That(reader.ProxyResolution, Is.Null);
        });
    }

    [Test]
    public void OpenMediaFile_WhenPinThrows_FallsBackToOriginal()
    {
        string original = CreateTestVideoFileWithBytes(100, 100);
        _decoders.ProxyResolver = new ThrowingProxyResolver(throwOnPin: true);

        using MediaReader? reader = _decoders.OpenMediaFile(
            original,
            new MediaOptions(MediaMode.Video) { PreferProxy = true }
        );

        Assert.Multiple(() =>
        {
            Assert.That(reader, Is.Not.Null);
            Assert.That(reader!.VideoInfo.FrameSize, Is.EqualTo(new PixelSize(100, 100)));
            Assert.That(reader.ProxyResolution, Is.Null);
        });
    }

    // A generated proxy carries silent audio, so an audio-bearing open (Audio or AudioVideo) must not
    // substitute it — the caller would otherwise decode silent tracks. Only video-only opens proxy.
    [Test]
    public void OpenMediaFile_WhenPreferProxyButAudioRequest_DoesNotSubstituteProxy()
    {
        using var scope = ProxyTestScope.Create(new PixelSize(100, 100), new PixelSize(50, 50), ProxyPreset.Quarter);
        _decoders.ProxyResolver = new ProxyResolver(scope.Store);

        using MediaReader? reader = _decoders.OpenMediaFile(
            scope.OriginalPath,
            new MediaOptions(MediaMode.Audio) { PreferProxy = true }
        );

        Assert.Multiple(() =>
        {
            Assert.That(reader, Is.Not.Null);
            Assert.That(reader!.ProxyResolution, Is.Null);
        });
    }

    // A present-but-undecodable file must not be misreported as missing: OpenMediaFile returns null
    // for both a missing file and an unsupported one, so MediaReader.Open distinguishes them and
    // throws UnsupportedMediaException only when the file exists but no decoder could open it.
    [Test]
    public void MediaReaderOpen_WhenFileExistsButUnsupported_ThrowsUnsupportedMediaException()
    {
        string unsupported = Path.Combine(
            TestContext.CurrentContext.WorkDirectory,
            $"unsupported-{Guid.NewGuid():N}.txt"
        );
        File.WriteAllBytes(unsupported, [1, 2, 3, 4]);
        try
        {
            Assert.That(
                () =>
                    MediaReader.Open(unsupported, new MediaOptions(MediaMode.Video) { PreferProxy = false }, _decoders),
                Throws.InstanceOf<UnsupportedMediaException>()
            );
        }
        finally
        {
            if (File.Exists(unsupported))
                File.Delete(unsupported);
        }
    }

    // The file URI must round-trip the full path, so that a clip named with '#', '?' or "%XX" still
    // matches the path ProxyFingerprint stored and resolves its proxy.
    [Test]
    [TestCase("clip#1.mov")]
    [TestCase("clip?1.mov")]
    [TestCase("clip%41.mov")]
    [TestCase("50%20off.mov")]
    [TestCase("plain.mov")]
    public void ToFileUri_RoundTripsReservedCharsInLocalPath(string fileName)
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, fileName);
        string full = Path.GetFullPath(path);

        Uri uri = DecoderRegistry.ToFileUri(path);

        Assert.Multiple(() =>
        {
            Assert.That(uri.IsFile, Is.True);
            Assert.That(uri.LocalPath, Is.EqualTo(full));
        });
    }

    private static string CreateTestVideoFileWithBytes(int width, int height)
    {
        string path = TestMediaHelper.CreateTestVideoFile(width, height, new Rational(30, 1), 30);
        File.WriteAllBytes(path, [1, 2, 3, 4]);
        return path;
    }

    // A Ready entry whose file the test decoder cannot open.
    private static void RegisterUndecodableProxy(ProxyTestScope scope)
    {
        string relative = "proxy/not-a-test-video.testvideo";
        string proxy = Path.Combine(scope.RootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(proxy)!);
        File.WriteAllBytes(proxy, [1, 2, 3]);
        var now = DateTime.UtcNow;
        scope.Store.Register(
            new ProxyEntry(
                ProxyFingerprint.FromFile(scope.OriginalPath),
                ProxyPreset.Quarter,
                ProxyState.Ready,
                relative,
                new FileInfo(proxy).Length,
                new PixelSize(100, 100),
                new PixelSize(50, 50),
                now,
                now,
                null
            )
        );
    }

    private sealed class ThrowingProxyResolver(bool throwOnPin) : IProxyResolver
    {
        public ProxyResolution? Resolve(Uri sourceUri, ProxyPreset preferredPreset)
        {
            if (!throwOnPin)
                throw new InvalidOperationException("resolve failure");

            return new ProxyResolution(
                sourceUri.LocalPath,
                ProxyFingerprint.FromFile(sourceUri.LocalPath),
                preferredPreset,
                new PixelSize(100, 100),
                new PixelSize(50, 50)
            );
        }

        public long GetSourceVersion(string absolutePath) => 0;

        public IDisposable Pin(ProxyResolution resolution) => throw new InvalidOperationException("pin failure");

        public bool IsPinned(string absoluteProxyFilePath) => false;
    }
}
