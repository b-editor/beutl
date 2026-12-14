using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

namespace Beutl.UnitTests.Engine.Graphics;

// Frame fitting (object-fit: cover/contain/fill/scale-down) on SourceImage and SourceVideo: layout math,
// measure, recorded clip/transform nodes, rendered pixels and serialization. The layout cases fit a 200x100
// (2:1) source into a 100x100 (1:1) frame unless noted.
[TestFixture]
[NonParallelizable]
public class MediaFrameFitTests
{
    private static readonly Size Source = new(200, 100);
    private static readonly CornerRadius NoRadius = default;
    private static readonly CornerRadius Radius = new(20);

    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();
    private readonly List<string> _temporaryImagePaths = [];

    [TearDown]
    public void TearDown()
    {
        foreach (string path in _temporaryImagePaths)
        {
            File.Delete(path);
        }

        _temporaryImagePaths.Clear();
    }

    // --- Layout math -------------------------------------------------------------------------------

    [Test]
    public void None_KeepsNaturalSizeAndIdentity()
    {
        MediaFrameFit.Layout layout = MediaFrameFit.Compute(
            Source, MediaFitMode.None, 100, 100, RelativePoint.Center, NoRadius);

        Assert.Multiple(() =>
        {
            Assert.That(layout.IsFramed, Is.False);
            Assert.That(layout.HasClip, Is.False);
            Assert.That(layout.FrameSize, Is.EqualTo(Source));
            Assert.That(layout.DisplayRect, Is.EqualTo(new Rect(Source)));
            Assert.That(layout.Transform.IsIdentity, Is.True);
        });
    }

    [Test]
    public void None_WithCornerRadius_ClipsNaturalBoundsWithoutTransform()
    {
        MediaFrameFit.Layout layout = MediaFrameFit.Compute(
            Source, MediaFitMode.None, 100, 100, RelativePoint.Center, Radius);

        Assert.Multiple(() =>
        {
            Assert.That(layout.IsFramed, Is.False);
            Assert.That(layout.HasClip, Is.True);
            Assert.That(layout.FrameSize, Is.EqualTo(Source));
            Assert.That(layout.Transform.IsIdentity, Is.True);
        });
    }

