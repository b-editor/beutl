using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Composite;
using Beutl.Graphics.Backend.Metal;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.UnitTests.Engine.Graphics.Backend;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Html;

/// <summary>
/// A frame that a browser process left in an IOSurface (macOS): the renderer opens it by its id, keeps a reference of its own,
/// samples it as a Metal texture where the canvas is on the GPU, and draws its memory where it is not.
/// </summary>
[TestFixture]
public sealed unsafe class HtmlTextureFrameTests
{
    private const int Width = 64;
    private const int Height = 32;

    private readonly List<IntPtr> _surfaces = [];

    [SetUp]
    public void RequireMacOS()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Ignore("IOSurface is a macOS facility.");
        }
    }

    [TearDown]
    public void ReleaseSurfaces()
    {
        foreach (IntPtr surface in _surfaces)
        {
            MacSurfaces.Release(surface);
        }

        _surfaces.Clear();
    }

    [Test]
    public void A_frame_opened_by_its_id_keeps_the_surface_after_its_maker_let_go()
    {
        IntPtr surface = NewSurface(out uint id, out int rowBytes);

        HtmlFrame? frame = HtmlFrame.FromSharedTexture(
            new HtmlSharedTexture(HtmlSharedTextureKind.IOSurface, id, Width, Height, rowBytes)
        );
        Assert.That(frame, Is.Not.Null);
        using (frame)
        {
            // The maker lets go, as the worker does when the frame has left its ring: a global surface that nobody holds is gone.
            Release(surface);
            // A lookup takes a reference of its own, which is given back whether or not the assertion holds.
            IntPtr found = IOSurfaceInterop.IOSurfaceLookup(id);
            try
            {
                Assert.That(found, Is.Not.EqualTo(IntPtr.Zero), "The frame's own reference keeps the surface alive.");
            }
            finally
            {
                if (found != IntPtr.Zero)
                {
                    MacSurfaces.Release(found);
                }
            }

            using SKImage? image = frame!.Texture!.CreateImage(null, out IDisposable? cleanup);
            using (cleanup)
            {
                Assert.That(image, Is.Not.Null);
                AssertPattern(image!);
            }
        }

        // The test held nothing of its own, so with the frame gone the surface is too.
        IntPtr remaining = IOSurfaceInterop.IOSurfaceLookup(id);
        if (remaining != IntPtr.Zero)
        {
            MacSurfaces.Release(remaining);
        }

        Assert.That(remaining, Is.EqualTo(IntPtr.Zero), "Nobody holds the surface once the frame is disposed.");
    }

    [Test]
    public void Disposing_the_frame_gives_back_the_reference_it_took_and_does_so_once()
    {
        IntPtr surface = NewSurface(out uint id, out int rowBytes);
        HtmlFrame frame = HtmlFrame.FromSharedTexture(
            new HtmlSharedTexture(HtmlSharedTextureKind.IOSurface, id, Width, Height, rowBytes)
        )!;
        Release(surface);

        frame.Dispose();
        // A second Dispose must not give back a reference it no longer has (which would free a surface that someone else holds).
        frame.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.IsDisposed, Is.True);
            Assert.That(
                IOSurfaceInterop.IOSurfaceLookup(id),
                Is.EqualTo(IntPtr.Zero),
                "Nobody holds the surface any more, so it is gone."
            );
        }
    }

    [Test]
    public void A_surface_that_is_not_the_frame_that_was_announced_is_not_opened()
    {
        IntPtr surface = NewSurface(out uint id, out int rowBytes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                HtmlFrame.FromSharedTexture(
                    new HtmlSharedTexture(HtmlSharedTextureKind.IOSurface, id, Width + 1, Height, rowBytes)
                ),
                Is.Null,
                "Another width."
            );
            Assert.That(
                HtmlFrame.FromSharedTexture(
                    new HtmlSharedTexture(HtmlSharedTextureKind.IOSurface, uint.MaxValue, Width, Height, rowBytes)
                ),
                Is.Null,
                "An id no surface has."
            );
            Assert.That(
                HtmlFrame.FromSharedTexture(new HtmlSharedTexture(HtmlSharedTextureKind.IOSurface, id, 0, 0, rowBytes)),
                Is.Null,
                "No size."
            );
        }

        // Nothing that was refused keeps a reference: once the maker lets go, the surface is gone.
        Release(surface);
        Assert.That(IOSurfaceInterop.IOSurfaceLookup(id), Is.EqualTo(IntPtr.Zero));
    }

    [Test]
    public void A_canvas_on_the_GPU_samples_the_surface_as_a_texture_and_draws_its_pixels()
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();
        if (context is not CompositeContext composite)
        {
            Assert.Ignore("Skia renders through Metal only behind the composite context of a Mac with MoltenVK.");
            return;
        }

        IntPtr surface = NewSurface(out uint id, out int rowBytes);
        using HtmlFrame frame = HtmlFrame.FromSharedTexture(
            new HtmlSharedTexture(HtmlSharedTextureKind.IOSurface, id, Width, Height, rowBytes)
        )!;
        Release(surface);

        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using SKImage? image = frame.Texture!.CreateImage(composite.SkiaContext, out IDisposable? cleanup);
            using (cleanup)
            {
                Assert.That(image, Is.Not.Null);
                Assert.That(
                    image!.IsTextureBacked,
                    Is.True,
                    "The surface is a texture of Skia's Metal device, not a copy in memory."
                );
                Assert.That((image.Width, image.Height), Is.EqualTo((Width, Height)));

                // Drawn into a surface of the same context and read back: the pattern of the IOSurface, through the GPU.
                using SKSurface target = SKSurface.Create(
                    composite.SkiaContext,
                    budgeted: true,
                    new SKImageInfo(
                        Width,
                        Height,
                        SKColorType.Bgra8888,
                        SKAlphaType.Premul,
                        BitmapColorSpace.Srgb.SKColorSpace
                    )
                );
                target.Canvas.Clear(SKColors.Transparent);
                target.Canvas.DrawImage(image, 0, 0);
                using SKImage drawn = target.Snapshot();
                AssertPattern(drawn);
            }
        });
    }

    [Test]
    public void The_negative_control_a_canvas_off_the_GPU_gets_the_memory_of_the_surface_and_not_a_texture()
    {
        IntPtr surface = NewSurface(out uint id, out int rowBytes);
        using HtmlFrame frame = HtmlFrame.FromSharedTexture(
            new HtmlSharedTexture(HtmlSharedTextureKind.IOSurface, id, Width, Height, rowBytes)
        )!;
        Release(surface);

        using SKImage? image = frame.Texture!.CreateImage(null, out IDisposable? cleanup);
        using (cleanup)
        {
            Assert.That(image, Is.Not.Null);
            Assert.That(image!.IsTextureBacked, Is.False);
            AssertPattern(image);
        }
    }

    [Test]
    public void The_frame_cache_counts_a_texture_by_its_memory_and_lets_it_go_when_it_leaves()
    {
        var provider = new TextureProvider(this);
        HtmlFrameService service = HtmlFrameService.For(provider);
        // Room for two of the frames: the rows of a surface are made 256 bytes at least.
        long frameBytes = (((Width * 4) + 255) / 256 * 256L) * Height;
        service.FrameBudgetBytes = 2 * frameBytes;

        var request = new HtmlPageRequest("/page", "index.html", Width, Height);
        Counter<HtmlFrame>[] frames =
        [
            .. Enumerable
                .Range(0, 4)
                .Select(i => service.GetFrame(request, 1, i / 30.0, 30, "{}", CancellationToken.None)),
        ];
        HtmlFrame[] values = [.. frames.Select(f => f.Value)];
        foreach (Counter<HtmlFrame> frame in frames)
        {
            frame.Release();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(values.All(v => v.IsTexture), Is.True);
            Assert.That(values[0].ByteCount, Is.EqualTo(frameBytes), "A texture counts by the memory of its rows.");
            Assert.That(service.CachedFrameCount, Is.EqualTo(2), "Two of the textures fit the budget.");
            Assert.That(values[0].IsDisposed, Is.True, "The oldest left the cache, and nobody held it.");
            Assert.That(values[1].IsDisposed, Is.True);
            Assert.That(values[2].IsDisposed, Is.False);
            Assert.That(values[3].IsDisposed, Is.False);
        }

        service.Clear();
        Assert.That(values.All(v => v.IsDisposed), Is.True);
    }

    [Test]
    public void The_negative_control_a_page_that_gives_only_pixels_is_cached_as_before()
    {
        var provider = new FakeHtmlPageProvider { Duration = 10 };
        HtmlFrameService service = HtmlFrameService.For(provider);

        Counter<HtmlFrame> frame = service.GetFrame(
            new HtmlPageRequest("/page", "index.html", 8, 8),
            1,
            0,
            30,
            "{}",
            CancellationToken.None
        );
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.Value.IsTexture, Is.False);
            Assert.That(frame.Value.Bitmap, Is.Not.Null);
            Assert.That(frame.Value.ByteCount, Is.EqualTo(8 * 8 * 4));
        }

        frame.Release();
        service.Clear();
    }

    [Test]
    public void Skia_adds_a_reference_of_its_own_to_a_metal_texture_it_is_given_and_gives_it_back()
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();
        if (context is not CompositeContext composite)
        {
            Assert.Ignore("Skia renders through Metal only behind the composite context of a Mac with MoltenVK.");
            return;
        }

        IntPtr surface = NewSurface(out _, out _);
        IntPtr texture = IOSurfaceInterop.NewTexture(composite.Metal.MetalDevice, surface, Width, Height);
        Assert.That(texture, Is.Not.EqualTo(IntPtr.Zero));
        try
        {
            nuint mine = IOSurfaceInterop.RetainCount(texture);
            nuint withSkia;
            using (var backend = new GRBackendTexture(Width, Height, false, new GRMtlTextureInfo(texture)))
            {
                withSkia = IOSurfaceInterop.RetainCount(texture);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    withSkia,
                    Is.EqualTo(mine + 1),
                    "Skia retains the texture, so releasing the caller's own is the caller's to do."
                );
                Assert.That(
                    IOSurfaceInterop.RetainCount(texture),
                    Is.EqualTo(mine),
                    "and gives its reference back with the backend texture."
                );
            }
        }
        finally
        {
            IOSurfaceInterop.ReleaseObject(texture);
        }
    }

    [Test]
    public void A_texture_that_skia_does_not_take_is_given_back_once()
    {
        IGraphicsContext context = VulkanTestEnvironment.EnsureAvailable();
        if (context is not CompositeContext composite)
        {
            Assert.Ignore("Skia renders through Metal only behind the composite context of a Mac with MoltenVK.");
            return;
        }

        IntPtr surface = NewSurface(out _, out _);
        IntPtr texture = IOSurfaceInterop.NewTexture(composite.Metal.MetalDevice, surface, Width, Height);
        Assert.That(texture, Is.Not.EqualTo(IntPtr.Zero));

        // A context of its own that has been given up takes no texture: Skia answers null, and calls the release callback all the same.
        using var abandoned = new MetalContext(composite.Metal.MetalDevice);
        abandoned.SkiaContext.AbandonContext();

        // Two references more than the one that is handed over, so that a release too many is counted and not suffered.
        MacSurfaces.Retain(texture);
        MacSurfaces.Retain(texture);
        nuint before = IOSurfaceInterop.RetainCount(texture);
        SKImage? image = null;
        nuint after = 0;
        try
        {
            image = MetalIOSurfaceTexture.WrapTexture(abandoned.SkiaContext, texture, Width, Height);
            after = IOSurfaceInterop.RetainCount(texture);
        }
        finally
        {
            image?.Dispose();
            for (nuint i = 0; i < after; i++)
            {
                IOSurfaceInterop.ReleaseObject(texture);
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(image, Is.Null, "A context that was abandoned makes no image.");
            Assert.That(
                after,
                Is.EqualTo(before - 1),
                "The callback gives back the one reference that was handed over: not none, and not twice."
            );
        }
    }

    // ---- surfaces ----

    private IntPtr NewSurface(out uint id, out int rowBytes)
    {
        IntPtr surface = MacSurfaces.Create(Width, Height, out rowBytes);
        _surfaces.Add(surface);
        id = MacSurfaces.GetId(surface);
        // The left half is opaque red, the right half is left transparent: premultiplied BGRA.
        MacSurfaces.Fill(surface, Width, Height, rowBytes);
        return surface;
    }

    private void Release(IntPtr surface)
    {
        _surfaces.Remove(surface);
        MacSurfaces.Release(surface);
    }

    private static void AssertPattern(SKImage image)
    {
        var info = new SKImageInfo(
            Width,
            Height,
            SKColorType.Bgra8888,
            SKAlphaType.Premul,
            BitmapColorSpace.Srgb.SKColorSpace
        );
        byte[] pixels = new byte[Width * Height * 4];
        fixed (byte* pointer = pixels)
        {
            Assert.That(image.ReadPixels(info, (IntPtr)pointer, Width * 4, 0, 0), Is.True);
        }

        using (Assert.EnterMultipleScope())
        {
            foreach ((int x, int y) in new[] { (0, 0), (10, 5), (Width / 2 - 1, Height - 1) })
            {
                int offset = ((y * Width) + x) * 4;
                Assert.That(
                    pixels.AsSpan(offset, 4).ToArray(),
                    Is.EqualTo(new byte[] { 0, 0, 255, 255 }),
                    $"Opaque red at ({x},{y})."
                );
            }

            foreach ((int x, int y) in new[] { (Width / 2, 0), (Width - 1, Height - 1) })
            {
                int offset = ((y * Width) + x) * 4;
                Assert.That(
                    pixels.AsSpan(offset, 4).ToArray(),
                    Is.EqualTo(new byte[] { 0, 0, 0, 0 }),
                    $"Transparent at ({x},{y})."
                );
            }
        }
    }

    /// <summary>A page that draws each frame into a new IOSurface and hands it over, as the worker does.</summary>
    private sealed class TextureProvider(HtmlTextureFrameTests owner) : IHtmlPageProvider
    {
        public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken) => new Page(owner);

        private sealed class Page(HtmlTextureFrameTests owner) : IHtmlPage
        {
            public bool HasFrameContract => true;

            public double? Duration => 10;

            public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken) =>
                throw new NotSupportedException("This page draws textures.");

            public HtmlFrame RenderFrame(double seconds, string? variablesJson, CancellationToken cancellationToken)
            {
                IntPtr surface = owner.NewSurface(out uint id, out int rowBytes);
                HtmlFrame frame = HtmlFrame.FromSharedTexture(
                    new HtmlSharedTexture(HtmlSharedTextureKind.IOSurface, id, Width, Height, rowBytes)
                )!;
                owner.Release(surface);
                return frame;
            }

            public void Dispose() { }
        }
    }

    /// <summary>What a test needs to make a surface the way the worker does.</summary>
    private static class MacSurfaces
    {
        private const string IOSurface = "/System/Library/Frameworks/IOSurface.framework/IOSurface";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

        public static IntPtr Create(int width, int height, out int rowBytes)
        {
            rowBytes = (width * 4 + 255) / 256 * 256;
            IntPtr dictionary = CFDictionaryCreateMutable(
                IntPtr.Zero,
                IntPtr.Zero,
                Symbol(CoreFoundation, "kCFTypeDictionaryKeyCallBacks"),
                Symbol(CoreFoundation, "kCFTypeDictionaryValueCallBacks")
            );
            try
            {
                Set(dictionary, Constant(IOSurface, "kIOSurfaceWidth"), width);
                Set(dictionary, Constant(IOSurface, "kIOSurfaceHeight"), height);
                Set(dictionary, Constant(IOSurface, "kIOSurfaceBytesPerElement"), 4);
                Set(dictionary, Constant(IOSurface, "kIOSurfaceBytesPerRow"), rowBytes);
                Set(dictionary, Constant(IOSurface, "kIOSurfacePixelFormat"), unchecked((int)0x42475241));
                CFDictionarySetValue(
                    dictionary,
                    Constant(IOSurface, "kIOSurfaceIsGlobal"),
                    Constant(CoreFoundation, "kCFBooleanTrue")
                );
                IntPtr surface = IOSurfaceCreate(dictionary);
                Assert.That(surface, Is.Not.EqualTo(IntPtr.Zero), "The test could not make a surface.");
                return surface;
            }
            finally
            {
                CFRelease(dictionary);
            }
        }

        public static uint GetId(IntPtr surface) => IOSurfaceGetID(surface);

        public static void Fill(IntPtr surface, int width, int height, int rowBytes)
        {
            Assert.That(IOSurfaceLock(surface, 0, null), Is.Zero);
            try
            {
                byte* pixels = (byte*)IOSurfaceGetBaseAddress(surface);
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        byte* p = pixels + ((long)y * rowBytes) + (x * 4);
                        bool opaque = x < width / 2;
                        p[0] = 0;
                        p[1] = 0;
                        p[2] = opaque ? (byte)255 : (byte)0;
                        p[3] = opaque ? (byte)255 : (byte)0;
                    }
                }
            }
            finally
            {
                IOSurfaceUnlock(surface, 0, null);
            }
        }

        public static void Release(IntPtr surface) => CFRelease(surface);

        public static void Retain(IntPtr value) => CFRetain(value);

        private static void Set(IntPtr dictionary, IntPtr key, int value)
        {
            IntPtr number = CFNumberCreate(IntPtr.Zero, 3, &value);
            CFDictionarySetValue(dictionary, key, number);
            CFRelease(number);
        }

        private static IntPtr Symbol(string library, string name) =>
            NativeLibrary.GetExport(NativeLibrary.Load(library), name);

        private static IntPtr Constant(string library, string name) => Marshal.ReadIntPtr(Symbol(library, name));

        [DllImport(IOSurface)]
        private static extern IntPtr IOSurfaceCreate(IntPtr properties);

        [DllImport(IOSurface)]
        private static extern uint IOSurfaceGetID(IntPtr surface);

        [DllImport(IOSurface)]
        private static extern int IOSurfaceLock(IntPtr surface, uint options, uint* seed);

        [DllImport(IOSurface)]
        private static extern int IOSurfaceUnlock(IntPtr surface, uint options, uint* seed);

        [DllImport(IOSurface)]
        private static extern void* IOSurfaceGetBaseAddress(IntPtr surface);

        [DllImport(CoreFoundation)]
        private static extern IntPtr CFDictionaryCreateMutable(
            IntPtr allocator,
            IntPtr capacity,
            IntPtr keyCallBacks,
            IntPtr valueCallBacks
        );

        [DllImport(CoreFoundation)]
        private static extern void CFDictionarySetValue(IntPtr dictionary, IntPtr key, IntPtr value);

        [DllImport(CoreFoundation)]
        private static extern IntPtr CFNumberCreate(IntPtr allocator, int type, int* value);

        [DllImport(CoreFoundation)]
        private static extern void CFRelease(IntPtr value);

        [DllImport(CoreFoundation)]
        private static extern IntPtr CFRetain(IntPtr value);
    }
}
