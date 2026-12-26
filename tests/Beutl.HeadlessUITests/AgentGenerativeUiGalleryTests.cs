using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.Views;
using SkiaSharp;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

// Every Generative UI card kind in the real Agent tab dock at a narrow, a default and a wide width, in both themes. Each
// card is shown on its own and saved as <kind>-<width>-<theme>.png when BEUTL_HEADLESS_CAPTURE_DIR is set; the layout
// checks run either way.
[TestFixture, NonParallelizable]
public sealed class AgentGenerativeUiGalleryTests
{
    private const string CaptureFixture = "agent-generative-ui-gallery";
    private static readonly int[] s_widths = [350, 420, 740];

    [AvaloniaTest]
    public async Task Every_card_kind_fits_the_dock_at_each_width_in_both_themes()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync(
            "Gallery",
            640,
            360,
            duration: MediaTime.FromSeconds(10)
        );
        await using var workspace = new AgentEditorTestWorkspace("agent-gallery");
        string images = Directory.CreateDirectory(Path.Combine(TestShell.ProjectRoot(editor), "renders")).FullName;
        Fixture fixture = AddFixture(scene);
        editor.HistoryManager.Commit("test setup");
        (string Kind, string Envelope)[] cards = CreateCards(fixture, scene, images);

        AgentTabViewModel model = workspace.Host.CreateWorkspace(editor)!;
        using var disposeModel = model;
        await model.InitializeAsync();
        workspace.Bridge.Script = (request, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            foreach ((string kind, string envelope) in cards)
            {
                workspace.Bridge.Emit(
                    new AgentToolCallStarted(
                        request.ThreadId,
                        request.TurnId,
                        now,
                        kind,
                        "mcp__beutl__present_ui",
                        "beutl"
                    )
                );
                workspace.Bridge.Emit(
                    new AgentToolCallCompleted(
                        request.ThreadId,
                        request.TurnId,
                        now,
                        kind,
                        AgentToolStatus.Completed,
                        [new AgentToolOutput("text", envelope)]
                    )
                );
            }
            workspace.Bridge.Emit(
                new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, now, "Here are the cards.")
            );
            return Task.CompletedTask;
        };
        model.Prompt = "Show every card.";
        await model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            !model.IsRunning && model.DisplayTimeline.OfType<AgentSurfaceItem>().Count() == cards.Length
        );
        // Only the card from a newer Beutl is the placeholder; every other card passed validation.
        Assert.That(
            model
                .DisplayTimeline.OfType<AgentSurfaceItem>()
                .Where(item => item.Surface.SurfaceId == AgentToolSurfaces.UnavailableSurfaceId)
                .Select(item => item.ToolCallId),
            Is.EqualTo(new[] { "unavailable" })
        );

        // Monitors draw the editor's frames and audio, which need its view.
        var editorWindow = new Window
        {
            Width = 1280,
            Height = 800,
            Content = new EditView { DataContext = editor },
        };
        editorWindow.Show();
        var problems = new List<string>();
        try
        {
            foreach (ThemeVariant theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                using var dockTheme = AgentTabViewTests.UseDockTheme(theme);
                foreach (int width in s_widths)
                {
                    var view = new AgentTabView { DataContext = model };
                    Window window = AgentTabViewTests.CreateDockWindow(view, theme, width, 1100);
                    try
                    {
                        window.Show();
                        AgentSurfaceView[] surfaces = await WaitForSurfacesAsync(view, cards.Length);
                        foreach ((string kind, _) in cards)
                        {
                            AgentSurfaceView shown = ShowOnly(surfaces, kind);
                            await WaitUntilReadyAsync(shown, kind);
                            shown.BringIntoView();
                            HeadlessTestHelpers.Render(3);
                            string name = $"{kind}-{width}-{theme.Key.ToString()!.ToLowerInvariant()}";
                            problems.AddRange(FindLayoutProblems(shown).Select(problem => $"{name}: {problem}"));
                            HeadlessCapture.SaveIfRequested(view, CaptureFixture, name);
                        }
                    }
                    finally
                    {
                        window.Close();
                        HeadlessTestHelpers.Settle();
                    }
                }
            }
        }
        finally
        {
            editorWindow.Close();
            HeadlessTestHelpers.Settle();
        }

        Assert.That(problems, Is.Empty, string.Join(Environment.NewLine, problems));
    }

    [AvaloniaTest]
    public void Choice_actions_stay_outlined_and_palette_buttons_use_the_transparent_theme()
    {
        var surface = new AgentUiSurface(
            "choices",
            "Title setup",
            new AgentUiFormNode([
                new AgentUiChoiceField("looks", "Looks", [new("warm", "Warm"), new("cool", "Cool")]),
                new AgentUiPaletteField("palette", "Palette", ["#112233"], 3),
            ])
        );

        foreach (ThemeVariant theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            string captureTheme = theme == ThemeVariant.Light ? "light" : "dark";
            using var dockTheme = AgentTabViewTests.UseDockTheme(theme);
            var view = new AgentSurfaceView { Surface = surface };
            var window = new Window
            {
                Width = 350,
                Height = 600,
                RequestedThemeVariant = theme,
                Content = view,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                var form = view.GetVisualDescendants().OfType<AgentFormCard>().Single();
                var choice = form.Editor<AgentFormChoiceEditor>("looks").OptionButtons[0];
                var palette = form.Editor<AgentFormPaletteEditor>("palette");
                var swatch = palette.SwatchButtons[0];
                var remove = form.GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button => button.Name == "PaletteRemove");
                var choicePresenter = choice
                    .GetVisualDescendants()
                    .OfType<ContentPresenter>()
                    .Single(control => ReferenceEquals(control.TemplatedParent, choice));
                var choiceRing = choice
                    .GetVisualDescendants()
                    .OfType<Border>()
                    .Single(control =>
                        control.Name == "KeyboardFocusRing" && ReferenceEquals(control.TemplatedParent, choice)
                    );
                Assert.That(choicePresenter.BorderThickness, Is.EqualTo(new Thickness(1)));
                Assert.That(choicePresenter.BorderBrush is Avalonia.Media.ISolidColorBrush { Color.A: > 0 }, Is.True);
                Assert.That(choiceRing.IsVisible, Is.False);

                Assert.That(view.TryFindResource("TransparentButton", theme, out object? transparentTheme), Is.True);
                Assert.That(transparentTheme, Is.InstanceOf<ControlTheme>());
                Assert.That(swatch.Theme, Is.SameAs(transparentTheme));
                Assert.That(remove.Theme, Is.SameAs(transparentTheme));
                Assert.That(view.TryFindResource("AgentCardActionTheme", theme, out object? actionTheme), Is.True);
                Assert.That(palette.AddButton.Theme, Is.SameAs(actionTheme));

                foreach (Button button in new[] { choice, swatch, remove, palette.AddButton })
                    Assert.That(
                        BoundsIn(button, view).Right,
                        Is.LessThanOrEqualTo(view.Bounds.Width + 0.5),
                        button.Name
                    );

                HeadlessCapture.SaveIfRequested(view, "pr-5567", $"{captureTheme}-01-resting");

                Avalonia.Media.IBrush? unselected = choicePresenter.Background;
                choice.IsChecked = true;
                HeadlessTestHelpers.Render(2);
                Assert.That(choicePresenter.Background, Is.Not.EqualTo(unselected));
                var selected = choicePresenter.Background;
                var point = choice
                    .TranslatePoint(new Point(choice.Bounds.Width / 2, choice.Bounds.Height / 2), window)!
                    .Value;
                window.MouseMove(point, RawInputModifiers.None);
                HeadlessTestHelpers.Render(2);
                Assert.That(choice.IsPointerOver, Is.True);
                Assert.That(choicePresenter.Background, Is.EqualTo(selected));
                HeadlessCapture.SaveIfRequested(view, "pr-5567", $"{captureTheme}-02-selected-hover");

                window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
                HeadlessTestHelpers.Render(2);
                Assert.That(choice.IsPressed, Is.True);
                Assert.That(choicePresenter.Background, Is.EqualTo(selected));
                window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
                choice.IsChecked = false;
                HeadlessTestHelpers.Render(2);
                Assert.That(choicePresenter.Background, Is.Not.EqualTo(selected));

                window.MouseMove(
                    remove.TranslatePoint(new Point(remove.Bounds.Width / 2, remove.Bounds.Height / 2), window)!.Value,
                    RawInputModifiers.None
                );
                HeadlessTestHelpers.Render(2);
                Assert.That(remove.IsPointerOver, Is.True);

                Assert.That(remove.Focus(NavigationMethod.Tab), Is.True);
                HeadlessTestHelpers.Render(2);
                Assert.That(remove.IsFocused, Is.True);
                HeadlessCapture.SaveIfRequested(view, "pr-5567", $"{captureTheme}-03-keyboard-focus");
                Assert.That(choice.Focus(NavigationMethod.Tab), Is.True);
                HeadlessTestHelpers.Render(2);
                Assert.That(remove.IsFocused, Is.False);
                Assert.That(choiceRing.IsVisible, Is.True);
                Assert.That(choiceRing.BorderBrush, Is.Not.Null);
            }
            finally
            {
                window.Close();
                HeadlessTestHelpers.Settle();
            }
        }
    }

    private sealed record Fixture(
        Element Title,
        RectShape Plate,
        Element LowerThird,
        RectShape Bar,
        KeyFrameAnimation<float> Slide
    );

    private static Fixture AddFixture(Scene scene)
    {
        string folder = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        var title = new Element
        {
            Name = { Value = "Opening title" },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(4) },
            Uri = new Uri(Path.Combine(folder, $"{Guid.NewGuid():N}.belm")),
        };
        var plate = new RectShape
        {
            Name = { Value = "Title plate" },
            Width = { Value = 410 },
            Height = { Value = 198 },
            Fill = { Value = new SolidColorBrush(Color.Parse("#536DF2")) },
            FilterEffect = { Value = new ColorGrading() },
        };
        title.AddObject(plate);
        scene.Children.Add(title);

        var lowerThird = new Element
        {
            Name = { Value = "Lower third" },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = 1 },
            Uri = new Uri(Path.Combine(folder, $"{Guid.NewGuid():N}.belm")),
        };
        var bar = new RectShape
        {
            Name = { Value = "Name bar" },
            Width = { Value = 320 },
            Height = { Value = 48 },
            Fill = { Value = new SolidColorBrush(Color.Parse("#E0864B")) },
        };
        var slide = new KeyFrameAnimation<float>();
        slide.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 40 } });
        slide.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(1) },
                Value = { Value = 320 },
                Easing = { Value = new CircularEaseInOut() },
            }
        );
        bar.Width.SetKeyFrameAnimation(slide);
        lowerThird.AddObject(bar);
        scene.Children.Add(lowerThird);
        return new Fixture(title, plate, lowerThird, bar, slide);
    }

    private static (string Kind, string Envelope)[] CreateCards(Fixture fixture, Scene scene, string images)
    {
        string plate = fixture.Plate.Id.Value.ToString("D");
        string bar = fixture.Bar.Id.Value.ToString("D");
        string sceneId = scene.Id.Value.ToString("D");
        AgentUiSurface[] surfaces =
        [
            new(
                "text",
                "Edit summary",
                new AgentUiStackNode([
                    new AgentUiTextNode("Opening sequence", AgentUiTextTone.Heading),
                    new AgentUiTextNode(
                        "Faded the title in over half a second and moved the lower third so it no longer covers the speaker's face."
                    ),
                    new AgentUiTextNode("Both changes are one undo step each.", AgentUiTextTone.Secondary),
                    new AgentUiTextNode("Checked against the 16:9 safe area.", AgentUiTextTone.Caption),
                ]),
                Subtitle: "Scene 1 · 2 clips",
                Badge: "Applied"
            ),
            new(
                "metrics",
                "Loudness check",
                new AgentUiMetricListNode([
                    new AgentUiMetricItem("Integrated", "-14.2 LUFS", "Target -14 LUFS"),
                    new AgentUiMetricItem("True peak", "-1.1 dBTP"),
                    new AgentUiMetricItem("Loudness range", "6.3 LU", "Comfortable for speech"),
                    new AgentUiMetricItem("Clipped samples", "0"),
                    new AgentUiMetricItem("Duration", "00:01:32.10"),
                ]),
                Subtitle: "Master bus"
            ),
            new(
                "callout",
                "Export check",
                new AgentUiStackNode([
                    new AgentUiCalloutNode(
                        "Every clip is inside the scene's duration.",
                        AgentUiSeverity.Success,
                        "Timeline"
                    ),
                    new AgentUiCalloutNode(
                        "Two subtitle cues overlap between 00:00:12 and 00:00:13.",
                        AgentUiSeverity.Warning,
                        "Subtitles"
                    ),
                    new AgentUiCalloutNode(
                        "The music file is missing; relink it before exporting.",
                        AgentUiSeverity.Error,
                        "Media"
                    ),
                    new AgentUiCalloutNode("Rendering at 1080p takes about two minutes.", AgentUiSeverity.Info),
                ])
            ),
            new(
                "actionList",
                "Suggested fixes",
                new AgentUiActionListNode([
                    new AgentUiActionListItem(
                        "Fade in the title",
                        "0.5 s at 00:00:00",
                        "Suggested",
                        new AgentUiNavigateAction("Jump", "beutl://time/0")
                    ),
                    new AgentUiActionListItem(
                        "Duck the music under the interview so the dialogue stays clear",
                        "-8 dB while anyone speaks",
                        "Audio",
                        new AgentUiPromptAction("Apply", "Duck the music under the dialogue.")
                    ),
                    new AgentUiActionListItem(
                        "Copy the grade settings",
                        Action: new AgentUiCopyAction("Copy", "exposure=0.4")
                    ),
                    new AgentUiActionListItem("Review the end card", "No action needed yet"),
                ]),
                Actions:
                [
                    new AgentUiNavigateAction("Go to 3s", "beutl://time/3", Primary: true),
                    new AgentUiPromptAction("Polish shadows", "Warm up the shadows slightly."),
                    new AgentUiCopyAction("Copy summary", "Suggested fixes"),
                ]
            ),
            new(
                "propertyEditor",
                "Fine-tune the titles",
                new AgentUiPropertyEditorNode([
                    new AgentUiPropertyTarget(
                        plate,
                        "Width",
                        fixture.Title.Id.Value.ToString("D"),
                        Label: "Title width"
                    ),
                    new AgentUiPropertyTarget(plate, "Height", SceneId: sceneId),
                    new AgentUiPropertyTarget(bar, "Height", Label: "Bar height"),
                    new AgentUiPropertyTarget(bar, "NoSuchProperty", Label: "Glow"),
                    new AgentUiPropertyTarget(Guid.NewGuid().ToString("D"), "Opacity", Label: "Removed glow"),
                ]),
                Subtitle: "Drag to adjust"
            ),
            new(
                "optionGallery",
                "Title card looks",
                new AgentUiOptionGalleryNode([
                    new AgentUiOption(
                        "warm",
                        "Warm",
                        AgentOptionCompareCardTests.WritePng(images, "warm.png", SKColor.Parse("#d0773a")),
                        "Orange glow, soft shadow",
                        "A",
                        new AgentUiPromptAction("Use warm", "Apply the warm title look.")
                    ),
                    new AgentUiOption(
                        "cool",
                        "Cool",
                        AgentOptionCompareCardTests.WritePng(images, "cool.png", SKColor.Parse("#3a73d0")),
                        "Blue tint",
                        Action: new AgentUiNavigateAction("Show", "beutl://time/2")
                    ),
                    new AgentUiOption(
                        "mono",
                        "Mono",
                        AgentOptionCompareCardTests.WritePng(images, "mono.png", SKColor.Parse("#8a8a8a")),
                        "Black and white"
                    ),
                    new AgentUiOption("missing", "Missing", Path.Combine(images, "gone.png"), "The render was deleted"),
                ])
            ),
            new(
                "compare",
                "Color grade",
                new AgentUiCompareNode(
                    new AgentUiCompareImage(
                        AgentOptionCompareCardTests.WritePng(images, "before.png", SKColor.Parse("#c0392b")),
                        "Original"
                    ),
                    new AgentUiCompareImage(
                        AgentOptionCompareCardTests.WritePng(images, "after.png", SKColor.Parse("#2e86de"))
                    )
                )
            ),
            new(
                "compareSideBySide",
                "Color grade, side by side",
                new AgentUiCompareNode(
                    new AgentUiCompareImage(Path.Combine(images, "before.png"), "Original"),
                    new AgentUiCompareImage(Path.Combine(images, "after.png"), "Warmer"),
                    AgentUiCompareMode.SideBySide
                )
            ),
            new(
                "easing",
                "Lower third motion",
                new AgentUiStackNode([
                    new AgentUiEasingNode(
                        "CircularEaseInOut",
                        Target: new AgentUiEasingTarget(bar, "Width", KeyFrameIndex: 1),
                        Label: "Slide in"
                    ),
                    new AgentUiEasingNode(Spline: [0.22, 1, 0.36, 1], Label: "Snappy ease-out"),
                    new AgentUiEasingNode(
                        "BounceEaseOut",
                        Target: new AgentUiEasingTarget(Guid.NewGuid().ToString("D"), "Opacity", KeyFrameIndex: 0),
                        Label: "Removed bounce"
                    ),
                ])
            ),
            new(
                "form",
                "Title setup",
                new AgentUiFormNode([
                    new AgentUiChoiceField(
                        "looks",
                        "Looks",
                        [
                            new AgentUiChoiceOption(
                                "warm",
                                "Warm",
                                "Orange glow",
                                Image: AgentOptionCompareCardTests.WritePng(
                                    images,
                                    "choice-warm.png",
                                    SKColor.Parse("#d0773a")
                                )
                            ),
                            new AgentUiChoiceOption("cool", "Cool", Color: "#3A73D0"),
                            new AgentUiChoiceOption("wide", "Widescreen", Aspect: "16:9"),
                        ],
                        Multiple: true,
                        Help: "Pick any that fit.",
                        Required: true
                    ),
                    new AgentUiNumberField("threshold", "Silence threshold", -60, 0, 5, "dB", -40),
                    new AgentUiColorField("accent", "Accent color", Required: true),
                    new AgentUiPaletteField("palette", "Palette", ["#112233", "#D0773A"], 4),
                    new AgentUiDurationField("hold", "Hold", 2.5, 0.5, 10),
                    new AgentUiFontField(
                        "font",
                        "Title font",
                        [AgentFormCardTests.InstalledFontFamily(), "Beutl Gallery Missing Font"]
                    ),
                    new AgentUiToggleField("captions", "Burn in captions", Help: "Draws the subtitles into the video."),
                    new AgentUiTextField("note", "Note", Placeholder: "Anything else?", MaxLength: 40),
                ])
            ),
            new(
                "tool-scopes",
                "Check the levels",
                new AgentUiToolNode(AgentUiEmbeddableTools.ColorScopes, Config("""{"scopeType":"waveform"}"""))
            ),
            new(
                "tool-audio",
                "Loudness",
                new AgentUiToolNode(AgentUiEmbeddableTools.AudioVisualizer, Config("""{"mode":"meter"}"""))
            ),
            new(
                "tool-grading",
                "Warm up the title",
                new AgentUiToolNode(
                    AgentUiEmbeddableTools.ColorGrading,
                    Config("""{"wheelMode":"liftGammaGainOffset"}"""),
                    new AgentUiToolTarget(fixture.Title.Id.Value.ToString("D"), SceneId: sceneId)
                )
            ),
        ];

        // A card from a newer Beutl shows the placeholder.
        string unavailable = new JsonObject
        {
            ["isSuccess"] = true,
            ["value"] = new JsonObject
            {
                ["uiVersion"] = 99,
                ["surface"] = new JsonObject
                {
                    ["surfaceId"] = "unavailable",
                    ["title"] = "Future card",
                    ["body"] = new JsonObject { ["kind"] = "hologram" },
                    ["version"] = 99,
                },
            },
        }.ToJsonString();

        return
        [
            .. surfaces.Select(surface =>
                (
                    surface.SurfaceId,
                    JsonSerializer.Serialize(
                        new
                        {
                            isSuccess = true,
                            value = new
                            {
                                uiVersion = AgentUiSurfaceLimits.CurrentSchemaVersion,
                                surface = AgentUiSurfaceCodec.ToJsonElement(surface),
                            },
                        }
                    )
                )
            ),
            ("unavailable", unavailable),
        ];
    }

    private static JsonElement Config(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static async Task<AgentSurfaceView[]> WaitForSurfacesAsync(AgentTabView view, int count)
    {
        AgentSurfaceView[] found = [];
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render(1);
                found = view.GetVisualDescendants().OfType<AgentSurfaceView>().ToArray();
                return found.Length == count;
            },
            message: $"The Agent tab did not show {count} cards."
        );
        return found;
    }

    // The tool call id is the card's kind; the unavailable card's surface is the placeholder. The timeline item that holds
    // each other card is hidden, so the dock shows the card as it would sit alone in the thread.
    private static AgentSurfaceView ShowOnly(AgentSurfaceView[] surfaces, string kind)
    {
        AgentSurfaceView? shown = null;
        foreach (AgentSurfaceView surface in surfaces)
        {
            bool match = ((AgentSurfaceItem)surface.DataContext!).ToolCallId == kind;
            ((Control)surface.GetVisualParent()!).IsVisible = match;
            if (match)
                shown = surface;
        }
        HeadlessTestHelpers.Render(2);
        return shown!;
    }

    private static async Task WaitUntilReadyAsync(AgentSurfaceView surface, string kind)
    {
        foreach (AgentOptionGalleryCard gallery in surface.GetVisualDescendants().OfType<AgentOptionGalleryCard>())
            await gallery.PreviewsLoaded;
        foreach (AgentCompareCard compare in surface.GetVisualDescendants().OfType<AgentCompareCard>())
            await compare.ImagesLoaded;
        foreach (AgentFormCard form in surface.GetVisualDescendants().OfType<AgentFormCard>())
            await form.ImagesLoaded;

        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render(1);
                return kind switch
                {
                    "propertyEditor" => surface
                        .GetVisualDescendants()
                        .OfType<AgentPropertyEditorCard>()
                        .Single()
                        .LiveEditors.Count == 3,
                    "easing" => surface
                        .GetVisualDescendants()
                        .OfType<AgentEasingCard>()
                        .Count(card => card.Live is not null) == 1,
                    "tool-scopes" or "tool-audio" => surface
                        .GetVisualDescendants()
                        .OfType<AgentEmbeddedToolCard>()
                        .Single()
                        .IsLive,
                    "tool-grading" => surface
                        .GetVisualDescendants()
                        .OfType<AgentEmbeddedToolCard>()
                        .Single()
                        .Classes.Contains("agent-tool-target-live"),
                    _ => true,
                };
            },
            message: $"The {kind} card did not get ready."
        );
        HeadlessTestHelpers.Render(2);
    }

    // What breaks a card's layout: a control that reaches past the card's right edge, text squeezed to nothing, and text
    // in a button or a combo box that runs outside it or under the combo box's arrow. Controls inside a scroller, such as
    // a text box's text, may scroll and are left out.
    private static IEnumerable<string> FindLayoutProblems(AgentSurfaceView surface)
    {
        Border card = surface.GetVisualDescendants().OfType<Border>().First(border => border.Name == "SurfaceCard");
        double width = card.Bounds.Width;
        Control[] controls = card.GetVisualDescendants()
            .OfType<Control>()
            .Where(control => control.IsEffectivelyVisible && !IsInsideScroller(control, card))
            .ToArray();

        foreach (Control control in controls)
        {
            Rect bounds = BoundsIn(control, card);
            if (bounds.Right > width + 0.5)
                yield return $"{Describe(control)} ends at {bounds.Right:0.#} past the card's {width:0.#}";
            if (control is TextBlock { Text.Length: > 0 } text && (text.Bounds.Width < 1 || text.Bounds.Height < 1))
                yield return $"{Describe(control)} is squeezed to {text.Bounds.Width:0.#}x{text.Bounds.Height:0.#}";
        }

        foreach (Button host in controls.OfType<Button>())
        {
            Rect bounds = BoundsIn(host, card);
            foreach (TextBlock text in TextsIn(host))
            {
                Rect textBounds = BoundsIn(text, card);
                if (textBounds.X < bounds.X - 0.5 || textBounds.Right > bounds.Right + 0.5)
                    yield return $"\"{text.Text}\" runs outside its {Describe(host)}";
            }
        }

        // The surface is the only card: nothing the cards build inside it frames text like a card of its own. Controls'
        // templates and the embedded tabs' own views keep their parts.
        foreach (
            Border border in controls
                .OfType<Border>()
                .Where(border => border.TemplatedParent is null && !IsInsideView(border, card))
        )
        {
            bool stroked =
                border.BorderThickness != default
                && border.BorderBrush is not null and not Avalonia.Media.ISolidColorBrush { Color.A: 0 };
            if (stroked && TextsIn(border).Any())
                yield return $"{Describe(border)} frames \"{TextsIn(border).First().Text}\" like a card inside the card";
        }

        // Everything lines up with the card's content edges: the body is not inset past the card's padding, an embedded
        // property editor's label starts at the content's left edge and its last part ends at the right edge, and an
        // embedded tool's view spans the content.
        double contentLeft = card.Padding.Left + card.BorderThickness.Left;
        double contentRight = width - card.Padding.Right - card.BorderThickness.Right;
        Control body = card.GetVisualDescendants()
            .OfType<ContentControl>()
            .First(control => control.Name == "BodyHost");
        double bodyLeft = controls
            .Where(control => IsLeaf(control) && control.GetVisualAncestors().Contains(body))
            .Select(control => BoundsIn(control, card).X)
            .DefaultIfEmpty(contentLeft)
            .Min();
        if (bodyLeft > contentLeft + 1)
            yield return $"the content starts {bodyLeft - contentLeft:0.#} px inside the card's padding";
        foreach (
            PropertyEditor editor in controls
                .OfType<PropertyEditor>()
                .Where(editor => !editor.GetVisualAncestors().OfType<PropertyEditor>().Any())
        )
        {
            Control[] parts = editor
                .GetVisualDescendants()
                .OfType<Control>()
                .Where(part => part.IsEffectivelyVisible && IsLeaf(part))
                .ToArray();
            if (parts.Length == 0)
                continue;
            double left = parts.Min(part => BoundsIn(part, card).X);
            double right = parts.Max(part => BoundsIn(part, card).Right);
            if (Math.Abs(left - contentLeft) > 3 || Math.Abs(contentRight - right) > 3)
                yield return $"{Describe(editor)} spans {left - contentLeft:0.#} px in from the left and {contentRight - right:0.#} px in from the right";
        }
        Control[] toolViews = controls
            .Where(control =>
                control is UserControl
                && control.GetVisualParent()?.GetVisualParent() is StackPanel { Parent: AgentEmbeddedToolCard }
            )
            .ToArray();
        if (
            toolViews.Length == 0
            && controls.OfType<AgentEmbeddedToolCard>().Any(tool => tool.IsLive || tool.Target is not null)
        )
            yield return "the embedded tool's view was not found to measure";
        foreach (Control view in toolViews)
        {
            Rect bounds = BoundsIn(view, card);
            if (Math.Abs(bounds.X - contentLeft) > 1 || Math.Abs(contentRight - bounds.Right) > 1)
                yield return $"{Describe(view)} spans {bounds.X - contentLeft:0.#} px in from the left and {contentRight - bounds.Right:0.#} px in from the right";
        }

        // Explanations are tooltips: a card shows a short state, never the sentence behind it.
        string[] explanations =
        [
            AgentStrings.SurfacePropertyUnavailable,
            AgentStrings.SurfaceEasingNotLive,
            AgentStrings.SurfaceImageUnavailable,
            AgentStrings.SurfaceToolUnavailable,
            AgentStrings.SurfaceToolTargetUnavailable,
            AgentStrings.SurfaceToolNoSelection,
            AgentStrings.SurfaceToolResume,
            AgentStrings.SurfaceFormFontNotInstalled,
        ];
        foreach (
            TextBlock text in controls
                .OfType<TextBlock>()
                .Where(text =>
                    text.Text is { Length: > 0 } shown
                    && explanations.Any(explanation => shown.Contains(explanation, StringComparison.Ordinal))
                )
        )
        {
            yield return $"the card spells out \"{text.Text}\" instead of keeping it in a tooltip";
        }

        // Color wheels large enough to drag, laid out without a scroller of their own inside the card.
        foreach (ColorWheelsPanel wheels in controls.OfType<ColorWheelsPanel>())
        {
            if (wheels.PadSize < 80)
                yield return $"color wheels are only {wheels.PadSize:0} px";
            if (wheels.DesiredSize.Height > wheels.ViewportHeight + 0.5)
                yield return $"color wheels need {wheels.DesiredSize.Height:0} px of a {wheels.ViewportHeight:0} px view";
        }

        // The card names an embedded tool, so the tab's own title stays hidden.
        object? titleTheme = Application.Current!.FindResource("ToolTabBarTitleTextBlockTheme");
        foreach (TextBlock title in controls.OfType<TextBlock>().Where(text => ReferenceEquals(text.Theme, titleTheme)))
            yield return $"the embedded tab shows its own title \"{title.Text}\"";

        foreach (ComboBox combo in controls.OfType<ComboBox>())
        {
            if (
                combo
                    .GetVisualDescendants()
                    .OfType<Control>()
                    .FirstOrDefault(control => control.Name == "DropDownGlyph")
                is not { IsEffectivelyVisible: true } glyph
            )
            {
                continue;
            }
            Rect glyphBounds = BoundsIn(glyph, card);
            foreach (TextBlock text in TextsIn(combo).Where(text => !text.GetVisualAncestors().Contains(glyph)))
            {
                if (BoundsIn(text, card).Intersects(glyphBounds))
                    yield return $"\"{text.Text}\" runs under the drop-down arrow of {Describe(combo)}";
            }
        }
    }

    private static IEnumerable<TextBlock> TextsIn(Control host) =>
        host.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible && text.Text is { Length: > 0 });

    // What draws something a reader sees, as opposed to the panels and borders that only place it.
    private static bool IsLeaf(Control control) =>
        control
            is TextBlock
                or Image
                or TextBox
                or ComboBox
                or Slider
                or ToggleSwitch
                or EasingCurveEditor
                or Button
                or Avalonia.Controls.Shapes.Shape
                or Border { Background: not null and not Avalonia.Media.ISolidColorBrush { Color.A: 0 } }
        || control.GetType().Name == "FluentIcon";

    private static bool IsInsideView(Control control, Control root) =>
        control
            .GetVisualAncestors()
            .TakeWhile(ancestor => !ReferenceEquals(ancestor, root))
            .Any(ancestor => ancestor is UserControl);

    private static bool IsInsideScroller(Control control, Control root)
    {
        foreach (Visual ancestor in control.GetVisualAncestors())
        {
            if (ReferenceEquals(ancestor, root))
                return false;
            if (ancestor is ScrollContentPresenter)
                return true;
        }
        return false;
    }

    private static Rect BoundsIn(Control control, Visual root) =>
        new(control.TranslatePoint(default, root) ?? default, control.Bounds.Size);

    private static string Describe(Control control)
    {
        string name = control.Name is { Length: > 0 } value ? $"#{value}" : string.Empty;
        string text = control is TextBlock { Text: { } content } ? $" \"{content}\"" : string.Empty;
        return $"{control.GetType().Name}{name}{text}";
    }
}
