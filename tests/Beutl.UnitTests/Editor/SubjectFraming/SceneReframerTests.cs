using Beutl.Animation;
using Beutl.Editor.Components.SubjectFraming;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor.SubjectFraming;

// What becomes of a scene of 16:9 in a frame of 9:16. An app covers what is outside 15% to 65% of its height and 11% to 72% of its width.
[TestFixture]
public sealed class SceneReframerTests
{
    private static readonly PixelSize s_upright = new(1080, 1920);
    private Scene _scene = null!;

    [SetUp]
    public void SetUp() => _scene = new Scene(1920, 1080, "") { Uri = new Uri("file:///tmp/reframed/a.scene") };

    [Test]
    public void What_fills_the_frame_fills_the_new_one_unless_it_moves_by_itself()
    {
        var still = new SourceVideo { FrameFit = { Value = FrameFit.Fit } };
        var moving = new SceneDrawable { FrameFit = { Value = FrameFit.Fill } };
        var ground = new RectShape { Width = { Value = 1920 }, Height = { Value = 1080 } };
        Element first = Add(still, 0, 5);
        Add(moving, 5, 5);
        Add(ground, 0, 10);
        Translate(moving).X.SetKeyFrameAnimation(new KeyFrameAnimation<float> { KeyFrames = { new KeyFrame<float> { Value = { Value = 10 } } } });

        IReadOnlyList<Element> filling = Reframe();

        Assert.Multiple(() =>
        {
            Assert.That(filling, Is.EqualTo(new[] { first }));
            Assert.That(_scene.FrameSize.Value, Is.EqualTo(s_upright));
            Assert.That(still.FrameFit.Value, Is.EqualTo(FrameFit.Fill));
            Assert.That(Box(ground), Is.EqualTo(new Rect(-1166.66f, 0, 3413.33f, 1920)).Using<Rect>(Near));
        });
    }

    [Test]
    public void A_text_goes_to_where_no_app_covers_it_and_wraps_there()
    {
        // As wide as the frame.
        TextBlock title = Text("The people who cross the border", 104, y: -380);
        title.LetterSpacing.Value = 20;
        Assert.That(Box(title).Width, Is.GreaterThan(1900));
        TextBlock line = Text("Short", 60, y: 400, layer: 1);

        Reframe();

        Rect free = new(0.111f * 1080, 0.15f * 1920, 0.611f * 1080, 0.5f * 1920);
        Assert.Multiple(() =>
        {
            Assert.That(title.Wrapping.Value, Is.EqualTo(TextWrapping.Wrap));
            Assert.That(title.TextAlignment.Value, Is.EqualTo(TextAlignment.Center));
            Assert.That(title.Size.Value, Is.EqualTo(104));
            Assert.That(line.Wrapping.Value, Is.EqualTo(TextWrapping.None));
            foreach (TextBlock text in new[] { title, line })
            {
                Assert.That(free.Inflate(2).Contains(Box(text)), Is.True, $"{text.Text.Value} at {Box(text)}");
                Assert.That(Box(text).Center.X, Is.EqualTo(free.Center.X).Within(2), "one middle for all of them");
            }

            Assert.That(Box(title).Top, Is.EqualTo(free.Top).Within(2));
            Assert.That(Box(line).Bottom, Is.EqualTo(free.Bottom).Within(2));
        });
    }

    [Test]
    public void What_a_text_lies_on_goes_along()
    {
        var band = new RectShape { Width = { Value = 1920 }, Height = { Value = 130 } };
        Add(band, 0, 5);
        Translate(band).Y.Value = 400;
        TextBlock text = Text("A line that would be too wide", 80, y: 400, layer: 1);
        TextBlock upper = Text("Upper", 60, y: 200, start: 6);
        TextBlock lower = Text("Lower", 60, y: 270, start: 6, layer: 1);

        Reframe();

        Assert.Multiple(() =>
        {
            Assert.That(Box(band).Center.Y, Is.EqualTo(Box(text).Center.Y).Within(2));
            Assert.That(Box(band).Width, Is.GreaterThanOrEqualTo(1080), "still from one side to the other");
            Assert.That(text.Wrapping.Value, Is.EqualTo(TextWrapping.None), "One band has room for one line, so the text is smaller.");
            Assert.That(Box(text).Width, Is.EqualTo(660).Within(2));
            Assert.That(Box(lower).Center.Y - Box(upper).Center.Y, Is.EqualTo(70).Within(1), "Lines that belong together keep their distance.");
        });
    }

    [Test]
    public void Everything_else_keeps_its_place_in_proportion()
    {
        var logo = new RectShape { Width = { Value = 200 }, Height = { Value = 100 } };
        Add(logo, 0, 5);
        // 40 from the right, and 20 from the top.
        (Translate(logo).X.Value, Translate(logo).Y.Value) = (820, -470);
        var wide = new RectShape { Width = { Value = 1440 }, Height = { Value = 300 } };
        Add(wide, 6, 2);

        Reframe();

        Assert.Multiple(() =>
        {
            Assert.That(1080 - Box(logo).Right, Is.EqualTo(880 * (40 / 1720d)).Within(1));
            Assert.That(Box(logo).Top, Is.EqualTo(1820 * (20 / 980d)).Within(1));
            Assert.That(Box(logo).Width, Is.EqualTo(200).Within(0.5));
            Assert.That(Box(wide).Width, Is.EqualTo(810).Within(1), "three quarters of the frame, as before");
        });
    }

    private IReadOnlyList<Element> Reframe() => SceneReframer.Reframe(_scene, s_upright, TestFonts.RenderServices);

    private Element Add(EngineObject content, double start, double length, int layer = 0)
    {
        var element = new Element
        {
            Uri = new Uri($"file:///tmp/reframed/{Guid.NewGuid():N}.belm"),
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(length) },
            ZIndex = { Value = layer },
        };
        element.Objects.Add(content);
        _scene.Children.Add(element);
        return element;
    }

    private TextBlock Text(string text, float size, float y, int layer = 0, double start = 0)
    {
        var block = new TextBlock { Text = { Value = text }, Size = { Value = size } };
        Add(block, start, 5, layer);
        Translate(block).Y.Value = y;
        return block;
    }

    private static TranslateTransform Translate(Drawable drawable) => CanonicalTransformLayout.Ensure(drawable, Beutl.Composition.CompositionContext.Default).Translate;

    private Rect Box(Drawable drawable)
    {
        using var resource = (Drawable.Resource)drawable.ToResource(new Beutl.Composition.CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager });
        Size frame = _scene.FrameSize.Value.ToSize(1);
        Size size = resource.Measure(frame);
        return new Rect(size).TransformToAABB(resource.GetTransformMatrix(frame, size));
    }

    private static bool Near(Rect one, Rect other)
        => Math.Abs(one.X - other.X) < 1 && Math.Abs(one.Y - other.Y) < 1 && Math.Abs(one.Width - other.Width) < 1 && Math.Abs(one.Height - other.Height) < 1;
}
