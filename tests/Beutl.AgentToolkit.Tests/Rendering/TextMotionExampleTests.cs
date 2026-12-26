using System.Numerics;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using MergePatchApplier = Beutl.AgentToolkit.MergePatch.MergePatch;

namespace Beutl.AgentToolkit.Tests.Rendering;

[NonParallelizable]
public sealed class TextMotionExampleTests
{
    private LibraryService _library = null!;
    private readonly List<TestHierarchyRoot> _roots = [];

    [SetUp]
    public void SetUp() => _library = TypeRegistration.CreateLibraryService();

    [TearDown]
    public void TearDown() => _library.Dispose();

    [Test]
    public async Task Word_stagger_shows_first_word_before_last_and_settles_to_plain_text()
    {
        DeclarativeExample example = GetExample("insert-text-word-stagger");
        Scene scene = ApplyExample(example, "word-stagger");
        TextBlock text = scene.Children.Single().Objects.OfType<TextBlock>().Single();

        Frame settled = await RenderAsync(scene, 2.0);
        List<WordBox> words = FindWordBoxes(settled, expectedWords: 4);
        foreach (WordBox word in words)
        {
            Assert.That(CountVisible(settled, word), Is.GreaterThan(20), "all words settled");
        }

        Frame early = await RenderAsync(scene, 0.10);
        Assert.Multiple(() =>
        {
            Assert.That(CountVisible(early, words[0]), Is.GreaterThan(20), "first word visible");
            Assert.That(CountVisible(early, words[3]), Is.Zero, "last word not visible");
        });

        text.FilterEffect.Value = null;
        Frame plain = await RenderAsync(scene, 2.0);
        // Split text draws each part from a whole pixel, with or without an effect. That moves a part by up to half a
        // pixel (a little more after anti-aliasing on some platforms) and changes its edges, so compare the place and the ink.
        Assert.Multiple(() =>
        {
            foreach (WordBox word in words)
            {
                (double X, double Y, double Ink) actual = Measure(settled, word);
                (double X, double Y, double Ink) expected = Measure(plain, word);
                Assert.That(actual.X, Is.EqualTo(expected.X).Within(1.0));
                Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(1.0));
                Assert.That(actual.Ink, Is.EqualTo(expected.Ink).Within(4).Percent);
            }
        });
    }

    [Test]
    public async Task Word_stagger_starts_lower_and_spring_overshoots_the_resting_position()
    {
        DeclarativeExample example = GetExample("insert-text-word-stagger");
        Scene scene = ApplyExample(example, "word-stagger-spring");

        Frame rest = await RenderAsync(scene, 2.0, renderScale: 1f);
        List<WordBox> words = FindWordBoxes(rest, expectedWords: 4, minimumGap: 20);
        WordBox first = words[0];
        float restCentroid = VerticalCentroid(rest, first.Left, first.Right);

        Frame early = await RenderAsync(scene, 0.05, renderScale: 1f);
        Frame peak = await RenderAsync(scene, 0.18, renderScale: 1f);
        float earlyCentroid = VerticalCentroid(early, first.Left, first.Right);
        float peakCentroid = VerticalCentroid(peak, first.Left, first.Right);

        Assert.Multiple(() =>
        {
            Assert.That(earlyCentroid, Is.GreaterThan(restCentroid + 15f), "lower shortly after its start");
            Assert.That(peakCentroid, Is.LessThan(restCentroid - 1f), "spring overshoots above the resting position");
        });
    }

    [Test]
    public async Task Word_stagger_with_element_at_three_seconds_matches_three_seconds_later()
    {
        DeclarativeExample example = GetExample("insert-text-word-stagger");
        Scene atZero = ApplyExample(example, "word-stagger-zero");
        Scene atThree = ApplyExample(example, "word-stagger-three");
        Element threeElement = atThree.Children.Single();
        var retimePatch = new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = threeElement.Id.Value.ToString(),
                    [nameof(Element.Start)] = TimeSpan.FromSeconds(3).ToString("c"),
                }
            ),
        };
        ApplyPatch(atThree, retimePatch);
        Assert.That(threeElement.Start.Value.ToSeconds(), Is.EqualTo(3));

        foreach (double seconds in new[] { 0.05, 0.18, 2.0 })
        {
            Frame zero = await RenderAsync(atZero, seconds);
            Frame three = await RenderAsync(atThree, seconds + 3);
            Assert.That(MaxDifference(zero, three), Is.LessThanOrEqualTo(2f / 255f), $"{seconds} s");
        }
    }

    [Test]
    public async Task Word_stagger_unit_characters_and_lines_cascade_in_each_unit()
    {
        DeclarativeExample example = GetExample("insert-text-word-stagger");
        JsonObject charactersPatch = BuildStaggerVariant(example, "A B\n        C D", TextAnimationUnit.Characters);
        JsonObject linesPatch = BuildStaggerVariant(example, "A B\n        C D", TextAnimationUnit.Lines);
        Scene charactersScene = CreateScene("word-stagger-characters");
        ApplyPatch(charactersScene, charactersPatch);
        Scene linesScene = CreateScene("word-stagger-lines");
        ApplyPatch(linesScene, linesPatch);

        Frame charactersRest = await RenderAsync(charactersScene, 2.0);
        List<WordBox> boxes = FindWordBoxes(charactersRest, expectedWords: 4);
        Frame charactersEarly = await RenderAsync(charactersScene, 0.05);
        Frame charactersMid = await RenderAsync(charactersScene, 0.13);
        Assert.Multiple(() =>
        {
            Assert.That(CountVisible(charactersEarly, boxes[0]), Is.GreaterThan(5), "character A visible");
            Assert.That(CountVisible(charactersEarly, boxes[1]), Is.Zero, "character b waits");
            Assert.That(CountVisible(charactersEarly, boxes[2]), Is.Zero, "character C waits");
            Assert.That(CountVisible(charactersEarly, boxes[3]), Is.Zero, "character D waits");
            Assert.That(CountVisible(charactersMid, boxes[0]), Is.GreaterThan(5), "A visible at 0.13 s");
            Assert.That(CountVisible(charactersMid, boxes[1]), Is.GreaterThan(5), "b visible at 0.13 s");
            Assert.That(CountVisible(charactersMid, boxes[2]), Is.Zero, "C waits at 0.13 s");
            Assert.That(CountVisible(charactersMid, boxes[3]), Is.Zero, "D waits at 0.13 s");
        });

        Frame linesEarly = await RenderAsync(linesScene, 0.05);
        Frame linesMid = await RenderAsync(linesScene, 0.13);
        Assert.Multiple(() =>
        {
            Assert.That(CountVisible(linesEarly, boxes[0]), Is.GreaterThan(5), "line 0 A visible");
            Assert.That(CountVisible(linesEarly, boxes[1]), Is.GreaterThan(5), "line 0 B visible");
            Assert.That(CountVisible(linesEarly, boxes[2]), Is.Zero, "line 1 C waits");
            Assert.That(CountVisible(linesEarly, boxes[3]), Is.Zero, "line 1 D waits");
            Assert.That(CountVisible(linesMid, boxes[2]), Is.GreaterThan(5), "line 1 C visible at 0.13 s");
            Assert.That(CountVisible(linesMid, boxes[3]), Is.GreaterThan(5), "line 1 D visible at 0.13 s");
        });
    }

    [Test]
    public async Task Caption_highlights_exactly_the_spoken_word_at_mid_time_and_at_word_start()
    {
        double[] starts = [0.20, 0.55, 0.80, 1.45];
        DeclarativeExample example = GetExample("insert-word-synced-caption");
        Scene scene = ApplyExample(example, "word-synced-caption");
        Frame plain = await RenderAsync(scene, 0.10);
        List<WordBox> boxes = FindWordBoxes(plain, expectedWords: 4);

        Assert.That(
            HighlightedWords(plain, boxes),
            Is.EqualTo(new[] { false, false, false, false }),
            "before the first word"
        );

        for (int word = 0; word < starts.Length; word++)
        {
            bool[] expected = new bool[starts.Length];
            expected[word] = true;
            Frame atStart = await RenderAsync(scene, starts[word]);
            Assert.That(HighlightedWords(atStart, boxes), Is.EqualTo(expected), $"exactly at word {word} start");

            double end = word + 1 < starts.Length ? starts[word + 1] : 2.0;
            double mid = (starts[word] + end) / 2;
            Frame atMid = await RenderAsync(scene, mid);
            Assert.That(HighlightedWords(atMid, boxes), Is.EqualTo(expected), $"in the middle at {mid} s");
        }
    }

    [Test]
    public async Task Caption_highlights_exactly_one_word_across_two_lines()
    {
        double[] starts = [0.20, 0.55, 0.80, 1.45];
        DeclarativeExample example = GetExample("insert-word-synced-caption");
        Scene scene = ApplyCaptionVariant(example, "Highlight spoken\nwords now", starts, spokenSoFar: false);
        Frame plain = await RenderAsync(scene, 0.10);
        List<WordBox> boxes = FindWordBoxes(plain, expectedWords: 4);
        Assert.That(boxes.Select(box => box.Top).Distinct().Count(), Is.EqualTo(2), "two lines");

        Assert.That(
            HighlightedWords(plain, boxes),
            Is.EqualTo(new[] { false, false, false, false }),
            "before the first word"
        );

        for (int word = 0; word < starts.Length; word++)
        {
            bool[] expected = new bool[starts.Length];
            expected[word] = true;
            Frame atStart = await RenderAsync(scene, starts[word]);
            Assert.That(HighlightedWords(atStart, boxes), Is.EqualTo(expected), $"at word {word} start");

            double end = word + 1 < starts.Length ? starts[word + 1] : 2.0;
            Frame atMid = await RenderAsync(scene, (starts[word] + end) / 2);
            Assert.That(HighlightedWords(atMid, boxes), Is.EqualTo(expected), $"in the middle of word {word}");
        }
    }

    [TestCase(3)]
    [TestCase(7)]
    public async Task Caption_selects_each_word_when_hundred_divided_by_n_is_not_exact(int wordCount)
    {
        string[] words = ["One", "two", "three", "four", "five", "six", "seven"];
        double[] starts = wordCount == 3 ? [0.20, 0.65, 1.10] : [0.20, 0.45, 0.75, 1.05, 1.35, 1.70, 2.10];
        DeclarativeExample example = GetExample("insert-word-synced-caption");
        Scene scene = ApplyCaptionVariant(example, string.Join(' ', words.Take(wordCount)), starts, spokenSoFar: false);
        Frame plain = await RenderAsync(scene, 0.10);
        List<WordBox> boxes = FindWordBoxes(plain, expectedWords: wordCount);

        Assert.That(HighlightedWords(plain, boxes), Is.EqualTo(new bool[wordCount]), "before the first word");

        for (int word = 0; word < wordCount; word++)
        {
            bool[] expected = new bool[wordCount];
            expected[word] = true;
            Frame atStart = await RenderAsync(scene, starts[word]);
            Assert.That(HighlightedWords(atStart, boxes), Is.EqualTo(expected), $"word {word} start");

            double end = word + 1 < wordCount ? starts[word + 1] : starts[word] + 0.5;
            Frame atMid = await RenderAsync(scene, (starts[word] + end) / 2);
            Assert.That(HighlightedWords(atMid, boxes), Is.EqualTo(expected), $"word {word} middle");
        }
    }

    [Test]
    public async Task Caption_variant_highlights_all_spoken_words_so_far()
    {
        double[] starts = [0.20, 0.55, 0.80, 1.45];
        DeclarativeExample example = GetExample("insert-word-synced-caption");
        Scene scene = ApplyCaptionVariant(example, "Highlight spoken words now", starts, spokenSoFar: true);
        Frame plain = await RenderAsync(scene, 0.10);
        List<WordBox> boxes = FindWordBoxes(plain, expectedWords: 4);

        Assert.That(
            HighlightedWords(plain, boxes),
            Is.EqualTo(new[] { false, false, false, false }),
            "before the first word"
        );

        for (int word = 0; word < starts.Length; word++)
        {
            bool[] expected = Enumerable.Range(0, 4).Select(index => index <= word).ToArray();
            Frame atStart = await RenderAsync(scene, starts[word]);
            Assert.That(HighlightedWords(atStart, boxes), Is.EqualTo(expected), $"at word {word} start");

            double end = word + 1 < starts.Length ? starts[word + 1] : 2.0;
            Frame atMid = await RenderAsync(scene, (starts[word] + end) / 2);
            Assert.That(HighlightedWords(atMid, boxes), Is.EqualTo(expected), $"after word {word}");
        }
    }

    [Test]
    public async Task Word_rule_counts_whitespace_separated_words_not_spaces_or_line_breaks()
    {
        const string Text = "  one  two\nthree   four  ";
        double[] starts = [0.20, 0.55, 0.80, 1.45];

        DeclarativeExample caption = GetExample("insert-word-synced-caption");
        Scene captionScene = ApplyCaptionVariant(caption, Text, starts, spokenSoFar: false);
        Frame plain = await RenderAsync(captionScene, 0.10);
        List<WordBox> boxes = FindWordBoxes(plain, expectedWords: 4);
        for (int word = 0; word < 4; word++)
        {
            bool[] expected = new bool[4];
            expected[word] = true;
            double end = word + 1 < 4 ? starts[word + 1] : 2.0;
            Frame atMid = await RenderAsync(captionScene, (starts[word] + end) / 2);
            Assert.That(HighlightedWords(atMid, boxes), Is.EqualTo(expected), $"caption word {word}");
        }

        DeclarativeExample stagger = GetExample("insert-text-word-stagger");
        JsonObject staggerPatch = BuildStaggerVariant(stagger, Text, TextAnimationUnit.Words);
        Scene staggerScene = CreateScene("word-rule-stagger");
        ApplyPatch(staggerScene, staggerPatch);
        Frame settled = await RenderAsync(staggerScene, 2.0);
        List<WordBox> staggerBoxes = FindWordBoxes(settled, expectedWords: 4);
        Frame cascade = await RenderAsync(staggerScene, 0.22);
        Assert.Multiple(() =>
        {
            Assert.That(CountVisible(cascade, staggerBoxes[0]), Is.GreaterThan(5), "word 0 started");
            Assert.That(CountVisible(cascade, staggerBoxes[1]), Is.GreaterThan(5), "word 1 started");
            Assert.That(CountVisible(cascade, staggerBoxes[2]), Is.GreaterThan(5), "word 2 started");
            Assert.That(CountVisible(cascade, staggerBoxes[3]), Is.Zero, "word 3 waits");
        });
    }

    [Test]
    public async Task Subtitle_cues_take_the_word_stagger_of_a_saved_template()
    {
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        FileEditingSession session = await CreateProjectAsync(server);
        Scene scene = session.Scene;
        await CallAsync<ApplyEditResponse>(
            server,
            "apply_edit",
            ("patch", GetExample("insert-text-word-stagger").Patch),
            ("schemaVersion", SchemaVersion.Current)
        );
        Element source = scene.Children.Single();
        ObjectTemplateSummary template = await CallAsync<ObjectTemplateSummary>(
            server,
            "save_object_template",
            ("objectId", source.Objects.OfType<TextBlock>().Single().Id.Value.ToString()),
            ("name", "Word stagger caption")
        );
        source.IsEnabled.Value = false;
        ImportSubtitlesResponse imported = await CallAsync<ImportSubtitlesResponse>(
            server,
            "import_subtitles",
            ("path", await WriteTwoCuesAsync()),
            ("templateId", template.TemplateId)
        );
        Element[] cues = FindElements(scene, imported.CreatedElementIds);

        Assert.That(
            cues.Select(cue => cue.Objects.OfType<TextBlock>().Single().Text.Value),
            Is.EqualTo(new[] { "First caption here", "Another line lands after it" })
        );
        foreach ((Element cue, int count) in cues.Zip([3, 5]))
        {
            double start = cue.Start.Value.ToSeconds();
            Frame settled = await RenderAsync(scene, start + 1.5);
            List<WordBox> words = FindWordBoxes(settled, count);
            Frame early = await RenderAsync(scene, start + 0.1);
            Assert.Multiple(() =>
            {
                Assert.That(CountVisible(early, words[0]), Is.GreaterThan(5), $"first word of the cue at {start} s");
                Assert.That(CountVisible(early, words[^1]), Is.Zero, $"last word of the cue at {start} s");
            });
        }
    }

    [Test]
    public async Task An_imported_cue_takes_the_word_highlight_through_apply_edit()
    {
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        FileEditingSession session = await CreateProjectAsync(server);
        Scene scene = session.Scene;
        ImportSubtitlesResponse imported = await CallAsync<ImportSubtitlesResponse>(
            server,
            "import_subtitles",
            ("path", await WriteTwoCuesAsync())
        );
        Element cue = FindElements(scene, imported.CreatedElementIds)[0];
        TextBlock text = cue.Objects.OfType<TextBlock>().Single();
        double[] starts = [0.1, 0.6, 1.2];
        JsonObject variant = BuildCaptionVariant(
            GetExample("insert-word-synced-caption"),
            text.Text.Value!,
            starts,
            spokenSoFar: false
        );
        JsonNode effect = variant["Elements"]![0]!["Objects"]![0]![nameof(Drawable.FilterEffect)]!;

        await CallAsync<ApplyEditResponse>(
            server,
            "apply_edit",
            (
                "patch",
                new JsonObject
                {
                    ["Elements"] = new JsonArray(
                        new JsonObject
                        {
                            [nameof(CoreObject.Id)] = cue.Id.Value.ToString(),
                            [nameof(Element.Objects)] = new JsonArray(
                                new JsonObject
                                {
                                    [nameof(CoreObject.Id)] = text.Id.Value.ToString(),
                                    [nameof(TextBlock.SplitByCharacters)] = true,
                                    [nameof(Drawable.FilterEffect)] = effect.DeepClone(),
                                }
                            ),
                        }
                    ),
                }
            ),
            ("schemaVersion", SchemaVersion.Current)
        );

        double start = cue.Start.Value.ToSeconds();
        List<WordBox> boxes = FindWordBoxes(
            await RenderAsync(scene, start + 0.05, renderScale: 2),
            expectedWords: 3,
            minimumGap: 18
        );
        Assert.That(
            HighlightedWords(await RenderAsync(scene, start + 0.8, renderScale: 2), boxes),
            Is.EqualTo(new[] { false, true, false })
        );
    }

    [Test]
    public async Task Scene3D_text_cards_stay_visible_and_their_depth_changes_how_far_they_move()
    {
        TestGpu.RequireAnyDevice();
        DeclarativeExample example = GetExample("insert-scene3d-text-cards");
        Scene scene = ApplyExample(example, "scene3d-text-cards");

        Frame first = await RenderAsync(scene, 0.0);
        Frame last = await RenderAsync(scene, 6.0);
        PixelBounds backFirst = RequireBounds(first, "blue back card", ColorBounds(first, IsBlue));
        PixelBounds backLast = RequireBounds(last, "blue back card", ColorBounds(last, IsBlue));
        RequireBounds(first, "orange middle card", ColorBounds(first, IsOrange));
        RequireBounds(last, "orange middle card", ColorBounds(last, IsOrange));
        PixelBounds frontFirst = RequireBounds(first, "green front card", ColorBounds(first, IsGreen));
        PixelBounds frontLast = RequireBounds(last, "green front card", ColorBounds(last, IsGreen));

        // Cards off center move even without depth, so compare with the same cards on one plane.
        Scene flat = CreateScene("scene3d-text-cards-flat");
        ApplyPatch(flat, BuildFlatCardsVariant(example));
        Frame flatFirst = await RenderAsync(flat, 0.0);
        Frame flatLast = await RenderAsync(flat, 6.0);
        Vector2 flatBack = Movement(
            RequireBounds(flatFirst, "flat back card", ColorBounds(flatFirst, IsBlue)),
            RequireBounds(flatLast, "flat back card", ColorBounds(flatLast, IsBlue))
        );
        Vector2 flatFront = Movement(
            RequireBounds(flatFirst, "flat front card", ColorBounds(flatFirst, IsGreen)),
            RequireBounds(flatLast, "flat front card", ColorBounds(flatLast, IsGreen))
        );

        Assert.Multiple(() =>
        {
            Assert.That(Vector2.Distance(Movement(frontFirst, frontLast), flatFront), Is.GreaterThan(20), "front card");
            Assert.That(Vector2.Distance(Movement(backFirst, backLast), flatBack), Is.GreaterThan(20), "back card");
        });
    }

    [Test]
    public async Task Scene3D_text_cards_with_compensated_scale_match_two_dimensional_card_sizes()
    {
        TestGpu.RequireAnyDevice();
        DeclarativeExample example = GetExample("insert-scene3d-text-cards");
        JsonObject defaultCameraPatch = BuildDefaultCameraVariant(example);
        Scene scene = CreateScene("scene3d-text-cards-default-camera");
        ApplyPatch(scene, defaultCameraPatch);
        Scene twoDimensionalScene = CreateTwoDimensionalCardsScene();

        Frame scene3D = await RenderAsync(scene, 0.0);
        Frame twoDimensional = await RenderAsync(twoDimensionalScene, 0.0);

        PixelBounds back3D = RequireBounds(scene3D, "blue back card", ColorBounds(scene3D, IsBlue));
        PixelBounds back2D = RequireBounds(twoDimensional, "blue back card", ColorBounds(twoDimensional, IsBlue));
        PixelBounds middle3D = RequireBounds(scene3D, "orange middle card", ColorBounds(scene3D, IsOrange));
        PixelBounds middle2D = RequireBounds(
            twoDimensional,
            "orange middle card",
            ColorBounds(twoDimensional, IsOrange)
        );
        PixelBounds front3D = RequireBounds(scene3D, "green front card", ColorBounds(scene3D, IsGreen));
        PixelBounds front2D = RequireBounds(twoDimensional, "green front card", ColorBounds(twoDimensional, IsGreen));

        using (Assert.EnterMultipleScope())
        {
            AssertSizeMatches("back card", back3D, back2D);
            AssertSizeMatches("middle card", middle3D, middle2D);
            AssertSizeMatches("front card", front3D, front2D);
        }
    }

    [Test]
    public void New_text_examples_are_discoverable_by_name_tag_and_type()
    {
        var generator = new SchemaGenerator(_library);

        Assert.Multiple(() =>
        {
            Assert.That(
                generator.GenerateExamples(nameFilter: "insert-text-word-stagger").Single().Name,
                Is.EqualTo("insert-text-word-stagger")
            );
            Assert.That(
                generator.GenerateExamples(nameFilter: "insert-word-synced-caption").Single().Name,
                Is.EqualTo("insert-word-synced-caption")
            );
            Assert.That(
                generator.GenerateExamples(nameFilter: "insert-scene3d-text-cards").Single().Name,
                Is.EqualTo("insert-scene3d-text-cards")
            );

            Assert.That(
                generator.ListExamples(categoryFilter: "stagger").Select(example => example.Name),
                Does.Contain("insert-text-word-stagger")
            );
            Assert.That(
                generator.ListExamples(categoryFilter: "karaoke").Select(example => example.Name),
                Does.Contain("insert-word-synced-caption")
            );
            Assert.That(
                generator.ListExamples(categoryFilter: "parallax").Select(example => example.Name),
                Does.Contain("insert-scene3d-text-cards")
            );
            Assert.That(
                generator.ListExamples(categoryFilter: "typography").Select(example => example.Name),
                Is.SupersetOf(
                    new[] { "insert-text-word-stagger", "insert-word-synced-caption", "insert-scene3d-text-cards" }
                )
            );

            Assert.That(
                generator.ListExamples(typeFilter: nameof(DelayAnimationEffect)).Select(example => example.Name),
                Does.Contain("insert-text-word-stagger")
            );
            Assert.That(
                generator.ListExamples(typeFilter: nameof(RangeAnimatorEffect)).Select(example => example.Name),
                Does.Contain("insert-word-synced-caption")
            );
            Assert.That(
                generator.ListExamples(typeFilter: nameof(DrawableObject3D)).Select(example => example.Name),
                Does.Contain("insert-scene3d-text-cards")
            );
            Assert.That(
                generator.ListExamples(typeFilter: nameof(SpringEasing)).Select(example => example.Name),
                Does.Contain("insert-text-word-stagger")
            );
        });
    }

    private static async Task<string> WriteTwoCuesAsync()
    {
        string path = Path.Combine(TestWorkspace.CreateDirectory(), "captions.srt");
        await File.WriteAllTextAsync(
            path,
            """
            1
            00:00:02,000 --> 00:00:04,000
            First caption here

            2
            00:00:05,000 --> 00:00:07,500
            Another line lands after it
            """
        );
        return path;
    }

    private static Element[] FindElements(Scene scene, IReadOnlyList<string> ids) =>
        scene
            .Children.Where(element => ids.Contains(element.Id.Value.ToString()))
            .OrderBy(element => element.Start.Value)
            .ToArray();

    private static async Task<FileEditingSession> CreateProjectAsync(InProcessAgentToolkitServer server)
    {
        await CallAsync<CreateProjectResponse>(
            server,
            "create_project",
            ("path", Path.Combine(TestWorkspace.CreateDirectory(), "Captions.bep")),
            ("width", 1920),
            ("height", 1080),
            ("frameRate", 30),
            ("duration", "00:00:10")
        );
        return (FileEditingSession)server.Services.GetRequiredService<AgentSessionManager>().RequireSession();
    }

    private static async Task<T> CallAsync<T>(
        InProcessAgentToolkitServer server,
        string tool,
        params (string Name, object? Value)[] args
    )
    {
        ToolResult<T> result = ToolResultReader.Read<T>(
            await server.Client.CallToolAsync(tool, args.ToDictionary(arg => arg.Name, arg => arg.Value))
        );
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        return result.Value!;
    }

    private DeclarativeExample GetExample(string name) =>
        new SchemaGenerator(_library).GenerateExamples(nameFilter: name).Single();

    private Scene CreateScene(string name, double durationSeconds = 12)
    {
        Scene scene = TestWorkspace.CreateScene(name);
        scene.Duration.Value = MediaTime.FromSeconds(durationSeconds);
        var root = new TestHierarchyRoot();
        var project = new Project();
        project.Items.Add(scene);
        root.Attach(project);
        _roots.Add(root);
        return scene;
    }

    private Scene ApplyExample(DeclarativeExample example, string name)
    {
        Scene scene = CreateScene(name);
        ApplyPatch(scene, example.Patch);
        return scene;
    }

    private static void ApplyPatch(Scene scene, JsonObject patch)
    {
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = (JsonObject)MergePatchApplier.Apply(session.Documents.Read(scene), patch)!;
        new Reconciler(TestFonts.Manager).Apply(session, desired);
    }

    private Scene ApplyCaptionVariant(DeclarativeExample example, string text, double[] starts, bool spokenSoFar)
    {
        Scene scene = CreateScene("caption-variant");
        ApplyPatch(scene, BuildCaptionVariant(example, text, starts, spokenSoFar));
        return scene;
    }

    private static JsonObject BuildStaggerVariant(DeclarativeExample example, string text, TextAnimationUnit unit)
    {
        JsonObject patch = (JsonObject)example.Patch.DeepClone();
        JsonObject textJson = ((JsonArray)patch["Elements"]![0]!["Objects"]!)[0]!.AsObject();
        textJson["Text"] = text;
        textJson[nameof(Drawable.FilterEffect)]![nameof(DelayAnimationEffect.Unit)] = (int)unit;
        return patch;
    }

    private static JsonObject BuildCaptionVariant(
        DeclarativeExample example,
        string text,
        double[] wordStarts,
        bool spokenSoFar
    )
    {
        int wordCount = wordStarts.Length;
        float slot = 100f / wordCount;
        JsonObject patch = (JsonObject)example.Patch.DeepClone();
        JsonObject textJson = ((JsonArray)patch["Elements"]![0]!["Objects"]!)[0]!.AsObject();
        JsonObject range = (JsonObject)textJson[nameof(Drawable.FilterEffect)]!;
        JsonObject animations = (JsonObject)range["Animations"]!;
        JsonObject template = (JsonObject)animations[nameof(RangeAnimatorEffect.RangeOffset)]!;
        JsonArray templateKeys = (JsonArray)template[nameof(IKeyFrameAnimation.KeyFrames)]!;
        string keyFrameType = templateKeys[0]!["$type"]!.GetValue<string>();
        string linear = templateKeys[0]!["Easing"]!.GetValue<string>();
        string hold = templateKeys[1]!["Easing"]!.GetValue<string>();

        textJson["Text"] = text;
        if (spokenSoFar)
        {
            range[nameof(RangeAnimatorEffect.RangeStart)] = 0;
            range[nameof(RangeAnimatorEffect.RangeOffset)] = 0;
            range[nameof(RangeAnimatorEffect.RangeEnd)] = 0;
            animations.Remove(nameof(RangeAnimatorEffect.RangeOffset));
            animations[nameof(RangeAnimatorEffect.RangeEnd)] = new JsonObject();
        }
        else
        {
            range[nameof(RangeAnimatorEffect.RangeEnd)] = slot;
            animations[nameof(RangeAnimatorEffect.RangeOffset)] = new JsonObject();
        }

        JsonObject animation = spokenSoFar
            ? (JsonObject)animations[nameof(RangeAnimatorEffect.RangeEnd)]!
            : (JsonObject)animations[nameof(RangeAnimatorEffect.RangeOffset)]!;
        animation["$type"] = template["$type"]!.GetValue<string>();
        animation[nameof(IKeyFrameAnimation.UseGlobalClock)] = false;
        var keys = new JsonArray();
        animation[nameof(IKeyFrameAnimation.KeyFrames)] = keys;
        keys.Add(
            new JsonObject
            {
                ["$type"] = keyFrameType,
                [nameof(KeyFrame.KeyTime)] = TimeSpan.Zero.ToString("c"),
                [nameof(KeyFrame<float>.Value)] = spokenSoFar ? 0 : -100,
                [nameof(KeyFrame.Easing)] = linear,
            }
        );
        for (int index = 0; index < wordStarts.Length; index++)
        {
            float value = spokenSoFar ? (index + 1) * slot : index * slot;
            keys.Add(
                new JsonObject
                {
                    ["$type"] = keyFrameType,
                    [nameof(KeyFrame.KeyTime)] = TimeSpan.FromSeconds(wordStarts[index]).ToString("c"),
                    [nameof(KeyFrame<float>.Value)] = value,
                    [nameof(KeyFrame.Easing)] = hold,
                }
            );
        }

        return patch;
    }

    private static JsonObject BuildDefaultCameraVariant(DeclarativeExample example)
    {
        JsonObject patch = (JsonObject)example.Patch.DeepClone();
        JsonObject scene3D = ((JsonArray)patch["Elements"]![0]!["Objects"]!)[1]!.AsObject();
        JsonObject camera = (JsonObject)scene3D["Camera"]!;
        camera["Animations"] = new JsonObject();
        camera[nameof(Camera3D.Position)] = "0,0,-935.3074";
        camera[nameof(Camera3D.Target)] = "0,0,0";
        camera["Up"] = "0,-1,0";
        camera["FieldOfView"] = 60;
        return patch;
    }

    private static JsonObject BuildFlatCardsVariant(DeclarativeExample example)
    {
        JsonObject patch = (JsonObject)example.Patch.DeepClone();
        foreach (
            JsonObject card in ((JsonArray)patch["Elements"]!)
                .Skip(1)
                .Select(element => ((JsonArray)element!["Objects"]!)[^1]!.AsObject())
        )
        {
            string[] position = card[nameof(Object3D.Position)]!.GetValue<string>().Split(',');
            card[nameof(Object3D.Position)] = $"{position[0]},{position[1]},0";
            card[nameof(Object3D.Scale)] = "1,1,1";
        }

        return patch;
    }

    private Scene CreateTwoDimensionalCardsScene()
    {
        Scene scene = CreateScene("word-cards-2d", durationSeconds: 2);
        Element back = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2), "back.belm");
        back.ZIndex.Value = 1;
        back.AddObject(
            new TextBlock
            {
                Name = { Value = "Back card text" },
                Text = { Value = "Back" },
                Size = { Value = 84 },
                Fill = { Value = new SolidColorBrush(Color.Parse("#ff38bdf8")) },
                Transform = { Value = new TranslateTransform(-430, -220) },
            }
        );

        Element plate = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2), "plate.belm");
        plate.ZIndex.Value = 2;
        plate.AddObject(
            new RectShape
            {
                Name = { Value = "Middle card plate" },
                Width = { Value = 520 },
                Height = { Value = 180 },
                Fill = { Value = new SolidColorBrush(Color.Parse("#ffff9f1c")) },
                Transform = { Value = new TranslateTransform(-20, 20) },
            }
        );

        Element middleText = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2), "middle.belm");
        middleText.ZIndex.Value = 3;
        middleText.AddObject(
            new TextBlock
            {
                Name = { Value = "Middle card text" },
                Text = { Value = "Middle" },
                Size = { Value = 88 },
                Fill = { Value = new SolidColorBrush(Color.Parse("#ff1f2937")) },
                Transform = { Value = new TranslateTransform(-20, 20) },
            }
        );

        Element front = TestWorkspace.AddElement(scene, MediaTime.Zero, MediaTime.FromSeconds(2), "front.belm");
        front.ZIndex.Value = 4;
        front.AddObject(
            new TextBlock
            {
                Name = { Value = "Front card text" },
                Text = { Value = "Front" },
                Size = { Value = 96 },
                Fill = { Value = new SolidColorBrush(Color.Parse("#ff22c55e")) },
                Transform = { Value = new TranslateTransform(400, 220) },
            }
        );
        return scene;
    }

    private static async Task<Frame> RenderAsync(Scene scene, double seconds, float renderScale = 0.5f)
    {
        using Bitmap bitmap = await new StillRenderer(new DecoderRegistry(new())).RenderBitmapAsync(
            scene,
            MediaTime.FromSeconds(seconds),
            renderScale,
            CancellationToken.None,
            TestFonts.Manager
        );
        Assert.That(bitmap.ColorType, Is.EqualTo(BitmapColorType.RgbaF16));
        Half[] raw = bitmap.GetPixelSpan<Half>().ToArray();
        float[] pixels = new float[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            pixels[i] = (float)raw[i];
        }

        return new Frame(bitmap.Width, bitmap.Height, pixels);
    }

    private static float MaxDifference(Frame left, Frame right)
    {
        Assert.That(left.Pixels, Has.Length.EqualTo(right.Pixels.Length));
        float maximum = 0;
        for (int i = 0; i < left.Pixels.Length; i++)
        {
            maximum = Math.Max(maximum, Math.Abs(left.Pixels[i] - right.Pixels[i]));
        }

        return maximum;
    }

    private sealed class Frame(int width, int height, float[] pixels)
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public float[] Pixels { get; } = pixels;

        public float AlphaAt(int x, int y) => Pixels[((y * Width) + x) * 4 + 3];

        public (float R, float G, float B, float A) ColorAt(int x, int y)
        {
            int index = ((y * Width) + x) * 4;
            float alpha = Pixels[index + 3];
            return alpha > 1e-5f
                ? (Pixels[index] / alpha, Pixels[index + 1] / alpha, Pixels[index + 2] / alpha, alpha)
                : (0f, 0f, 0f, alpha);
        }
    }

    private readonly record struct WordBox(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Right - Left;
    }

    private readonly record struct PixelBounds(int Left, int Top, int Right, int Bottom)
    {
        public double CenterX => (Left + Right) / 2.0;
        public double CenterY => (Top + Bottom) / 2.0;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    private static List<WordBox> FindWordBoxes(Frame baseline, int expectedWords, int minimumGap = 10)
    {
        bool[] rowHasInk = new bool[baseline.Height];
        for (int y = 0; y < baseline.Height; y++)
        {
            for (int x = 0; x < baseline.Width; x++)
            {
                if (baseline.AlphaAt(x, y) > 0.05f)
                {
                    rowHasInk[y] = true;
                    break;
                }
            }
        }

        var lines = new List<(int Top, int Bottom)>();
        int lineStart = -1;
        for (int y = 0; y <= baseline.Height; y++)
        {
            bool ink = y < baseline.Height && rowHasInk[y];
            if (ink && lineStart < 0)
            {
                lineStart = y;
            }
            else if (!ink && lineStart >= 0)
            {
                lines.Add((lineStart, y));
                lineStart = -1;
            }
        }

        var boxes = new List<WordBox>();
        foreach ((int top, int bottom) in lines)
        {
            bool[] columnHasInk = new bool[baseline.Width];
            for (int x = 0; x < baseline.Width; x++)
            {
                for (int y = top; y < bottom; y++)
                {
                    if (baseline.AlphaAt(x, y) > 0.05f)
                    {
                        columnHasInk[x] = true;
                        break;
                    }
                }
            }

            int wordStart = -1;
            int lastInk = -1;
            for (int x = 0; x <= baseline.Width; x++)
            {
                bool ink = x < baseline.Width && columnHasInk[x];
                if (!ink)
                {
                    continue;
                }

                if (wordStart < 0)
                {
                    wordStart = x;
                }
                else if (x - lastInk - 1 >= minimumGap)
                {
                    boxes.Add(new WordBox(wordStart, top, lastInk + 1, bottom));
                    wordStart = x;
                }

                lastInk = x;
            }

            if (wordStart >= 0)
            {
                boxes.Add(new WordBox(wordStart, top, lastInk + 1, bottom));
            }
        }

        Assert.That(boxes, Has.Count.EqualTo(expectedWords), "word segmentation");
        return boxes;
    }

    private static int CountVisible(Frame frame, WordBox box)
    {
        int count = 0;
        for (int y = box.Top; y < box.Bottom; y++)
        {
            for (int x = box.Left; x < box.Right; x++)
            {
                if (frame.AlphaAt(x, y) > 0.2f)
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static (double X, double Y, double Ink) Measure(Frame frame, WordBox box)
    {
        double x = 0,
            y = 0,
            ink = 0;
        for (int row = box.Top - 2; row < box.Bottom + 2; row++)
        {
            for (int column = box.Left - 2; column < box.Right + 2; column++)
            {
                float alpha = frame.AlphaAt(column, row);
                x += alpha * column;
                y += alpha * row;
                ink += alpha;
            }
        }

        return (x / ink, y / ink, ink);
    }

    private static float VerticalCentroid(Frame frame, int left, int right)
    {
        double sum = 0;
        double weight = 0;
        for (int y = 0; y < frame.Height; y++)
        {
            for (int x = left; x < right; x++)
            {
                float alpha = frame.AlphaAt(x, y);
                if (alpha < 0.05f)
                {
                    continue;
                }

                sum += alpha * y;
                weight += alpha;
            }
        }

        Assert.That(weight, Is.GreaterThan(0));
        return (float)(sum / weight);
    }

    private static bool[] HighlightedWords(Frame frame, List<WordBox> boxes)
    {
        bool[] highlighted = new bool[boxes.Count];
        for (int index = 0; index < boxes.Count; index++)
        {
            WordBox box = boxes[index];
            int inset = Math.Max(1, box.Width / 8);
            double sum = 0;
            int count = 0;
            for (int y = box.Top; y < box.Bottom; y++)
            {
                for (int x = box.Left + inset; x < box.Right - inset; x++)
                {
                    if (frame.AlphaAt(x, y) < 0.15f)
                    {
                        continue;
                    }

                    var (r, _, b, _) = frame.ColorAt(x, y);
                    sum += r - b;
                    count++;
                }
            }

            highlighted[index] = count > 0 && sum / count > 0.15;
        }

        return highlighted;
    }

    private static PixelBounds? ColorBounds(Frame frame, Func<float, float, float, bool> matches)
    {
        int left = int.MaxValue,
            top = int.MaxValue,
            right = int.MinValue,
            bottom = int.MinValue;
        for (int y = 0; y < frame.Height; y++)
        {
            for (int x = 0; x < frame.Width; x++)
            {
                if (frame.AlphaAt(x, y) < 0.25f)
                {
                    continue;
                }

                var (r, g, b, _) = frame.ColorAt(x, y);
                if (!matches(r, g, b))
                {
                    continue;
                }

                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x + 1);
                bottom = Math.Max(bottom, y + 1);
            }
        }

        return right > left && bottom > top ? new PixelBounds(left, top, right, bottom) : null;
    }

    private static PixelBounds RequireBounds(Frame frame, string description, PixelBounds? bounds)
    {
        Assert.That(bounds, Is.Not.Null, $"{description} visible");
        PixelBounds value = bounds!.Value;
        Assert.That(Math.Min(value.Width, value.Height), Is.GreaterThan(8), $"{description} has ink");
        return value;
    }

    private static void AssertSizeMatches(string description, PixelBounds actual, PixelBounds expected)
    {
        Assert.That(actual.Width, Is.EqualTo(expected.Width).Within(4), $"{description} width");
        Assert.That(actual.Height, Is.EqualTo(expected.Height).Within(4), $"{description} height");
    }

    private static bool IsBlue(float r, float g, float b) => b > r + 0.15f && b > g + 0.04f;

    private static bool IsGreen(float r, float g, float b) => g > r + 0.15f && g > b + 0.06f;

    private static bool IsOrange(float r, float g, float b) => r > g + 0.05f && g > b + 0.03f && r > 0.25f && b < 0.35f;

    private static Vector2 Movement(PixelBounds from, PixelBounds to) =>
        new((float)(to.CenterX - from.CenterX), (float)(to.CenterY - from.CenterY));

    private sealed class TestHierarchyRoot : Hierarchical, IHierarchicalRoot
    {
        public event EventHandler<IHierarchical>? DescendantAttached;
        public event EventHandler<IHierarchical>? DescendantDetached;

        public void Attach(Project project) => ((IModifiableHierarchical)this).AddChild(project);

        public void OnDescendantAttached(IHierarchical descendant) => DescendantAttached?.Invoke(this, descendant);

        public void OnDescendantDetached(IHierarchical descendant) => DescendantDetached?.Invoke(this, descendant);
    }
}