    [TestCaseSource(nameof(ContainCases))]
    public void Contain_FitsInsideFrameAndRespectsFocalPoint(RelativePoint focal, Point expectedOffset)
    {
        MediaFrameFit.Layout layout = MediaFrameFit.Compute(
            Source, MediaFitMode.Contain, 100, 100, focal, NoRadius);

        Assert.Multiple(() =>
        {
            Assert.That(layout.IsFramed, Is.True);
            Assert.That(layout.FrameSize, Is.EqualTo(new Size(100, 100)));
            Assert.That(layout.Scale.X, Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(layout.Scale.Y, Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(layout.DisplayRect, Is.EqualTo(new Rect(expectedOffset, new Size(100, 50))));
        });
    }

    private static IEnumerable<TestCaseData> ContainCases()
    {
        yield return new TestCaseData(RelativePoint.TopLeft, new Point(0, 0));
        yield return new TestCaseData(RelativePoint.Center, new Point(0, 25));
        yield return new TestCaseData(RelativePoint.BottomRight, new Point(0, 50));
        // An absolute focal point is a pixel offset from the frame's top-left.
        yield return new TestCaseData(new RelativePoint(10, 20, RelativeUnit.Absolute), new Point(10, 20));
    }

    [TestCaseSource(nameof(CoverCases))]
    public void Cover_FillsFramePreservingAspectAndRespectsFocalPoint(RelativePoint focal, Point expectedOffset)
    {
        MediaFrameFit.Layout layout = MediaFrameFit.Compute(
            Source, MediaFitMode.Cover, 100, 100, focal, NoRadius);

        Assert.Multiple(() =>
        {
            Assert.That(layout.IsFramed, Is.True);
            Assert.That(layout.Scale.X, Is.EqualTo(1f).Within(1e-6f));
            Assert.That(layout.Scale.Y, Is.EqualTo(1f).Within(1e-6f));
            // The display rect overflows horizontally; the frame clip is what crops it.
            Assert.That(layout.DisplayRect, Is.EqualTo(new Rect(expectedOffset, new Size(200, 100))));
            Assert.That(layout.Transform.M31, Is.EqualTo(expectedOffset.X).Within(1e-6f));
            Assert.That(layout.Transform.M32, Is.EqualTo(expectedOffset.Y).Within(1e-6f));
        });
    }

    private static IEnumerable<TestCaseData> CoverCases()
    {
        yield return new TestCaseData(RelativePoint.TopLeft, new Point(0, 0));
        yield return new TestCaseData(RelativePoint.Center, new Point(-50, 0));
        yield return new TestCaseData(RelativePoint.BottomRight, new Point(-100, 0));
    }

    [Test]
    public void Fill_StretchesToExactFrameSize()
    {
        MediaFrameFit.Layout layout = MediaFrameFit.Compute(
            Source, MediaFitMode.Fill, 100, 100, RelativePoint.Center, NoRadius);

        Assert.Multiple(() =>
        {
            Assert.That(layout.Scale.X, Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(layout.Scale.Y, Is.EqualTo(1f).Within(1e-6f));
            Assert.That(layout.DisplayRect, Is.EqualTo(new Rect(0, 0, 100, 100)));
        });
    }

    [Test]
    public void ScaleDown_NeverEnlargesPastNaturalSize()
    {
        // 50x50 into 100x100 would double under Contain; ScaleDown keeps it at natural size, centred.
        MediaFrameFit.Layout layout = MediaFrameFit.Compute(
            new Size(50, 50), MediaFitMode.ScaleDown, 100, 100, RelativePoint.Center, NoRadius);

        Assert.Multiple(() =>
        {
            Assert.That(layout.Scale.X, Is.EqualTo(1f).Within(1e-6f));
            Assert.That(layout.DisplayRect, Is.EqualTo(new Rect(25, 25, 50, 50)));
        });

        // Shrinking behaves exactly like Contain.
        MediaFrameFit.Layout shrunk = MediaFrameFit.Compute(
            Source, MediaFitMode.ScaleDown, 100, 100, RelativePoint.Center, NoRadius);
        Assert.That(shrunk.DisplayRect, Is.EqualTo(new Rect(0, 25, 100, 50)));
    }

    [TestCase(0f, 100f)]
    [TestCase(100f, 0f)]
    [TestCase(-10f, 100f)]
    public void FramingInactive_WithoutPositiveFrameSize(float width, float height)
    {
        MediaFrameFit.Layout layout = MediaFrameFit.Compute(
            Source, MediaFitMode.Cover, width, height, RelativePoint.Center, NoRadius);

        Assert.Multiple(() =>
        {
            Assert.That(layout.IsFramed, Is.False);
            Assert.That(layout.FrameSize, Is.EqualTo(Source));
            Assert.That(layout.Transform.IsIdentity, Is.True);
            Assert.That(MediaFrameFit.ResolveBounds(Source, MediaFitMode.Cover, width, height),
                Is.EqualTo(Source));
        });
    }

    // --- SourceImage measure + recorded nodes ------------------------------------------------------

    [Test]
    public void SourceImage_Default_MeasuresNaturalAndDrawsWithoutClipOrFitTransform()
    {
        SourceImage image = CreateImage(MediaFitMode.None, 0, 0, RelativePoint.Center, NoRadius);
        using var resource = (SourceImage.Resource)image.ToResource(new CompositionContext(MediaTime.Zero));

        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(Source));

        using ContainerRenderNode root = Record(resource, out List<RenderNode> nodes);
        Assert.Multiple(() =>
        {
            Assert.That(nodes.OfType<ImageSourceRenderNode>().Count(), Is.EqualTo(1));
            Assert.That(nodes.OfType<RectClipRenderNode>(), Is.Empty);
            Assert.That(nodes.OfType<GeometryClipRenderNode>(), Is.Empty);
            // Only RenderCore's own placement transform is recorded.
            Assert.That(nodes.OfType<TransformRenderNode>().Count(), Is.EqualTo(1));
        });
    }

    [Test]
    public void SourceImage_None_IgnoresFrameSizeWhenMeasuring()
    {
        SourceImage image = CreateImage(MediaFitMode.None, 100, 100, RelativePoint.Center, NoRadius);
        using var resource = (SourceImage.Resource)image.ToResource(new CompositionContext(MediaTime.Zero));

        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(Source));
    }

    [TestCase(MediaFitMode.Contain)]
    [TestCase(MediaFitMode.Cover)]
    [TestCase(MediaFitMode.Fill)]
    [TestCase(MediaFitMode.ScaleDown)]
    public void SourceImage_Framed_MeasuresFrameSize(MediaFitMode fitMode)
    {
        SourceImage image = CreateImage(fitMode, 100, 80, RelativePoint.Center, NoRadius);
        using var resource = (SourceImage.Resource)image.ToResource(new CompositionContext(MediaTime.Zero));

        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(new Size(100, 80)));
    }

