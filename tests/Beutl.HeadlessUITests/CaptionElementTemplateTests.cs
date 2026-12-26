using Avalonia.Headless.NUnit;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Captions;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public class CaptionElementTemplateTests
{
    private static TranslateTransform GetTranslate(TextBlock textBlock)
    {
        return textBlock.Transform.Value switch
        {
            TranslateTransform translate => translate,
            TransformGroup group => group.Children.OfType<TranslateTransform>().Single(),
            _ => throw new AssertionException("The subtitle does not contain a translation transform."),
        };
    }

    [Test]
    public void CreateCaptionTemplates_UsesExplicitRegistryOrderAndTextTemplatesOnly()
    {
        ObjectTemplateItem zulu = ObjectTemplateItem.CreateFromInstance(new TextBlock(), "Zulu");
        ObjectTemplateItem shape = ObjectTemplateItem.CreateFromInstance(new EllipseShape(), "Shape");
        ObjectTemplateItem alpha = ObjectTemplateItem.CreateFromInstance(new TextBlock(), "Alpha");

        CaptionCatalog catalog = CaptionCatalog.ComposeWithDefaultElementFactory(
            "Default",
            [zulu, shape, alpha],
            new DefaultTextCaptionElementFactory(Beutl.Media.FontFamily.Default)
        );
        IReadOnlyList<CaptionTemplateDescriptor> result = catalog.Templates.Templates;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Has.Count.EqualTo(3));
            Assert.That(result[0].Id, Is.EqualTo(CaptionTemplateIds.DefaultText));
            Assert.That(result.Skip(1).Select(template => template.Name), Is.EqualTo(new[] { "Alpha", "Zulu" }));
        }
    }

    private static Element CreateTextElement(
        string name,
        float start,
        float length,
        int layer,
        params EngineObject[] objects
    )
    {
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(length) },
            ZIndex = { Value = layer },
        };
        foreach (EngineObject item in objects)
        {
            element.AddObject(item);
        }

        return element;
    }

    private static CaptionDocument CreateCues(params (double Start, double End, string Text)[] cues)
    {
        return new CaptionDocument(
            cues.Select(cue => new CaptionCue(TimeSpan.FromSeconds(cue.Start), TimeSpan.FromSeconds(cue.End), cue.Text))
        );
    }

    // A band and a text that last 4 seconds, a flourish of 1 second just after they start, and an ending at 5 seconds.
    private static ObjectTemplateItem CreateLowerThird()
    {
        Element band = CreateTextElement("Band", 10, 4, 3, new RectShape());
        Element text = CreateTextElement("Text", 10, 4, 4, new TextBlock { Text = { Value = "Placeholder" } });
        Element flourish = CreateTextElement("Flourish", 10.5f, 1, 5, new EllipseShape());
        Element ending = CreateTextElement("Ending", 15, 1, 6, new EllipseShape());
        var set = new ElementSet();
        set.Elements.AddRange([band, text, flourish, ending]);
        set.Groups.Add([band.Id.Value, text.Id.Value]);
        set.Groups.Add([flourish.Id.Value, ending.Id.Value]);
        return ObjectTemplateItem.CreateFromInstance(set, "Lower third");
    }

    [Test]
    public void Templates_of_elements_are_offered_when_they_hold_text()
    {
        ObjectTemplateItem Set(params Element[] elements)
        {
            var set = new ElementSet();
            set.Elements.AddRange(elements);
            return ObjectTemplateItem.CreateFromInstance(set, "Set");
        }

        var group = new DrawableGroup();
        group.Children.Add(new TextBlock());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                ElementCaptionTemplateAdapter.TryCreate(
                    ObjectTemplateItem.CreateFromInstance(CreateTextElement("Text", 0, 1, 0, new TextBlock()), "Text")
                ),
                Is.Not.Null
            );
            Assert.That(
                ElementCaptionTemplateAdapter.TryCreate(
                    ObjectTemplateItem.CreateFromInstance(CreateTextElement("Group", 0, 1, 0, group), "Group")
                ),
                Is.Not.Null,
                "Text inside a group counts."
            );
            var decorator = new DrawableDecorator();
            decorator.Children.Add(new TextBlock());
            Assert.That(
                ElementCaptionTemplateAdapter.TryCreate(
                    ObjectTemplateItem.CreateFromInstance(
                        CreateTextElement("Decorator", 0, 1, 0, decorator),
                        "Decorator"
                    )
                ),
                Is.Not.Null,
                "So does text inside a decorator."
            );
            Assert.That(
                ElementCaptionTemplateAdapter.TryCreate(
                    ObjectTemplateItem.CreateFromInstance(CreateTextElement("Shape", 0, 1, 0, new RectShape()), "Shape")
                ),
                Is.Null
            );
            Assert.That(
                ElementCaptionTemplateAdapter.TryCreate(
                    Set(
                        CreateTextElement("Shape", 0, 1, 0, new RectShape()),
                        CreateTextElement("Text", 0, 1, 1, new TextBlock())
                    )
                ),
                Is.Not.Null
            );
            Assert.That(
                ElementCaptionTemplateAdapter.TryCreate(Set(CreateTextElement("Shape", 0, 1, 0, new RectShape()))),
                Is.Null
            );
            Assert.That(
                ElementCaptionTemplateAdapter.TryCreate(
                    ObjectTemplateItem.CreateFromInstance(new TextBlock(), "Object")
                ),
                Is.Null,
                "A lone text object has its own adapter."
            );
        }
    }

    [AvaloniaTest]
    public async Task A_saved_element_takes_each_cue_in_all_its_text_and_keeps_the_rest()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("caption-element-template");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        var group = new DrawableGroup();
        group.Children.Add(new TextBlock { Text = { Value = "In a group" }, Size = { Value = 30 } });
        group.Children.Add(new RectShape());
        var decorator = new DrawableDecorator();
        decorator.Children.Add(new TextBlock { Text = { Value = "In a decorator" } });
        ObjectTemplateItem saved = ObjectTemplateItem.CreateFromInstance(
            CreateTextElement(
                "Saved",
                10,
                4,
                3,
                new TextBlock
                {
                    Text = { Value = "Placeholder" },
                    Size = { Value = 72 },
                    Transform = { Value = new TranslateTransform(45, 60) },
                },
                group,
                decorator
            ),
            "Saved"
        );
        int undoCount = editor.HistoryManager.UndoCount;

        CaptionSceneImportResult result = await CaptionSceneImporter.AddAsync(
            editor.Scene,
            adder,
            CreateCues((1, 3, "First"), (2, 6, "Second")),
            ElementCaptionTemplateAdapter.TryCreate(saved)!
        );
        HeadlessTestHelpers.Settle();

        Assert.That(result.IsSuccess, Is.True);
        Element[] elements = [.. editor.Scene.Children.OrderBy(element => element.Start.Value)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                elements.Select(element =>
                    (element.Name.Value, element.Start.Value, element.Length.Value, element.ZIndex.Value)
                ),
                Is.EqualTo(
                    new[]
                    {
                        ("Saved", MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 0),
                        ("Saved", MediaTime.FromSeconds(2), MediaTime.FromSeconds(4), 1),
                    }
                )
            );
            TextBlock text = elements[0].Objects.OfType<TextBlock>().Single();
            var inGroup = (TextBlock)elements[0].Objects.OfType<DrawableGroup>().Single().Children[0];
            Assert.That(text.Text.Value, Is.EqualTo("First"));
            Assert.That(inGroup.Text.Value, Is.EqualTo("First"));
            Assert.That(
                ((TextBlock)elements[0].Objects.OfType<DrawableDecorator>().Single().Children[0]).Text.Value,
                Is.EqualTo("First")
            );
            Assert.That(text.Size.Value, Is.EqualTo(72));
            Assert.That(inGroup.Size.Value, Is.EqualTo(30));
            Assert.That(GetTranslate(text).X.Value, Is.EqualTo(45), "The template's place stays.");
            Assert.That(elements[1].Objects.OfType<TextBlock>().Single().Text.Value, Is.EqualTo("Second"));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
        }

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        Assert.That(editor.Scene.Children, Is.Empty);
    }

    [AvaloniaTest]
    public async Task A_saved_set_goes_in_whole_for_each_cue_fitted_to_its_length()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("caption-set-template");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        int undoCount = editor.HistoryManager.UndoCount;

        CaptionSceneImportResult result = await CaptionSceneImporter.AddAsync(
            editor.Scene,
            adder,
            CreateCues((1, 3, "First"), (2, 8, "Second")),
            ElementCaptionTemplateAdapter.TryCreate(CreateLowerThird())!
        );
        HeadlessTestHelpers.Settle();

        Assert.That(result.IsSuccess, Is.True);
        using (Assert.EnterMultipleScope())
        {
            // The first cue is too short for the ending. The second overlaps it, so its set goes above the first's.
            Assert.That(
                editor.Scene.Children.Select(element =>
                    (element.Name.Value, element.Start.Value, element.Length.Value, element.ZIndex.Value)
                ),
                Is.EquivalentTo(
                    new[]
                    {
                        ("Band", MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 0),
                        ("Text", MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 1),
                        ("Flourish", MediaTime.FromSeconds(1.5), MediaTime.FromSeconds(1), 2),
                        ("Band", MediaTime.FromSeconds(2), MediaTime.FromSeconds(6), 3),
                        ("Text", MediaTime.FromSeconds(2), MediaTime.FromSeconds(6), 4),
                        ("Flourish", MediaTime.FromSeconds(2.5), MediaTime.FromSeconds(1), 5),
                        ("Ending", MediaTime.FromSeconds(7), MediaTime.FromSeconds(1), 6),
                    }
                )
            );
            Assert.That(
                editor
                    .Scene.Children.Where(element => element.Name.Value == "Text")
                    .OrderBy(element => element.Start.Value)
                    .Select(element => ((TextBlock)element.Objects[0]).Text.Value),
                Is.EqualTo(new[] { "First", "Second" })
            );
            // The flourish of the first set lost the partner of its group, and the group with it.
            Assert.That(editor.Scene.Groups, Has.Count.EqualTo(3));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
        }

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        Assert.That(editor.Scene.Children, Is.Empty);
    }

    // Going in, a set looks for room for its whole time range, so it must be given that, or it moves off its cue.
    [AvaloniaTest]
    public async Task Sets_that_overlap_only_in_the_gaps_between_their_elements_keep_their_cues()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("caption-set-gap");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        var set = new ElementSet();
        set.Elements.AddRange([
            CreateTextElement("Ornament", 10, 0.5f, 3, new EllipseShape()),
            CreateTextElement("Text", 12, 2, 4, new TextBlock { Text = { Value = "Placeholder" } }),
        ]);

        CaptionSceneImportResult result = await CaptionSceneImporter.AddAsync(
            editor.Scene,
            adder,
            CreateCues((0, 4, "First"), (2, 6, "Second")),
            ElementCaptionTemplateAdapter.TryCreate(ObjectTemplateItem.CreateFromInstance(set, "Gap"))!
        );
        HeadlessTestHelpers.Settle();

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(
            editor.Scene.Children.Select(element => (element.Name.Value, element.Start.Value, element.ZIndex.Value)),
            Is.EquivalentTo(
                new[]
                {
                    ("Ornament", MediaTime.FromSeconds(0), 0),
                    ("Text", MediaTime.FromSeconds(2), 1),
                    ("Ornament", MediaTime.FromSeconds(2), 2),
                    ("Text", MediaTime.FromSeconds(4), 3),
                }
            )
        );
    }

    [AvaloniaTest]
    public async Task Overlapping_sets_with_a_gap_between_their_layers_do_not_mix()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("caption-set-layer-gap");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        var set = new ElementSet();
        set.Elements.AddRange([
            CreateTextElement("Band", 10, 4, 3, new RectShape()),
            CreateTextElement("Text", 10, 4, 5, new TextBlock { Text = { Value = "Placeholder" } }),
        ]);

        CaptionSceneImportResult result = await CaptionSceneImporter.AddAsync(
            editor.Scene,
            adder,
            CreateCues((1, 3, "First"), (2, 4, "Second")),
            ElementCaptionTemplateAdapter.TryCreate(ObjectTemplateItem.CreateFromInstance(set, "Gap"))!
        );
        HeadlessTestHelpers.Settle();

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(
            editor.Scene.Children.Select(element => (element.Name.Value, element.Start.Value, element.ZIndex.Value)),
            Is.EquivalentTo(
                new[]
                {
                    ("Band", MediaTime.FromSeconds(1), 0),
                    ("Text", MediaTime.FromSeconds(1), 2),
                    ("Band", MediaTime.FromSeconds(2), 3),
                    ("Text", MediaTime.FromSeconds(2), 5),
                }
            )
        );
    }

    // A short cue still shows its words, and nothing of the set outlasts it.
    [AvaloniaTest]
    public async Task A_text_that_starts_too_late_for_its_cue_ends_with_the_cue()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("caption-set-late-text");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        var set = new ElementSet();
        set.Elements.AddRange([
            CreateTextElement("Ornament", 10, 0.25f, 3, new EllipseShape()),
            CreateTextElement("Text", 12, 2, 4, new TextBlock { Text = { Value = "Placeholder" } }),
            CreateTextElement("Band", 12, 2, 5, new RectShape()),
            CreateTextElement("Late", 12, 1, 6, new EllipseShape()),
        ]);

        CaptionSceneImportResult result = await CaptionSceneImporter.AddAsync(
            editor.Scene,
            adder,
            CreateCues((1, 2, "Short")),
            ElementCaptionTemplateAdapter.TryCreate(ObjectTemplateItem.CreateFromInstance(set, "Late"))!
        );
        HeadlessTestHelpers.Settle();

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(
            editor.Scene.Children.Select(element => (element.Name.Value, element.Start.Value, element.Length.Value)),
            Is.EquivalentTo(
                new[]
                {
                    ("Ornament", MediaTime.FromSeconds(1), MediaTime.FromSeconds(0.25)),
                    ("Text", MediaTime.FromSeconds(1.5), MediaTime.FromSeconds(0.5)),
                    ("Band", MediaTime.FromSeconds(1.5), MediaTime.FromSeconds(0.5)),
                }
            )
        );
    }

    [AvaloniaTest]
    public async Task A_saved_set_goes_above_the_scene_and_around_locked_layers()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("caption-set-locked");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        editor.Scene.AddChild(
            CreateTextElement("Existing", 0, 10, 0, new RectShape()),
            ElementOverlapHandling.Auto,
            true
        );
        editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsLocked = { Value = true } });

        CaptionSceneImportResult result = await CaptionSceneImporter.AddAsync(
            editor.Scene,
            adder,
            CreateCues((1, 3, "First")),
            ElementCaptionTemplateAdapter.TryCreate(CreateLowerThird())!
        );
        HeadlessTestHelpers.Settle();

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(
            editor
                .Scene.Children.Where(element => element.Name.Value != "Existing")
                .Select(element => (element.Name.Value, element.Start.Value, element.ZIndex.Value)),
            Is.EquivalentTo(
                new[]
                {
                    ("Band", MediaTime.FromSeconds(1), 1),
                    ("Text", MediaTime.FromSeconds(1), 3),
                    ("Flourish", MediaTime.FromSeconds(1.5), 4),
                }
            )
        );
    }

    [AvaloniaTest]
    public async Task Adding_with_the_default_template_CreatesPositionedIndependentSubtitles()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("caption-default-template");

        CaptionSceneImportResult result = await CaptionSceneImporter.AddAsync(
            editor.Scene,
            editor.GetRequiredService<IElementAdder>(),
            CreateCues((0, 1.25, "First"), (2, 2.1, "Second")),
            CaptionPresentationDefaults.CreateDefaultText("Default")
        );
        HeadlessTestHelpers.Settle();
        Assert.That(result.IsSuccess, Is.True);

        Element[] elements = editor.Scene.Children.ToArray();
        TextBlock[] subtitles = elements.Select(element => element.Objects.OfType<TextBlock>().Single()).ToArray();
        float expectedY = editor.Scene.FrameSize.Value.Height * 0.85f - editor.Scene.FrameSize.Value.Height / 2f;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(elements, Has.Length.EqualTo(2));
            Assert.That(
                elements.Select(element => element.Start.Value),
                Is.EqualTo(new[] { MediaTime.Zero, MediaTime.FromSeconds(2) })
            );
            Assert.That(
                elements.Select(element => element.Length.Value),
                Is.EqualTo(new[] { MediaTime.FromSeconds(1.25), MediaTime.FromSeconds(0.5) })
            );
            Assert.That(subtitles.Select(subtitle => subtitle.Text.Value), Is.EqualTo(new[] { "First", "Second" }));
            Assert.That(subtitles.Select(subtitle => subtitle.Id.Value).Distinct().Count(), Is.EqualTo(2));
            Assert.That(subtitles.All(subtitle => subtitle.Size.Value == 48), Is.True);
            Assert.That(
                subtitles.All(subtitle =>
                    subtitle.FontFamily.Value?.Name == CaptionPresentationDefaults.FontFamilyName
                ),
                Is.True
            );
            Assert.That(
                subtitles.All(subtitle =>
                {
                    TranslateTransform translate = GetTranslate(subtitle);
                    return translate.X.Value == 0 && Math.Abs(translate.Y.Value - expectedY) < 0.001f;
                }),
                Is.True
            );
        }
    }

    [AvaloniaTest]
    public async Task Adding_goes_around_locked_empty_layers()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("caption-locked-layers");
        editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsLocked = { Value = true } });

        CaptionSceneImportResult result = await CaptionSceneImporter.AddAsync(
            editor.Scene,
            editor.GetRequiredService<IElementAdder>(),
            CreateCues((0, 2, "First"), (1, 3, "Second")),
            CaptionPresentationDefaults.CreateDefaultText("Default")
        );
        HeadlessTestHelpers.Settle();
        Assert.That(result.IsSuccess, Is.True);

        Assert.That(
            editor.Scene.Children.OrderBy(element => element.Start.Value).Select(element => element.ZIndex.Value),
            Is.EqualTo(new[] { 1, 2 })
        );
    }

    [AvaloniaTest]
    public async Task Adding_with_a_saved_text_template_PreservesTemplateStyleAndPlacement()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("caption-saved-template");
        var source = new TextBlock
        {
            Text = { Value = "Placeholder" },
            Size = { Value = 72 },
            FontWeight = { Value = FontWeight.Bold },
            Transform = { Value = new TranslateTransform(45, 60) },
        };
        ObjectTemplateItem item = ObjectTemplateItem.CreateFromInstance(source, "Saved subtitle");
        CaptionTemplate saved = TextBlockCaptionTemplateAdapter.TryCreate(item)!;

        CaptionSceneImportResult result = await CaptionSceneImporter.AddAsync(
            editor.Scene,
            editor.GetRequiredService<IElementAdder>(),
            CreateCues((1, 3, "Generated text")),
            saved
        );
        HeadlessTestHelpers.Settle();
        Assert.That(result.IsSuccess, Is.True);

        Element element = editor.Scene.Children.Single();
        TextBlock subtitle = element.Objects.OfType<TextBlock>().Single();
        TranslateTransform translate = GetTranslate(subtitle);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(subtitle.Text.Value, Is.EqualTo("Generated text"));
            Assert.That(subtitle.Size.Value, Is.EqualTo(72));
            Assert.That(subtitle.FontWeight.Value, Is.EqualTo(FontWeight.Bold));
            Assert.That(translate.X.Value, Is.EqualTo(45));
            Assert.That(translate.Y.Value, Is.EqualTo(60));
            Assert.That(subtitle.Id.Value, Is.Not.EqualTo(source.Id.Value));
        }
    }
}
