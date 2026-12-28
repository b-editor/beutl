using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Captions;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.UnitTests.Engine;

namespace Beutl.UnitTests.Editor.Services.Captions;

[TestFixture]
public class CaptionTemplateTests
{
    [Test]
    public void DefaultTemplate_CreatesTextDescriptionAndAppliesContextPlacement()
    {
        var fontFamily = new FontFamily("Noto Sans JP");
        CaptionTemplate template = CaptionTemplateDefaults.CreateDefaultText(
            "Default",
            new DefaultTextCaptionElementFactory(fontFamily));
        var cue = new CaptionCue(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.2), "Hello");
        var context = new CaptionElementContext(
            layer: 3,
            elementName: "Caption",
            defaultPosition: new Point(0, 240));

        ElementDescription description = CreateElements(template, cue, context).Single();
        TextBlock text = CreateTextBlock(description);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(template.Descriptor.Name, Is.EqualTo("Default"));
            Assert.That(description.Start, Is.EqualTo(MediaTime.FromTimeSpan(cue.Start)));
            Assert.That(description.Length, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(description.Layer, Is.EqualTo(3));
            Assert.That(description.Name, Is.EqualTo("Caption"));
            Assert.That(description.Position, Is.EqualTo(new Point(0, 240)));
            Assert.That(text.Text.Value, Is.EqualTo("Hello"));
            Assert.That(text.Size.Value, Is.EqualTo(48));
            Assert.That(text.FontFamily.Value?.Name, Is.EqualTo("Noto Sans JP"));
            Assert.That(text.AlignmentX.Value, Is.EqualTo(AlignmentX.Center));
            Assert.That(text.AlignmentY.Value, Is.EqualTo(AlignmentY.Center));
            Assert.That(text.Wrapping.Value, Is.EqualTo(TextWrapping.None), "The size of the frame is not known.");
        }
    }

    [Test]
    public void DefaultTemplate_KeepsTheLinesInsideTheFrame()
    {
        CaptionTemplate template = CaptionTemplateDefaults.CreateDefaultText(
            "Default", new DefaultTextCaptionElementFactory(new FontFamily("Noto Sans JP")));
        var cue = new CaptionCue(TimeSpan.Zero, TimeSpan.FromSeconds(1), "Hello");
        var context = new CaptionElementContext(0, "Caption") { FrameSize = new PixelSize(1080, 1920) };

        TextBlock text = CreateTextBlock(CreateElements(template, cue, context).Single());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(text.Wrapping.Value, Is.EqualTo(TextWrapping.Wrap));
            Assert.That(text.BoxWidth.Value, Is.EqualTo(972));
            Assert.That(text.TextAlignment.Value, Is.EqualTo(TextAlignment.Center));
        }
    }

    [Test]
    public void TextBlockAdapter_PreservesStyleAndAuthoredPlacementWhileReplacingText()
    {
        var source = new TextBlock
        {
            Text = { Value = "Placeholder" },
            Size = { Value = 72 },
            FontWeight = { Value = FontWeight.Bold },
            Pen =
            {
                Value = new Pen
                {
                    Brush = { Value = Brushes.Black },
                    Thickness = { Value = 4 },
                }
            },
            Transform = { Value = new TranslateTransform(120, 300) },
            FilterEffect = { Value = new Blur { Sigma = { Value = new Size(2, 3) } } },
        };
        source.Opacity.SetKeyFrameAnimation(new KeyFrameAnimation<float>());
        source.Text.Expression = Expression.Create<string?>("\"Expression text\"");
        ObjectTemplateItem item = ObjectTemplateItem.CreateFromInstance(source, "Outlined caption");
        CaptionTemplate template = TextBlockCaptionTemplateAdapter.TryCreate(item)!;
        var context = new CaptionElementContext(4, "Caption", new Point(0, 200));

        ElementDescription firstDescription = CreateElements(template,
            new CaptionCue(TimeSpan.Zero, TimeSpan.FromSeconds(1), "First"),
            context).Single();
        ElementDescription secondDescription = CreateElements(template,
            new CaptionCue(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Second"),
            context).Single();
        TextBlock first = CreateTextBlock(firstDescription);
        TextBlock second = CreateTextBlock(secondDescription);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(template.Descriptor.Name, Is.EqualTo("Outlined caption"));
            Assert.That(firstDescription.Position, Is.Null);
            Assert.That(first.Text.Value, Is.EqualTo("First"));
            Assert.That(second.Text.Value, Is.EqualTo("Second"));
            Assert.That(first.Text.Expression, Is.Null);
            Assert.That(first.Size.Value, Is.EqualTo(72));
            Assert.That(first.FontWeight.Value, Is.EqualTo(FontWeight.Bold));
            Assert.That(first.Pen.Value?.Thickness.Value, Is.EqualTo(4));
            Assert.That(first.Transform.Value, Is.TypeOf<TranslateTransform>());
            Assert.That(((TranslateTransform)first.Transform.Value!).X.Value, Is.EqualTo(120));
            Assert.That(((TranslateTransform)first.Transform.Value!).Y.Value, Is.EqualTo(300));
            Assert.That(first.FilterEffect.Value, Is.TypeOf<Blur>());
            Assert.That(((Blur)first.FilterEffect.Value!).Sigma.Value, Is.EqualTo(new Size(2, 3)));
            Assert.That(first.Opacity.GetKeyFrameAnimation(), Is.Not.Null);
            Assert.That(first.Id.Value, Is.Not.EqualTo(source.Id.Value));
            Assert.That(second.Id.Value, Is.Not.EqualTo(first.Id.Value));
        }
    }

    // What is not a tag of the text object or of a subtitle format is drawn as the words it is.
    [TestCase("<name> says hi")]
    [TestCase("before </name> after")]
    [TestCase("a < b > c")]
    [TestCase("<3 you, <3 me>")]
    [TestCase("no closing <bracket")]
    [TestCase("<a><c2>\n<d>")]
    public void Cue_text_that_is_not_markup_is_drawn(string cueText)
    {
        foreach (TextBlock text in CreateCaptionObjects(cueText))
        {
            Assert.That(GetDrawnText(text), Is.EqualTo(cueText));
        }
    }

    // A subtitle's markup looks as it always has: formatting where the text object knows the tag, nothing where not.
    [TestCase("<i>one</i> <b>two</b>", "one two")]
    [TestCase("<I>one</I> <B>two</B>", "one two")]
    [TestCase("<u>one</u> <s>two</s><br>", "one two")]
    [TestCase("<font color=\"#ff0000\">one</font>", "one")]
    [TestCase("<c.yellow>one</c> <v Bob>two</v>", "one two")]
    [TestCase("<#ff0000>one</#> <size=20>two</size>", "one two")]
    [TestCase("<noparse><name></noparse>", "<name>")]
    [TestCase("<noparse=x><name></noparse>", "<name>")]
    public void Cue_text_that_is_markup_stays_as_it_was(string cueText, string drawn)
    {
        foreach (TextBlock text in CreateCaptionObjects(cueText))
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(text.Text.Value, Is.EqualTo(cueText));
                Assert.That(GetDrawnText(text), Is.EqualTo(drawn));
            }
        }
    }

    [Test]
    public void Cue_text_keeps_the_formatting_of_the_tags_around_the_words_it_shows()
    {
        foreach (TextBlock text in CreateCaptionObjects("<i>one</i> <name>"))
        {
            using TextBlock.Resource resource = text.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager });
            TextElements elements = resource.GetTextElements();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(elements.Single(element => element.Text == "one").FontStyle, Is.EqualTo(FontStyle.Italic));
                Assert.That(elements.Single(element => element.Text == "<name>").FontStyle, Is.EqualTo(FontStyle.Normal));
            }
        }
    }

    // The default look and a saved template, the two ways a cue reaches a text object.
    private static IEnumerable<TextBlock> CreateCaptionObjects(string cueText)
    {
        var cue = new CaptionCue(TimeSpan.Zero, TimeSpan.FromSeconds(1), cueText);
        var context = new CaptionElementContext(0, "Caption");
        CaptionTemplate defaultTemplate = CaptionTemplateDefaults.CreateDefaultText(
            "Default",
            new DefaultTextCaptionElementFactory(TypefaceProvider.Typeface().FontFamily));
        CaptionTemplate savedTemplate = TextBlockCaptionTemplateAdapter.TryCreate(
            ObjectTemplateItem.CreateFromInstance(new TextBlock(), "Saved"))!;

        yield return CreateTextBlock(CreateElements(defaultTemplate, cue, context).Single());
        yield return CreateTextBlock(CreateElements(savedTemplate, cue, context).Single());
    }

    private static string GetDrawnText(TextBlock text)
    {
        using TextBlock.Resource resource = text.ToResource(new CompositionContext(MediaTime.Zero) { Fonts = TestFonts.Manager });
        return string.Concat(resource.GetTextElements().Select(element => element.Text));
    }

    [Test]
    public void TextBlockAdapter_NonTextTemplateIsNotAdapted()
    {
        ObjectTemplateItem item = ObjectTemplateItem.CreateFromInstance(new EllipseShape(), "Ellipse");

        CaptionTemplate? result = TextBlockCaptionTemplateAdapter.TryCreate(item);

        Assert.That(result, Is.Null);
    }

    [Test]
    public void CustomFactory_ReceivesCueAndCanReturnMultipleElementRequests()
    {
        var factory = new MultiElementFactory();
        CaptionTemplate template = CaptionTemplateRegistryTests.CreateTemplate(
            new CaptionTemplateId("beutl.tests.bilingual"),
            "Bilingual",
            factory,
            DefaultCaptionPlacementPolicy.Instance);
        var cue = new CaptionCue(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), "Hello");
        var context = new CaptionElementContext(6, "Caption", new Point(0, 180));

        IReadOnlyList<ElementDescription> descriptions = CreateElements(template, cue, context);

        Assert.Multiple(() =>
        {
            Assert.That(factory.ReceivedCue, Is.SameAs(cue));
            Assert.That(descriptions, Has.Count.EqualTo(2));
            Assert.That(descriptions.Select(item => item.Layer), Is.EqualTo(new[] { 6, 7 }));
            Assert.That(descriptions[0].Position, Is.EqualTo(new Point(20, 30)));
            Assert.That(descriptions[1].Position, Is.EqualTo(context.DefaultPosition));
            Assert.That(
                descriptions.Select(item => CreateTextBlock(item).Text.Value),
                Is.EqualTo(new[] { "Hello", "Hello translation" }));
        });
    }

    [Test]
    public void DefaultPlacement_PreservesAnExplicitOrigin()
    {
        CaptionTemplate template = CaptionTemplateRegistryTests.CreateTemplate(
            new CaptionTemplateId("beutl.tests.origin"),
            "Origin",
            new ExplicitOriginFactory(),
            DefaultCaptionPlacementPolicy.Instance);
        var context = new CaptionElementContext(0, "Caption", new Point(100, 200));

        ElementDescription description = CreateElements(template,
            new CaptionCue(TimeSpan.Zero, TimeSpan.FromSeconds(1), "Text"),
            context).Single();

        Assert.That(description.Position, Is.EqualTo(new Point(0, 0)));
    }

    // Placement decides when and where an element goes, not how the batch places it, so what the factory asked of the
    // batch stays.
    [Test]
    public void DefaultPlacement_KeepsWhatTheFactoryAskedOfTheBatch()
    {
        CaptionTemplate template = CaptionTemplateRegistryTests.CreateTemplate(
            new CaptionTemplateId("beutl.tests.batch-placement"),
            "Batch placement",
            new BatchPlacementFactory(),
            DefaultCaptionPlacementPolicy.Instance);

        ElementDescription description = CreateElements(template,
            new CaptionCue(TimeSpan.Zero, TimeSpan.FromSeconds(1), "Text"),
            new CaptionElementContext(0, "Caption")).Single();

        Assert.Multiple(() =>
        {
            Assert.That(description.FollowsPrevious, Is.True);
            Assert.That(description.StacksAboveScene, Is.True);
        });
    }

    [Test]
    public void CreateElements_RejectsNullFactoryAndPlacementResults()
    {
        var cue = new CaptionCue(TimeSpan.Zero, TimeSpan.FromSeconds(1), "Text");
        var context = new CaptionElementContext(0, "Caption");
        CaptionTemplate nullFactoryTemplate = CaptionTemplateRegistryTests.CreateTemplate(
            new CaptionTemplateId("beutl.tests.null-factory"),
            "Null factory item",
            new NullItemFactory(),
            PreserveCaptionPlacementPolicy.Instance);
        CaptionTemplate nullPlacementTemplate = CaptionTemplateRegistryTests.CreateTemplate(
            new CaptionTemplateId("beutl.tests.null-placement"),
            "Null placement item",
            new DefaultTextCaptionElementFactory(FontFamily.Default),
            new NullPlacementPolicy());

        Assert.Multiple(() =>
        {
            Assert.That(
                () => CreateElements(nullFactoryTemplate, cue, context),
                Throws.InvalidOperationException.With.Message.Contains("null element description"));
            Assert.That(
                () => CreateElements(nullPlacementTemplate, cue, context),
                Throws.InvalidOperationException.With.Message.Contains("placement returned null"));
        });
    }

    private static IReadOnlyList<ElementDescription> CreateElements(
        CaptionTemplate template,
        CaptionCue cue,
        CaptionElementContext context)
        => template.CreateElements(cue, context);

    private static TextBlock CreateTextBlock(ElementDescription description) =>
        (TextBlock)((ElementSource.EngineObject)description.Source).Factory();

    private sealed class MultiElementFactory : ICaptionElementFactory
    {
        public CaptionCue? ReceivedCue { get; private set; }

        public IReadOnlyList<ElementDescription> CreateElements(
            CaptionCue cue,
            CaptionElementContext context)
        {
            ReceivedCue = cue;
            return
            [
                context.CreateDescription(
                    cue,
                    () => new TextBlock { Text = { Value = cue.Text } },
                    position: new Point(20, 30)),
                context.CreateDescription(
                    cue,
                    () => new TextBlock { Text = { Value = cue.Text + " translation" } },
                    layerOffset: 1),
            ];
        }
    }

    private sealed class ExplicitOriginFactory : ICaptionElementFactory
    {
        public IReadOnlyList<ElementDescription> CreateElements(
            CaptionCue cue,
            CaptionElementContext context)
            =>
            [
                context.CreateDescription(
                    cue,
                    () => new TextBlock(),
                    position: new Point(0, 0)),
            ];
    }

    private sealed class BatchPlacementFactory : ICaptionElementFactory
    {
        public IReadOnlyList<ElementDescription> CreateElements(
            CaptionCue cue,
            CaptionElementContext context)
            =>
            [
                context.CreateDescription(cue, () => new TextBlock()) with
                {
                    FollowsPrevious = true,
                    StacksAboveScene = true,
                },
            ];
    }

    private sealed class NullItemFactory : ICaptionElementFactory
    {
        public IReadOnlyList<ElementDescription> CreateElements(
            CaptionCue cue,
            CaptionElementContext context)
            => [null!];
    }

    private sealed class NullPlacementPolicy : ICaptionPlacementPolicy
    {
        public CaptionElementPlacement Place(
            CaptionCue cue,
            CaptionElementContext context,
            CaptionElementPlacement placement,
            int elementIndex)
            => null!;
    }
}
