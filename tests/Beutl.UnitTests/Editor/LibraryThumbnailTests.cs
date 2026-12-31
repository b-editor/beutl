using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Editor.Services.LibraryThumbnails;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Mattes;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class LibraryThumbnailTests
{
    private LibraryService _library = null!;
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"library-thumbnail-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _library = new LibraryService();
        LibraryRegistrar.RegisterAll(_library);
    }

    [TearDown]
    public void TearDown()
    {
        _library.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    // Every effect and transition the library lists draws, and every object with a recipe, so no tile stays empty.
    [Test]
    public async Task Every_builtin_type_with_a_picture_draws_its_still_on_the_samples()
    {
        TestGpu.RequireAnyDevice();
        var failed = new List<string>();
        foreach (Type type in LibraryTypes())
        {
            using LibraryThumbnailSheet? still = await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, type, null, stillOnly: true);
            if (still == null)
                failed.Add(type.Name);
            else
                Assert.That((still.Bitmap.Width, still.Bitmap.Height), Is.EqualTo((320, 180)), type.Name);
        }

        Assert.That(failed, Is.Empty);
    }

    [Test]
    public async Task A_configured_effect_draws_with_its_factory_and_a_broken_factory_falls_back()
    {
        TestGpu.RequireAnyDevice();
        int calls = 0;
        using LibraryThumbnailSheet? still = await LibraryThumbnailRenderer.RenderAsync(
            TestFonts.RenderServices,
            typeof(Blur),
            null,
            stillOnly: true,
            createInstance: () =>
            {
                calls++;
                return new Blur { Sigma = { Value = new Size(16, 16) } };
            });
        int configuredOnlyCalls = 0;
        using LibraryThumbnailSheet? configuredOnly = await LibraryThumbnailRenderer.RenderAsync(
            TestFonts.RenderServices,
            typeof(ConfiguredOnlyThumbnailEffect),
            null,
            stillOnly: true,
            createInstance: () =>
            {
                configuredOnlyCalls++;
                return new ConfiguredOnlyThumbnailEffect(3);
            });
        LibraryThumbnailSheet? failed = await LibraryThumbnailRenderer.RenderAsync(
            TestFonts.RenderServices,
            typeof(Blur),
            null,
            stillOnly: true,
            createInstance: () => throw new InvalidOperationException("Broken configured item."));

        Assert.Multiple(() =>
        {
            Assert.That(still, Is.Not.Null);
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(configuredOnly, Is.Not.Null,
                "A configured item can use a type without a public parameterless constructor.");
            Assert.That(configuredOnlyCalls, Is.EqualTo(1));
            Assert.That(failed, Is.Null, "A factory that cannot create the instance leaves the item without a thumbnail.");
        });
    }

    [Test]
    public void Configured_thumbnails_need_a_thumbnailable_type()
    {
        Assert.Multiple(() =>
        {
            Assert.That(LibraryThumbnailRenderer.CanRender(typeof(Blur), hasInstanceFactory: true), Is.True);
            Assert.That(LibraryThumbnailRenderer.CanRender(typeof(ConfiguredOnlyThumbnailEffect)), Is.False);
            Assert.That(LibraryThumbnailRenderer.CanRender(
                typeof(ConfiguredOnlyThumbnailEffect), hasInstanceFactory: true), Is.True);
            Assert.That(LibraryThumbnailRenderer.CanRender(typeof(FilterEffect), hasInstanceFactory: true), Is.False);
            Assert.That(LibraryThumbnailRenderer.CanRender(typeof(Beutl.Audio.Effects.DelayEffect), hasInstanceFactory: true), Is.False);
            Assert.That(LibraryThumbnailRenderer.CanRender(typeof(RectShape), hasInstanceFactory: true), Is.True,
                "An object with a recipe has a look of its own.");
            Assert.That(LibraryThumbnailRenderer.CanRender(typeof(SourceVideo), hasInstanceFactory: true), Is.False,
                "One without a recipe, such as one that needs a file, has none.");
        });
    }

    // An object shows alone in the middle of the backdrop, without what the preview shows.
    [Test]
    public async Task An_object_draws_alone_on_the_backdrop()
    {
        TestGpu.RequireAnyDevice();
        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.FromFrameAsync(
            Ref<Bitmap>.Create(CreateFrame(64, 36, Colors.Red)), new PixelSize(1920, 1080));
        using LibraryThumbnailSheet still = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, typeof(RectShape), subject, stillOnly: true))!;
        Bgra8888 center = Read(still.Bitmap, 160, 90);
        Bgra8888 corner = Read(still.Bitmap, 2, 2);

        Assert.Multiple(() =>
        {
            Assert.That(center.G, Is.GreaterThan(200), "The rectangle is light.");
            Assert.That(corner.R, Is.LessThan(100), "The backdrop is dark, and the preview's red frame is not there.");
        });
    }

    // A shadow around a picture that fills the frame would be out of sight, so the effect keeps its sample there. An
    // object of the project has room around it.
    [Test]
    public async Task An_effect_that_needs_a_cut_out_keeps_its_sample_on_a_whole_frame()
    {
        TestGpu.RequireAnyDevice();
        using LibraryThumbnailSubject? frame = await LibraryThumbnailSubject.FromFrameAsync(
            Ref<Bitmap>.Create(CreateFrame(64, 36, Colors.Red)), new PixelSize(1920, 1080));
        Element element = AddElement(CreateScene(), CreateRect(400, 200, Colors.Red), 0, 4, 1);
        using LibraryThumbnailSubject? alone = await LibraryThumbnailSubject.CaptureElementAsync(TestFonts.RenderServices, element, MediaTime.FromSeconds(1));

        async Task<LibraryThumbnailSheet> Draw(LibraryThumbnailSubject? subject)
            => (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, typeof(DropShadow), subject, stillOnly: true))!;

        using LibraryThumbnailSheet onSample = await Draw(null), onFrame = await Draw(frame), onObject = await Draw(alone);

        Assert.Multiple(() =>
        {
            Assert.That(Difference(onFrame.Bitmap, onSample.Bitmap), Is.LessThan(1));
            Assert.That(CountRed(onObject.Bitmap, 90), Is.GreaterThan(100), "The object itself has the shadow.");
        });
    }

    // Every sample picture is in the assembly and decodes: a photograph or a clip covers the whole 1920 x 1080 frame at
    // two thirds of its size, and a cut-out fits in it, clear at its corners.
    [Test]
    public void Every_sample_picture_opens()
    {
        var pictures = Enum.GetValues<LibraryThumbnailSample>()
            .Select(sample => (Name: sample.ToString(), Source: LibraryThumbnailSamples.GetSource(sample),
                IsCutOut: sample is LibraryThumbnailSample.Object or LibraryThumbnailSample.Text))
            .Append(("Outgoing clip", LibraryThumbnailSamples.GetClipSource(incoming: false), false))
            .Append(("Incoming clip", LibraryThumbnailSamples.GetClipSource(incoming: true), false));

        Assert.Multiple(() =>
        {
            foreach ((string name, ImageSource source, bool isCutOut) in pictures)
            {
                using ImageSource.Resource resource = source.ToResource(new CompositionContext(MediaTime.Zero));
                Assert.That(resource.IsOffline, Is.False, name);
                Bitmap bitmap = resource.Bitmap!;
                if (isCutOut)
                {
                    Assert.That(bitmap.Width, Is.LessThanOrEqualTo(1280), name);
                    Assert.That(bitmap.Height, Is.LessThanOrEqualTo(720), name);
                    Assert.That(Read(bitmap, 0, 0).A, Is.LessThan(16), $"{name} is clear around what it shows.");
                }
                else
                {
                    Assert.That((bitmap.Width, bitmap.Height), Is.EqualTo((1280, 720)), name);
                }
            }
        });
    }

    // A recipe picks the sample its effect shows best on. A chroma key removes its sample's green screen, none of it
    // at first and all of it by the still.
    [Test]
    public async Task A_recipe_picks_the_sample_its_effect_is_shown_on()
    {
        TestGpu.RequireAnyDevice();
        LibraryThumbnailRecipes.Register<LibraryThumbnailTestEffect>(LibraryThumbnailSample.GreenScreen, (_, _) => { });
        try
        {
            using LibraryThumbnailSheet plain = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices,
                typeof(LibraryThumbnailTestEffect), null, stillOnly: true))!;
            using LibraryThumbnailSheet keyed = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices,
                typeof(ChromaKey), null, stillOnly: false))!;
            using Bitmap first = keyed.Bitmap.ExtractSubset(keyed.Layout.GetFrameRect(0));
            using Bitmap still = keyed.Bitmap.ExtractSubset(keyed.Layout.GetFrameRect(keyed.Layout.StillIndex));

            Assert.Multiple(() =>
            {
                Assert.That(CountScreenGreen(plain.Bitmap), Is.EqualTo(CornerSize * CornerSize),
                    "The green screen shows in the corner.");
                Assert.That(CountScreenGreen(first), Is.EqualTo(CornerSize * CornerSize), "The key removes none of it at first.");
                Assert.That(CountScreenGreen(still), Is.Zero, "By the still the key has removed all of it.");
                Assert.That(LibraryThumbnailRecipes.Find(typeof(Blur))!.Sample, Is.EqualTo(LibraryThumbnailSample.Landscape),
                    "A recipe registered without a sample is shown on the landscape.");
            });
        }
        finally
        {
            LibraryThumbnailRecipes.Unregister<LibraryThumbnailTestEffect>();
        }
    }

    // The removal of backgrounds is shown by a key on the screen of its sample, whatever the project has, so drawing the
    // library needs no model and hands it no picture.
    [Test]
    public async Task The_removal_of_backgrounds_is_shown_on_its_sample_without_a_model()
    {
        TestGpu.RequireAnyDevice();
        var mattes = new CountingMattes();
        var decoders = new DecoderRegistry(new()) { BackgroundMattes = mattes };
        // An element of the project, which another effect of the library would be shown on.
        Element element = AddElement(CreateScene(), CreateRect(400, 200, Colors.Red), 0, 4, 1);
        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.CaptureElementAsync(TestFonts.RenderServices, element, MediaTime.FromSeconds(1));
        using LibraryThumbnailSheet sheet = (await LibraryThumbnailRenderer.RenderAsync(
            TestFonts.RenderServices with { Decoders = decoders }, typeof(BackgroundRemoval), subject))!;
        using Bitmap first = sheet.Bitmap.ExtractSubset(sheet.Layout.GetFrameRect(0));
        using Bitmap still = sheet.Bitmap.ExtractSubset(sheet.Layout.GetFrameRect(sheet.Layout.StillIndex));

        Assert.Multiple(() =>
        {
            Assert.That(CountScreenGreen(first), Is.EqualTo(CornerSize * CornerSize), "The background is there at first.");
            Assert.That(CountScreenGreen(still), Is.Zero, "By the still it is gone.");
            Assert.That(mattes.Asked, Is.Zero);
        });
    }

    // A recipe moves the effect from nothing at the start to the most at the frame shown at rest.
    [Test]
    public async Task A_recipe_moves_the_effect_between_the_first_frame_and_the_still()
    {
        TestGpu.RequireAnyDevice();
        using LibraryThumbnailSheet sheet = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, typeof(Invert)))!;
        using Bitmap first = sheet.Bitmap.ExtractSubset(sheet.Layout.GetFrameRect(0));
        using Bitmap still = sheet.Bitmap.ExtractSubset(sheet.Layout.GetFrameRect(sheet.Layout.StillIndex));

        Assert.That(Difference(first, still), Is.GreaterThan(40), "The still inverts what the first frame leaves alone.");
    }

    // The library shows effects on the frame the preview has drawn, taken as it is rather than drawn again.
    [Test]
    public async Task An_effect_draws_on_the_previews_frame()
    {
        TestGpu.RequireAnyDevice();
        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.FromFrameAsync(
            Ref<Bitmap>.Create(CreateFrame(960, 540, Colors.Red)), new PixelSize(1920, 1080));
        using LibraryThumbnailSheet still = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, typeof(Invert), subject, stillOnly: true))!;
        Bgra8888 center = Read(still.Bitmap, 160, 90);

        Assert.Multiple(() =>
        {
            Assert.That(subject!.EffectPicture!.Size, Is.EqualTo(new Size(1920, 1080)), "The frame covers the project's frame.");
            Assert.That(subject.EffectArea, Is.EqualTo(new Size(1920, 1080)), "Nothing is left around it.");
            Assert.That(center.R, Is.LessThan(60), "The red frame is inverted to cyan.");
            Assert.That(center.G, Is.GreaterThan(200));
            Assert.That(center.B, Is.GreaterThan(200));
        });
    }

    // A temporal effect draws its input again at other times, so its independent sessions must open the picture too.
    [TestCase(typeof(MotionBlur))]
    [TestCase(typeof(Echo))]
    [TestCase(typeof(SteppedMotion))]
    public async Task A_temporal_effect_draws_the_picture_it_samples_again(Type effectType)
    {
        TestGpu.RequireAnyDevice();
        Element element = AddElement(CreateScene(), CreateRect(1920, 1080, Colors.Blue), 0, 4, 0);
        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.CaptureElementAsync(TestFonts.RenderServices, element, MediaTime.FromSeconds(1));
        using LibraryThumbnailSheet still = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, effectType, subject, stillOnly: true))!;
        Bgra8888 center = Read(still.Bitmap, 160, 90);

        Assert.Multiple(() =>
        {
            Assert.That(center.B, Is.GreaterThan(200), "The blue element, moving.");
            Assert.That(center.R, Is.LessThan(60), "Not the dark and red placeholder.");
        });
    }

    // The preview's frame goes to a sample clip, since the project has no second clip to go to, and comes back, so the loop
    // has no jump.
    [Test]
    public async Task A_transition_goes_from_the_previews_frame_to_a_sample_and_back()
    {
        TestGpu.RequireAnyDevice();
        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.FromFrameAsync(
            Ref<Bitmap>.Create(CreateFrame(64, 36, Colors.Red)), new PixelSize(1920, 1080));
        using LibraryThumbnailSheet sheet = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, typeof(CrossDissolveTransition), subject, stillOnly: false))!;
        using LibraryThumbnailSheet samples = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, typeof(CrossDissolveTransition), null, stillOnly: false))!;
        int hold = (int)Math.Round(LibraryThumbnailRenderer.TransitionHold.ToSeconds() * 24);
        int length = (int)Math.Round(LibraryThumbnailRenderer.TransitionLength.ToSeconds() * 24);
        int gone = hold + length + (hold / 2);

        static Bitmap Frame(LibraryThumbnailSheet sheet, int index) => sheet.Bitmap.ExtractSubset(sheet.Layout.GetFrameRect(index));
        using Bitmap first = Frame(sheet, 0), other = Frame(sheet, gone), sample = Frame(samples, gone), last = Frame(sheet, sheet.Layout.FrameCount - 1);

        Assert.Multiple(() =>
        {
            Assert.That(CountRed(first, 90), Is.EqualTo(320), "The frame shows first.");
            Assert.That(Difference(other, sample), Is.LessThan(2), "It has gone to the sample clip.");
            Assert.That(Difference(other, first), Is.GreaterThan(20));
            Assert.That(Read(last, 160, 90).R, Is.GreaterThan(200), "It is back in as the loop ends.");
        });
    }

    // A side alone, such as the start of the first element, goes out to nothing the way it comes in, played backwards. A
    // slide moves the incoming side over a still outgoing one, so going out to nothing it would leave the frame whole until
    // it vanished.
    [Test]
    public async Task A_side_alone_goes_out_the_way_it_comes_in()
    {
        TestGpu.RequireAnyDevice();
        Element first = AddElement(CreateScene(), CreateRect(1920, 1080, Colors.Red), 0, 2, 0);
        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.CaptureEdgeAsync(TestFonts.RenderServices, first, ElementEdge.Start);
        using LibraryThumbnailSheet sheet = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, typeof(SlideTransition), subject, stillOnly: false))!;
        int hold = (int)Math.Round(LibraryThumbnailRenderer.TransitionHold.ToSeconds() * 24);
        int length = (int)Math.Round(LibraryThumbnailRenderer.TransitionLength.ToSeconds() * 24);

        int Covered(int index)
        {
            using Bitmap frame = sheet.Bitmap.ExtractSubset(sheet.Layout.GetFrameRect(index));
            int covered = 0;
            for (int y = 0; y < frame.Height; y++)
            {
                covered += CountRed(frame, y);
            }

            return covered;
        }

        const int Whole = 320 * 180;
        Assert.Multiple(() =>
        {
            Assert.That(Covered(0), Is.GreaterThan(Whole * 0.95), "The frame shows whole first.");
            Assert.That(Covered(hold + (length / 2)), Is.InRange(Whole / 4, Whole * 3 / 4), "Half way out, half of it has left.");
            Assert.That(Covered(hold + length + (hold / 2)), Is.Zero, "It has gone out to nothing.");
            Assert.That(Covered(sheet.Layout.FrameCount - 1), Is.GreaterThan(Whole * 0.8), "It is back in as the loop ends.");
        });
    }

    // An effect picker shows effects on the object it adds to, cropped to what it draws, at the size it has in the
    // project, with room around it in the thumbnail.
    [TestCase(1920, 1080)]
    [TestCase(3840, 2160)]
    [TestCase(7680, 4320)]
    public async Task An_element_is_captured_alone_at_its_size_in_the_project(int width, int height)
    {
        TestGpu.RequireAnyDevice();
        Scene scene = CreateScene(width, height);
        AddElement(scene, CreateRect(width, height, Colors.Blue), 0, 4, 0);
        Element small = AddElement(scene, CreateRect(400, 200, Colors.Red), 0, 4, 1);

        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.CaptureElementAsync(TestFonts.RenderServices, small, MediaTime.FromSeconds(1));
        LibraryThumbnailSubject.Picture picture = subject!.EffectPicture!;
        Bitmap captured = picture.Image;
        Bgra8888 center = Read(captured, captured.Width / 2, captured.Height / 2);
        Bgra8888 corner = Read(captured, 1, 1);

        // The room on every side is 12% of the longer side: 48 units around 400 x 200.
        Assert.Multiple(() =>
        {
            Assert.That(picture.Size.Width, Is.EqualTo(400).Within(2));
            Assert.That(picture.Size.Height, Is.EqualTo(200).Within(2));
            Assert.That(picture.Pixels.Width, Is.EqualTo(400).Within(2), "A small object is captured at the project's own density.");
            Assert.That(subject.EffectArea.Width, Is.EqualTo(496).Within(3));
            Assert.That(subject.EffectArea.Height, Is.EqualTo(296).Within(3));
            Assert.That(center.R, Is.GreaterThan(200), "The element itself, without the layer beneath.");
            Assert.That(corner.R, Is.GreaterThan(200), "Nothing is kept around what it draws.");
        });
    }

    [TestCase(1f)]
    [TestCase(0.75f)]
    public async Task A_region_render_matches_the_frame_at_a_fractional_edge(float scale)
    {
        TestGpu.RequireAnyDevice();
        Scene scene = CreateScene();
        RectShape shape = CreateRect(400, 200, Colors.Red);
        shape.AlignmentX.Value = AlignmentX.Right;
        shape.AlignmentY.Value = AlignmentY.Bottom;
        shape.Transform.Value = new TranslateTransform(40.5f, -15.25f);
        shape.FilterEffect.Value = new DropShadow
        {
            Position = { Value = new Point(-35, 45) },
            Sigma = { Value = new Size(6, 6) },
            Color = { Value = Colors.Blue },
        };
        AddElement(scene, shape, 0, 4, 0);

        await RenderThread.Dispatcher.InvokeAsync(() =>
        {
            using var renderer = LibraryThumbnailRenderer.CreateRenderer(scene, TestFonts.RenderServices, scale);
            CompositionFrame frame = renderer.Compositor.EvaluateGraphics(MediaTime.FromSeconds(1));
            var targets = new RecordingTargetFactory();
            using RenderNodeRasterization raster = LibraryThumbnailSubject.RasterizeObject(frame, scale, targets);
            using Bitmap region = ToBgra(raster.Bitmap!);
            var bounds = new PixelRect(
                (int)MathF.Round(raster.Bounds.X * scale), (int)MathF.Round(raster.Bounds.Y * scale), region.Width, region.Height);
            Assert.That(bounds.Right, Is.EqualTo(renderer.DeviceSize.Width));
            Assert.That(targets.Sizes, Does.Contain(bounds.Size));
            Assert.That(targets.Sizes, Has.All.Matches<PixelSize>(size => size.Width <= 512 && size.Height <= 512));

            renderer.Render(frame);
            using Bitmap snapshot = renderer.Snapshot();
            using Bitmap reference = ToBgra(snapshot);
            using Bitmap expectedRegion = reference.ExtractSubset(bounds);
            Assert.That(Difference(region, expectedRegion), Is.LessThanOrEqualTo(0.1));

            // Include alpha and verify the entire frame so clipping the shadow cannot pass the cropped comparison.
            int largestAlphaDifference = 0;
            for (int y = 0; y < reference.Height; y++)
            {
                ReadOnlySpan<Bgra8888> row = reference.GetRow<Bgra8888>(y);
                ReadOnlySpan<Bgra8888> cropped = y >= bounds.Y && y < bounds.Bottom ? region.GetRow<Bgra8888>(y - bounds.Y) : [];
                for (int x = 0; x < row.Length; x++)
                {
                    byte alpha = !cropped.IsEmpty && x >= bounds.X && x < bounds.Right ? cropped[x - bounds.X].A : (byte)0;
                    largestAlphaDifference = Math.Max(largestAlphaDifference, Math.Abs(row[x].A - alpha));
                }
            }

            Assert.That(largestAlphaDifference, Is.LessThanOrEqualTo(2));
        });
    }

    [Test]
    public async Task A_frame_sized_image_with_small_coverage_keeps_the_probe_when_detail_would_be_too_large()
    {
        TestGpu.RequireAnyDevice();
        Scene scene = CreateScene(3840, 2160);
        using var image = new Bitmap(640, 360, BitmapColorType.Bgra8888, BitmapAlphaType.Premul);
        for (int y = 170; y < 190; y++)
            image.GetRow<Bgra8888>(y).Slice(300, 40).Fill(new Bgra8888(255, 0, 0, 255));

        string path = Path.Combine(_directory, "transparent.png");
        Assert.That(image.Save(path, EncodedImageFormat.Png), Is.True);
        var source = new SourceImage
        {
            Source = { Value = ImageSource.Open(new Uri(path)) },
            Transform = { Value = new ScaleTransform(600, 600) },
        };
        Element element = AddElement(scene, source, 0, 4, 0);
        await RenderThread.Dispatcher.InvokeAsync(() =>
        {
            using var compositor = new SceneCompositor(scene, TestFonts.RenderServices);
            CompositionFrame frame = compositor.EvaluateGraphics(MediaTime.FromSeconds(1));
            var targets = new RecordingTargetFactory();
            Assert.Throws<RenderTargetAllocationException>(() =>
            {
                using var raster = LibraryThumbnailSubject.RasterizeObject(frame, 1f, targets);
            });
            Assert.That(targets.Sizes, Is.Empty);
        });

        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.CaptureElementAsync(
            TestFonts.RenderServices, element, MediaTime.FromSeconds(1));
        LibraryThumbnailSubject.Picture picture = subject!.EffectPicture!;
        // The probe's sampling can cover a neighboring pixel at the edge of the patch.
        Assert.That(picture.Pixels.Width, Is.EqualTo(40).Within(2));
        Assert.That(picture.Pixels.Height, Is.EqualTo(20).Within(2));
        Assert.That(picture.Size, Is.EqualTo(picture.Pixels.ToSize(640f / 3840)));
    }

    // An effect applies to content at the size it has in the project and to its own bounds, and only the result is
    // scaled down: a crop of 100 units from each side leaves half of a 400-unit object, however small the thumbnail
    // shows it.
    [Test]
    public async Task An_effect_applies_at_the_size_content_has_in_the_project()
    {
        TestGpu.RequireAnyDevice();
        Scene scene = CreateScene();
        Element small = AddElement(scene, CreateRect(400, 200, Colors.Red), 0, 4, 1);
        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.CaptureElementAsync(TestFonts.RenderServices, small, MediaTime.FromSeconds(1));
        LibraryThumbnailRecipes.Register<Clipping>((effect, _) =>
        {
            effect.Left.Value = 100;
            effect.Right.Value = 100;
        });
        try
        {
            using LibraryThumbnailSheet still = (await LibraryThumbnailRenderer.RenderAsync(TestFonts.RenderServices, typeof(Clipping), subject, stillOnly: true))!;
            PixelSize frame = LibraryThumbnailRenderer.FrameAround(subject!.EffectArea);
            float unit = 320f / frame.Width;

            Assert.That(CountRed(still.Bitmap, 90), Is.EqualTo(200 * unit).Within(3));
        }
        finally
        {
            // Puts the built-in recipes back.
            BuiltInLibraryThumbnailRecipes.Register();
        }
    }

    // Content shows in the smallest 16:9 frame that holds it, in whole steps, so its own size is kept.
    [TestCase(1920, 1080, 1920, 1080)]
    [TestCase(3840, 2160, 3840, 2160)]
    [TestCase(1080, 1920, 3424, 1926)]
    [TestCase(496, 296, 528, 297)]
    public void Content_is_framed_in_16_by_9_around_its_own_size(float width, float height, int frameWidth, int frameHeight)
    {
        Assert.That(LibraryThumbnailRenderer.FrameAround(new Size(width, height)), Is.EqualTo(new PixelSize(frameWidth, frameHeight)));
    }

    // A transition picker shows transitions between the two sides of the edge it sets, or one side and nothing.
    [Test]
    public async Task An_edge_is_captured_as_its_two_sides()
    {
        TestGpu.RequireAnyDevice();
        Scene scene = CreateScene();
        Element first = AddElement(scene, CreateRect(1920, 1080, Colors.Red), 0, 2, 0);
        Element second = AddElement(scene, CreateRect(1920, 1080, Colors.Blue), 2, 2, 0);

        using LibraryThumbnailSubject? between = await LibraryThumbnailSubject.CaptureEdgeAsync(TestFonts.RenderServices, second, ElementEdge.Start);
        using LibraryThumbnailSubject? before = await LibraryThumbnailSubject.CaptureEdgeAsync(TestFonts.RenderServices, first, ElementEdge.Start);
        using LibraryThumbnailSubject? after = await LibraryThumbnailSubject.CaptureEdgeAsync(TestFonts.RenderServices, second, ElementEdge.End);

        Bitmap from = between!.TransitionFrom!.Image;
        Bitmap to = between.TransitionTo!.Image;
        Assert.Multiple(() =>
        {
            Assert.That(Read(from, 10, 10).R, Is.GreaterThan(200), "The outgoing side is the clip before.");
            Assert.That(Read(to, 10, 10).B, Is.GreaterThan(200), "The incoming side is the clip after.");
            Assert.That(between.TransitionFrom.Size, Is.EqualTo(new Size(1920, 1080)));
            Assert.That(before!.TransitionFrom, Is.Null);
            Assert.That(before.TransitionTo, Is.Not.Null);
            Assert.That(after!.TransitionFrom, Is.Not.Null);
            Assert.That(after.TransitionTo, Is.Null);
        });
    }

    // Replacing a transition, each side is captured without the transitions it has, which would fade it in or out at
    // the edge it is drawn at.
    [Test]
    public async Task An_edge_is_captured_without_the_transitions_it_has()
    {
        TestGpu.RequireAnyDevice();
        Scene scene = CreateScene();
        Element first = AddElement(scene, CreateRect(1920, 1080, Colors.Red), 0, 2, 0);
        Element second = AddElement(scene, CreateRect(1920, 1080, Colors.Blue), 2, 2, 0);
        first.ExitTransition.Value = new FadeTransition();
        second.EnterTransition.Value = new CrossDissolveTransition();

        using LibraryThumbnailSubject? edge = await LibraryThumbnailSubject.CaptureEdgeAsync(TestFonts.RenderServices, second, ElementEdge.Start);

        Assert.Multiple(() =>
        {
            Assert.That(edge!.TransitionFrom, Is.Not.Null, "The outgoing side is not faded out.");
            Assert.That(edge.TransitionTo, Is.Not.Null, "The incoming side is not faded in.");
        });
        Bgra8888 from = Read(edge!.TransitionFrom!.Image, 10, 10);
        Bgra8888 to = Read(edge.TransitionTo!.Image, 10, 10);
        Assert.Multiple(() =>
        {
            Assert.That(from.R, Is.GreaterThan(240), "The clip before.");
            Assert.That(from.A, Is.GreaterThan(250), "Whole, not part of the way out.");
            Assert.That(to.B, Is.GreaterThan(240), "The clip after.");
            Assert.That(to.A, Is.GreaterThan(250), "Whole, not part of the way in.");
        });
    }

    // An element is captured at the time the project shows it, so an animation on the scene's clock reads that time
    // rather than one counted from the element's start.
    [Test]
    public async Task An_element_is_captured_at_the_time_the_project_shows()
    {
        TestGpu.RequireAnyDevice();
        Scene scene = CreateScene();
        RectShape rect = CreateRect(100, 200, Colors.Red);
        rect.Width.SetKeyFrameAnimation(TestAnimations.Linear(100f, 1100f, MediaTime.FromSeconds(10), useGlobalClock: true));
        Element element = AddElement(scene, rect, 2, 2, 0);

        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.CaptureElementAsync(TestFonts.RenderServices, element, MediaTime.FromSeconds(3));

        // At 3 seconds on the scene's clock the rectangle is 400 units wide; 1 second from its start would make it 200.
        Assert.That(subject!.EffectPicture!.Size.Width, Is.EqualTo(400).Within(4));
    }

    // Where nothing is drawn, the thumbnails fall back to the samples.
    [Test]
    public async Task A_frame_with_nothing_drawn_leaves_the_samples()
    {
        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.FromFrameAsync(
            Ref<Bitmap>.Create(new Bitmap(64, 36)), new PixelSize(1920, 1080));
        using LibraryThumbnailSubject? none = await LibraryThumbnailSubject.FromFrameAsync(null, new PixelSize(1920, 1080));

        Assert.Multiple(() =>
        {
            Assert.That(subject!.EffectPicture, Is.Null);
            Assert.That(subject.HasTransitionSides, Is.False);
            Assert.That(none, Is.Null);
        });
    }

    // A picture is kept in memory, so the project's content is never written to disk, not even to the temp folder.
    [Test]
    public async Task A_capture_is_kept_in_memory()
    {
        using LibraryThumbnailSubject? subject = await LibraryThumbnailSubject.FromFrameAsync(
            Ref<Bitmap>.Create(CreateFrame(64, 36, Colors.Red)), new PixelSize(1920, 1080));

        Assert.That(subject!.EffectPicture!.Source.Uri.Scheme, Is.EqualTo("data"));
    }

    [Test]
    public void A_recipe_is_registered_and_removed_with_its_assembly()
    {
        var changed = new List<Type>();
        void OnChanged(IReadOnlyList<Type> types) => changed.AddRange(types);
        LibraryThumbnailRecipes.Changed += OnChanged;
        try
        {
            LibraryThumbnailRecipes.Register<LibraryThumbnailTestEffect>((effect, context) => effect.Amount.Value = 1);
            Assert.That(LibraryThumbnailRecipes.Find(typeof(LibraryThumbnailTestEffect)), Is.Not.Null);

            TypeUnloadNotifier.NotifyUnloading([typeof(LibraryThumbnailTestEffect)]);

            Assert.Multiple(() =>
            {
                Assert.That(LibraryThumbnailRecipes.Find(typeof(LibraryThumbnailTestEffect)), Is.Null);
                Assert.That(changed, Is.EqualTo(new[] { typeof(LibraryThumbnailTestEffect), typeof(LibraryThumbnailTestEffect) }));
            });
        }
        finally
        {
            LibraryThumbnailRecipes.Changed -= OnChanged;
            LibraryThumbnailRecipes.Unregister<LibraryThumbnailTestEffect>();
        }
    }

    // A built-in recipe is for a type the library lists, so none is left behind by a renamed or removed one.
    [Test]
    public void Every_builtin_recipe_is_for_a_listed_type()
    {
        HashSet<Type> listed =
        [
            .. _library.GetTypesFromFormat(KnownLibraryItemFormats.FilterEffect),
            .. _library.GetTypesFromFormat(KnownLibraryItemFormats.EngineObject),
        ];
        Type[] withRecipes = typeof(FilterEffect).Assembly.GetTypes()
            .Where(type => LibraryThumbnailRecipes.Find(type) != null)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(withRecipes, Is.Not.Empty);
            Assert.That(withRecipes.Where(type => !listed.Contains(type)), Is.Empty);
        });
    }

    private IEnumerable<Type> LibraryTypes()
    {
        return _library.GetTypesFromFormat(KnownLibraryItemFormats.FilterEffect)
            .Concat(_library.GetTypesFromFormat(KnownLibraryItemFormats.ClipTransition))
            .Concat(_library.GetTypesFromFormat(KnownLibraryItemFormats.EngineObject).Where(LibraryThumbnailRenderer.CanRender))
            .OrderBy(type => type.FullName);
    }

    private Scene CreateScene(int width = 1920, int height = 1080)
    {
        return new Scene(width, height, string.Empty)
        {
            Duration = { Value = MediaTime.FromSeconds(4) },
            Uri = new Uri(Path.Combine(_directory, $"{Guid.NewGuid():N}.scene")),
        };
    }

    private Element AddElement(Scene scene, Drawable drawable, double start, double length, int zIndex)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(length) },
            ZIndex = { Value = zIndex },
            Uri = new Uri(Path.Combine(_directory, $"{Guid.NewGuid():N}.belm")),
        };
        element.AddObject(drawable);
        scene.Children.Add(element);
        return element;
    }

    // A frame as the preview draws one: every pixel of one color.
    private static Bitmap CreateFrame(int width, int height, Color color)
    {
        var bitmap = new Bitmap(width, height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul);
        for (int y = 0; y < height; y++)
        {
            bitmap.GetRow<Bgra8888>(y).Fill(new Bgra8888(color.R, color.G, color.B, color.A));
        }

        return bitmap;
    }

    private const int CornerSize = 32;

    // The pixels of a green screen's green in the top left corner of a thumbnail, where the green screen sample shows
    // its backdrop alone.
    private static int CountScreenGreen(Bitmap bitmap)
    {
        using Bitmap converted = bitmap.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
        int count = 0;
        for (int y = 0; y < CornerSize; y++)
        {
            foreach (Bgra8888 pixel in converted.GetRow<Bgra8888>(y)[..CornerSize])
            {
                if (pixel.G > pixel.R + 100 && pixel.G > pixel.B + 60)
                    count++;
            }
        }

        return count;
    }

    // The red pixels on row `y`.
    private static int CountRed(Bitmap bitmap, int y)
    {
        using Bitmap converted = bitmap.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
        int count = 0;
        foreach (Bgra8888 pixel in converted.GetRow<Bgra8888>(y))
        {
            if (pixel.R > 160 && pixel.G < 90 && pixel.B < 90)
                count++;
        }

        return count;
    }

    private static RectShape CreateRect(float width, float height, Color color)
    {
        return new RectShape
        {
            Width = { Value = width },
            Height = { Value = height },
            Fill = { Value = new SolidColorBrush(color) },
        };
    }

    private static Bgra8888 Read(Bitmap bitmap, int x, int y)
    {
        using Bitmap converted = bitmap.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Unpremul, BitmapColorSpace.Srgb);
        return converted.GetRow<Bgra8888>(y)[x];
    }

    private static Bitmap ToBgra(Bitmap bitmap)
        => bitmap.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, BitmapColorSpace.Srgb);

    private sealed class RecordingTargetFactory : IRenderTargetFactory
    {
        public List<PixelSize> Sizes { get; } = [];

        public RenderTarget? Create(RenderTargetAllocationDescriptor allocation)
        {
            Sizes.Add(allocation.DeviceSize);
            return RenderTarget.Create(allocation.DeviceSize.Width, allocation.DeviceSize.Height);
        }
    }

    private sealed class CountingMattes : IBackgroundMatteProvider
    {
        public int Asked;

        public event EventHandler? MatteAdded
        {
            add { }
            remove { }
        }

        public BackgroundMatte? FindForFile(MediaFrame frame, in BackgroundMatteRequest request)
        {
            Interlocked.Increment(ref Asked);
            return null;
        }

        public BackgroundMatte? FindForPicture(Bitmap picture, in BackgroundMatteRequest request)
        {
            Interlocked.Increment(ref Asked);
            return null;
        }
    }

    // The mean absolute difference of the color channels, from 0 to 255.
    private static double Difference(Bitmap a, Bitmap b)
    {
        long sum = 0;
        for (int y = 0; y < a.Height; y++)
        {
            ReadOnlySpan<byte> rowA = a.GetRow(y);
            ReadOnlySpan<byte> rowB = b.GetRow(y);
            for (int i = 0; i < rowA.Length; i++)
            {
                if (i % 4 != 3)
                    sum += Math.Abs(rowA[i] - rowB[i]);
            }
        }

        return sum / (a.Width * a.Height * 3.0);
    }
}

// An effect of this assembly only, so unloading its assembly in a test touches nothing else.
public sealed partial class LibraryThumbnailTestEffect : FilterEffect
{
    public LibraryThumbnailTestEffect()
    {
        ScanProperties<LibraryThumbnailTestEffect>();
    }

    public IExpressionProperty<float> Amount { get; } = Property.CreateAnimatable(0f);

    public partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
        }
    }
}

public sealed partial class ConfiguredOnlyThumbnailEffect(int value) : FilterEffect
{
    public int Value { get; } = value;

    public partial class Resource
    {
        protected override void ApplyTo(FilterEffectContext context)
        {
        }
    }
}