    [Test]
    public void SourceImage_Cover_RecordsFrameClipAndFitTransform()
    {
        SourceImage image = CreateImage(MediaFitMode.Cover, 100, 100, RelativePoint.Center, NoRadius);
        using var resource = (SourceImage.Resource)image.ToResource(new CompositionContext(MediaTime.Zero));

        using ContainerRenderNode root = Record(resource, out List<RenderNode> nodes);
        RectClipRenderNode clip = nodes.OfType<RectClipRenderNode>().Single();
        TransformRenderNode fit = nodes.OfType<TransformRenderNode>()
            .Single(node => node.Transform != Matrix.Identity && node.Transform.M11 == 1f);

        Assert.Multiple(() =>
        {
            Assert.That(clip.Clip, Is.EqualTo(new Rect(0, 0, 100, 100)));
            Assert.That(fit.Transform.M31, Is.EqualTo(-50f).Within(1e-6f));
            Assert.That(fit.Transform.M32, Is.EqualTo(0f).Within(1e-6f));
        });
    }

    [Test]
    public void SourceImage_CornerRadius_RecordsRoundedClipOfFrameBounds()
    {
        SourceImage image = CreateImage(MediaFitMode.Cover, 100, 100, RelativePoint.Center, new CornerRadius(30));
        using var resource = (SourceImage.Resource)image.ToResource(new CompositionContext(MediaTime.Zero));

        using ContainerRenderNode root = Record(resource, out List<RenderNode> nodes);
        GeometryClipRenderNode clip = nodes.OfType<GeometryClipRenderNode>().Single();

        Assert.Multiple(() =>
        {
            Assert.That(nodes.OfType<RectClipRenderNode>(), Is.Empty);
            Assert.That(clip.Clip!.Value.Resource.Bounds.Size, Is.EqualTo(new Size(100, 100)));
        });
    }

    [Test]
    public void SourceImage_Reconcile_ClearingCornerRadius_DropsRoundedClipAndRecreatesIt()
    {
        SourceImage image = CreateImage(MediaFitMode.Cover, 100, 100, RelativePoint.Center, new CornerRadius(30));
        using var resource = (SourceImage.Resource)image.ToResource(new CompositionContext(MediaTime.Zero));

        using (ContainerRenderNode root = Record(resource, out List<RenderNode> nodes))
        {
            Assert.That(nodes.OfType<GeometryClipRenderNode>().Count(), Is.EqualTo(1));
        }

        image.CornerRadius.Value = NoRadius;
        bool versionBumped = false;
        resource.Reconcile(image, new CompositionContext(MediaTime.Zero), ref versionBumped);

        using (ContainerRenderNode root = Record(resource, out List<RenderNode> nodes))
        {
            Assert.Multiple(() =>
            {
                Assert.That(nodes.OfType<GeometryClipRenderNode>(), Is.Empty);
                Assert.That(nodes.OfType<RectClipRenderNode>().Single().Clip,
                    Is.EqualTo(new Rect(0, 0, 100, 100)));
            });
        }

        image.CornerRadius.Value = Radius;
        resource.Reconcile(image, new CompositionContext(MediaTime.Zero), ref versionBumped);

        using (ContainerRenderNode root = Record(resource, out List<RenderNode> nodes))
        {
            GeometryClipRenderNode clip = nodes.OfType<GeometryClipRenderNode>().Single();
            Assert.That(clip.Clip!.Value.Resource.Bounds.Size, Is.EqualTo(new Size(100, 100)));
        }
    }

    [Test]
    public void SourceImage_Reconcile_PicksUpFramingChanges()
    {
        SourceImage image = CreateImage(MediaFitMode.None, 0, 0, RelativePoint.Center, NoRadius);
        using var resource = (SourceImage.Resource)image.ToResource(new CompositionContext(MediaTime.Zero));
        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(Source));

        image.FitMode.Value = MediaFitMode.Contain;
        image.FrameWidth.Value = 100;
        image.FrameHeight.Value = 100;
        bool versionBumped = false;
        resource.Reconcile(image, new CompositionContext(MediaTime.Zero), ref versionBumped);

        Assert.Multiple(() =>
        {
            Assert.That(versionBumped, Is.True);
            Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(new Size(100, 100)));
            Assert.That(resource.FitMode, Is.EqualTo(MediaFitMode.Contain));
        });
    }

    // --- SourceVideo measure + recorded nodes --------------------------------------------------------

    [Test]
    public void SourceVideo_Default_MeasuresNaturalAndDrawsBareVideoNode()
    {
        SourceVideo video = CreateVideo(MediaFitMode.None, 0, 0, RelativePoint.Center, NoRadius);
        using var resource = (SourceVideo.Resource)video.ToResource(
            new CompositionContext(MediaTime.Zero) { Decoders = _decoders });

        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(Source));

        using var root = new ContainerRenderNode();
        using (var context = new GraphicsContext2D(root, new Size(400, 400)))
            resource.DrawInternal(context);

        Assert.That(root.Children.Single(), Is.TypeOf<VideoSourceRenderNode>());
    }

    [Test]
    public void SourceVideo_Cover_MeasuresFrameAndRecordsClipTransformAndVideoNode()
    {
        SourceVideo video = CreateVideo(MediaFitMode.Cover, 100, 100, RelativePoint.BottomRight, NoRadius);
        using var resource = (SourceVideo.Resource)video.ToResource(
            new CompositionContext(MediaTime.Zero) { Decoders = _decoders });

        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(new Size(100, 100)));

        using var root = new ContainerRenderNode();
        using (var context = new GraphicsContext2D(root, new Size(400, 400)))
            resource.DrawInternal(context);

        var clip = (RectClipRenderNode)root.Children.Single();
        var transform = (TransformRenderNode)clip.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(clip.Clip, Is.EqualTo(new Rect(0, 0, 100, 100)));
            Assert.That(transform.Transform.M11, Is.EqualTo(1f).Within(1e-6f));
            Assert.That(transform.Transform.M31, Is.EqualTo(-100f).Within(1e-6f));
            Assert.That(transform.Children.Single(), Is.TypeOf<VideoSourceRenderNode>());
        });
    }

    [Test]
    public void SourceVideo_CornerRadius_RecordsRoundedClip()
    {
        SourceVideo video = CreateVideo(MediaFitMode.Fill, 100, 100, RelativePoint.Center, new CornerRadius(10));
        using var resource = (SourceVideo.Resource)video.ToResource(
            new CompositionContext(MediaTime.Zero) { Decoders = _decoders });

        using var root = new ContainerRenderNode();
        using (var context = new GraphicsContext2D(root, new Size(400, 400)))
            resource.DrawInternal(context);

        var clip = (GeometryClipRenderNode)root.Children.Single();
        Assert.That(clip.Clip!.Value.Resource.Bounds.Size, Is.EqualTo(new Size(100, 100)));
        Assert.That(resource.CornerRadius, Is.EqualTo(new CornerRadius(10)));
    }

    [Test]
    public void SourceVideo_Reconcile_PicksUpFramingChanges()
    {
        SourceVideo video = CreateVideo(MediaFitMode.None, 0, 0, RelativePoint.Center, NoRadius);
        using var resource = (SourceVideo.Resource)video.ToResource(
            new CompositionContext(MediaTime.Zero) { Decoders = _decoders });
        Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(Source));

        video.FitMode.Value = MediaFitMode.Fill;
        video.FrameWidth.Value = 80;
        video.FrameHeight.Value = 120;
        bool versionBumped = false;
        resource.Reconcile(video, new CompositionContext(MediaTime.Zero) { Decoders = _decoders }, ref versionBumped);

        Assert.Multiple(() =>
        {
            Assert.That(versionBumped, Is.True);
            Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(new Size(80, 120)));
            Assert.That(resource.FitMode, Is.EqualTo(MediaFitMode.Fill));
        });
    }

    [Test]
    public void SourceVideo_AnimatedFrameWidth_FollowsCompositionTime()
    {
        SourceVideo video = CreateVideo(MediaFitMode.Fill, 100, 100, RelativePoint.Center, NoRadius);
        video.FrameWidth.SetKeyFrameAnimation(new KeyFrameAnimation<float>
        {
            KeyFrames =
            {
                new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 100 } },
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 200 } },
            },
        });
        using var resource = (SourceVideo.Resource)video.ToResource(
            new CompositionContext(MediaTime.Zero) { Decoders = _decoders });
        Assert.That(resource.Measure(Size.Infinity).Width, Is.EqualTo(100f).Within(0.01f));

        bool versionBumped = false;
        resource.Reconcile(
            video,
            new CompositionContext(MediaTime.FromSeconds(0.5)) { Decoders = _decoders },
            ref versionBumped);

        Assert.Multiple(() =>
        {
            Assert.That(versionBumped, Is.True);
            Assert.That(resource.FrameWidth, Is.EqualTo(150f).Within(0.01f));
            Assert.That(resource.Measure(Size.Infinity), Is.EqualTo(new Size(150, 100)));
        });
    }

    // --- Rendered pixels (SourceImage, left half red / right half blue) ----------------------------

    [Test]
    public void Rendered_Default_DrawsNaturalImageAtTopLeft()
    {
        SourceImage image = CreateImage(MediaFitMode.None, 0, 0, RelativePoint.Center, NoRadius);
        using Bitmap bitmap = Render(image, 250, 250);

        Assert.Multiple(() =>
        {
            AssertRed(bitmap, 10, 10);
            AssertBlue(bitmap, 150, 10);
            AssertTransparent(bitmap, 10, 150);
        });
    }

    [Test]
    public void Rendered_Cover_CentreCropShowsMiddleOfImage()
    {
        SourceImage image = CreateImage(MediaFitMode.Cover, 100, 100, RelativePoint.Center, NoRadius);
        using Bitmap bitmap = Render(image, 100, 100);

        // The centre crop shows source x 50..150: red on the left of the frame, blue on the right.
        Assert.Multiple(() =>
        {
            AssertRed(bitmap, 25, 50);
            AssertBlue(bitmap, 75, 50);
        });
    }

    [Test]
    public void Rendered_Cover_FocalPointChoosesVisibleCrop()
    {
        SourceImage topLeft = CreateImage(MediaFitMode.Cover, 100, 100, RelativePoint.TopLeft, NoRadius);
        using (Bitmap bitmap = Render(topLeft, 100, 100))
            AssertRed(bitmap, 75, 50);

        SourceImage bottomRight = CreateImage(MediaFitMode.Cover, 100, 100, RelativePoint.BottomRight, NoRadius);
        using (Bitmap bitmap = Render(bottomRight, 100, 100))
            AssertBlue(bitmap, 25, 50);
    }

    [Test]
    public void Rendered_Contain_LeavesBandsOutsideDisplayedImage()
    {
        SourceImage image = CreateImage(MediaFitMode.Contain, 100, 100, RelativePoint.Center, NoRadius);
        using Bitmap bitmap = Render(image, 100, 100);

        Assert.Multiple(() =>
        {
            AssertRed(bitmap, 25, 50);
            AssertBlue(bitmap, 75, 50);
            AssertTransparent(bitmap, 50, 10);
            AssertTransparent(bitmap, 50, 90);
        });
    }

    [Test]
    public void Rendered_Fill_CoversWholeFrame()
    {
        SourceImage image = CreateImage(MediaFitMode.Fill, 100, 100, RelativePoint.Center, NoRadius);
        using Bitmap bitmap = Render(image, 100, 100);

        Assert.Multiple(() =>
        {
            AssertRed(bitmap, 5, 5);
            AssertBlue(bitmap, 95, 50);
            AssertOpaque(bitmap, 5, 95);
        });
    }

    [Test]
    public void Rendered_CornerRadius_CutsFrameCorners()
    {
        SourceImage image = CreateImage(
            MediaFitMode.Cover, 100, 100, RelativePoint.Center, new CornerRadius(30));
        using Bitmap bitmap = Render(image, 100, 100);

        Assert.Multiple(() =>
        {
            AssertTransparent(bitmap, 2, 2);
            AssertTransparent(bitmap, 97, 2);
            AssertOpaque(bitmap, 50, 50);
            AssertOpaque(bitmap, 2, 50);
        });
    }

    // --- Serialization --------------------------------------------------------------------------------

    [Test]
    public void SourceImage_Framing_SerializationRoundTrips()
    {
        var focal = new RelativePoint(0.25f, 0.75f, RelativeUnit.Relative);
        SourceImage image = CreateImage(MediaFitMode.Cover, 320, 180, focal, new CornerRadius(12));

        JsonObject json = CoreSerializer.SerializeToJsonObject(image);
        var restored = (SourceImage)CoreSerializer.DeserializeFromJsonObject(json, typeof(SourceImage));

        Assert.Multiple(() =>
        {
            Assert.That(json.ContainsKey(nameof(SourceImage.FitMode)), Is.True);
            Assert.That(restored.FitMode.Value, Is.EqualTo(MediaFitMode.Cover));
            Assert.That(restored.FrameWidth.Value, Is.EqualTo(320f));
            Assert.That(restored.FrameHeight.Value, Is.EqualTo(180f));
            Assert.That(restored.FocalPoint.Value, Is.EqualTo(focal));
            Assert.That(restored.CornerRadius.Value, Is.EqualTo(new CornerRadius(12)));
            Assert.That(restored.FitMode.IsAnimatable, Is.True);
            Assert.That(restored.FrameWidth.IsAnimatable, Is.True);
        });
    }

    [Test]
    public void SourceVideo_Framing_SerializationRoundTrips()
    {
        var video = new SourceVideo
        {
            FitMode = { Value = MediaFitMode.Contain },
            FrameWidth = { Value = 640 },
            FrameHeight = { Value = 360 },
            FocalPoint = { Value = RelativePoint.TopLeft },
            CornerRadius = { Value = new CornerRadius(8) },
        };

        JsonObject json = CoreSerializer.SerializeToJsonObject(video);
        var restored = (SourceVideo)CoreSerializer.DeserializeFromJsonObject(json, typeof(SourceVideo));

        Assert.Multiple(() =>
        {
            Assert.That(json.ContainsKey(nameof(SourceVideo.FitMode)), Is.True);
            Assert.That(restored.FitMode.Value, Is.EqualTo(MediaFitMode.Contain));
            Assert.That(restored.FrameWidth.Value, Is.EqualTo(640f));
            Assert.That(restored.FrameHeight.Value, Is.EqualTo(360f));
            Assert.That(restored.FocalPoint.Value, Is.EqualTo(RelativePoint.TopLeft));
            Assert.That(restored.CornerRadius.Value, Is.EqualTo(new CornerRadius(8)));
        });
    }

    [Test]
    public void Framing_MissingFromOldFiles_DeserializesToDefaults()
    {
        var image = new SourceImage();
        JsonObject json = CoreSerializer.SerializeToJsonObject(image);
        json.Remove(nameof(SourceImage.FitMode));
        json.Remove(nameof(SourceImage.FrameWidth));
        json.Remove(nameof(SourceImage.FrameHeight));
        json.Remove(nameof(SourceImage.FocalPoint));
        json.Remove(nameof(SourceImage.CornerRadius));

        var restored = (SourceImage)CoreSerializer.DeserializeFromJsonObject(json, typeof(SourceImage));

        Assert.Multiple(() =>
        {
            Assert.That(restored.FitMode.Value, Is.EqualTo(MediaFitMode.None));
            Assert.That(restored.FrameWidth.Value, Is.EqualTo(0f));
            Assert.That(restored.FrameHeight.Value, Is.EqualTo(0f));
            Assert.That(restored.FocalPoint.Value, Is.EqualTo(RelativePoint.Center));
            Assert.That(restored.CornerRadius.Value, Is.EqualTo(default(CornerRadius)));
        });
    }

    // --- Helpers ---------------------------------------------------------------------------------------

    private SourceImage CreateImage(
        MediaFitMode fitMode, float frameWidth, float frameHeight, RelativePoint focal, CornerRadius radius)
    {
        var source = new ImageSource();
        source.ReadFrom(CreateHalfRedHalfBlueImageUri());
        var image = new SourceImage
        {
            AlignmentX = { Value = AlignmentX.Left },
            AlignmentY = { Value = AlignmentY.Top },
            Source = { Value = source },
            FitMode = { Value = fitMode },
            FrameWidth = { Value = frameWidth },
            FrameHeight = { Value = frameHeight },
            FocalPoint = { Value = focal },
            CornerRadius = { Value = radius },
        };
        return image;
    }

    private static SourceVideo CreateVideo(
        MediaFitMode fitMode, float frameWidth, float frameHeight, RelativePoint focal, CornerRadius radius)
    {
        var source = new VideoSource();
        source.ReadFrom(new Uri(TestMediaHelper.CreateTestVideoFile(200, 100, new Rational(30, 1), 60)));
        return new SourceVideo
        {
            Source = { Value = source },
            FitMode = { Value = fitMode },
            FrameWidth = { Value = frameWidth },
            FrameHeight = { Value = frameHeight },
            FocalPoint = { Value = focal },
            CornerRadius = { Value = radius },
        };
    }

    private Uri CreateHalfRedHalfBlueImageUri()
    {
        string path = Path.Combine(
            Path.GetTempPath(), $"media-frame-fit-{Guid.NewGuid():N}.png");
        _temporaryImagePaths.Add(path);
        using var bitmap = new Bitmap(200, 100);
        Span<Bgra8888> pixels = bitmap.GetPixelSpan<Bgra8888>();
        for (int y = 0; y < 100; y++)
        {
            for (int x = 0; x < 200; x++)
            {
                // Bgra8888's constructor takes (r, g, b, a).
                pixels[y * 200 + x] = x < 100
                    ? new Bgra8888(255, 0, 0, 255)      // red
                    : new Bgra8888(0, 0, 255, 255);     // blue
            }
        }

        Assert.That(bitmap.Save(path, EncodedImageFormat.Png), Is.True);
        return new Uri(path);
    }

    // The caller owns (and disposes) the root: disposing clears a geometry clip node's captured resource.
    private static ContainerRenderNode Record(Drawable.Resource resource, out List<RenderNode> nodes)
    {
        var root = new ContainerRenderNode();
        using (var context = new GraphicsContext2D(root, new Size(400, 400)))
            resource.Render(context);
        nodes = [];
        Collect(root, nodes);
        return root;
    }

    private static void Collect(RenderNode node, List<RenderNode> nodes)
    {
        nodes.Add(node);
        if (node is ContainerRenderNode container)
        {
            foreach (RenderNode child in container.Children)
                Collect(child, nodes);
        }
    }

    private static Bitmap Render(Drawable drawable, int width, int height)
        => RenderThread.Dispatcher.Invoke(() =>
        {
            using Renderer renderer = RendererTestSupport.CreateCpuRenderer(width, height);
            renderer.Render(RendererTestSupport.CreateFrame(new PixelSize(width, height), drawable));
            return renderer.Snapshot();
        });

    private static void AssertRed(Bitmap bitmap, int x, int y)
    {
        (float red, float blue) = ImageMetrics.RedBlueAt(bitmap, x, y);
        Assert.That(red, Is.GreaterThan(blue), $"pixel ({x}, {y}) should be red");
        AssertOpaque(bitmap, x, y);
    }

    private static void AssertBlue(Bitmap bitmap, int x, int y)
    {
        (float red, float blue) = ImageMetrics.RedBlueAt(bitmap, x, y);
        Assert.That(blue, Is.GreaterThan(red), $"pixel ({x}, {y}) should be blue");
        AssertOpaque(bitmap, x, y);
    }

    private static void AssertOpaque(Bitmap bitmap, int x, int y)
        => Assert.That(ImageMetrics.AlphaAt(bitmap, x, y), Is.GreaterThan(0.9f), $"pixel ({x}, {y}) should be opaque");

    private static void AssertTransparent(Bitmap bitmap, int x, int y)
        => Assert.That(ImageMetrics.AlphaAt(bitmap, x, y), Is.LessThan(0.05f), $"pixel ({x}, {y}) should be transparent");
}
