using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.AudioVisualizerTab.ViewModels;
using Beutl.Editor.Components.AudioVisualizerTab.Views;
using Beutl.Editor.Components.ColorGradingTab.ViewModels;
using Beutl.Editor.Components.ColorScopesTab.ViewModels;
using Beutl.Editor.Components.ColorScopesTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class AgentEmbeddedToolCardTests
{
    private const string CaptureFixture = "agent-embedded-tools";

    [AvaloniaTest]
    public async Task Monitors_apply_their_config_compute_only_while_shown_and_open_in_a_tab_with_the_same_settings()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync(
            "Monitors",
            640,
            360,
            duration: MediaTime.FromSeconds(10)
        );
        await using var workspace = new AgentEditorTestWorkspace("agent-tool-card");
        AddClip(scene, "Title", "#536DF2");
        editor.HistoryManager.Commit("test setup");

        var surface = new AgentUiSurface(
            "monitors",
            "Check the levels",
            new AgentUiStackNode([
                new AgentUiToolNode(
                    AgentUiEmbeddableTools.ColorScopes,
                    Config("""{"scopeType":"vectorscope","colorSpace":"linear"}""")
                ),
                new AgentUiToolNode(
                    AgentUiEmbeddableTools.AudioVisualizer,
                    Config("""{"mode":"meter","fftSize":4096}"""),
                    Label: "Loudness"
                ),
            ])
        );
        using var model = await PresentAsync(workspace, editor, surface);

        var editorWindow = new Window
        {
            Width = 1280,
            Height = 800,
            Content = new EditView { DataContext = editor },
        };
        editorWindow.Show();
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 420, 1200);
        ColorScopesTabViewModel scopes;
        try
        {
            window.Show();
            AgentEmbeddedToolCard[] cards = await WaitForCardsAsync(view, 2, card => card.IsLive);
            scopes = (ColorScopesTabViewModel)cards[0].Context!;
            var audio = (AudioVisualizerTabViewModel)cards[1].Context!;
            Assert.Multiple(() =>
            {
                // The config reaches the tab's own settings, by name or number.
                Assert.That(scopes.SelectedScopeType.Value, Is.EqualTo(ColorScopeType.Vectorscope));
                Assert.That(scopes.ColorSpace.Value, Is.EqualTo(ScopeColorSpace.Linear));
                Assert.That(audio.SelectedMode.Value, Is.EqualTo(AudioVisualizerMode.Meter));
                Assert.That(audio.FftSize.Value, Is.EqualTo(4096));
                // A paused audio card drops audio blocks instead of copying them.
                Assert.That(audio.DropFramesWhileUnselected, Is.True);
                Assert.That(
                    scopes.IsSelected.Value && audio.IsSelected.Value,
                    Is.True,
                    "A shown monitor does not compute."
                );
                Assert.That(cards[0].GetVisualDescendants().OfType<ColorScopesTabView>().Count(), Is.EqualTo(1));
                Assert.That(cards[1].GetVisualDescendants().OfType<AudioVisualizerTabView>().Count(), Is.EqualTo(1));
                // Fitted to the narrow dock.
                Assert.That(cards.Select(card => card.Bounds.Width), Has.All.LessThanOrEqualTo(420));
            });
            cards[1].BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(view, CaptureFixture, "audio-and-scopes-420");

            // Collapsing what holds the card pauses it and takes its tool out of the tree; showing it again resumes it.
            var holder = cards[0].FindAncestorOfType<AgentSurfaceView>()!;
            holder.IsVisible = false;
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(cards.Select(card => card.IsLive), Has.All.False);
                Assert.That(
                    scopes.IsSelected.Value || audio.IsSelected.Value,
                    Is.False,
                    "A hidden monitor still computes."
                );
                Assert.That(cards[0].GetVisualDescendants().OfType<ColorScopesTabView>(), Is.Empty);
            });
            holder.IsVisible = true;
            await WaitForCardsAsync(view, 2, card => card.IsLive);
            Assert.That(scopes.IsSelected.Value, Is.True);

            // Open in tab opens the full tab with the card's settings, and a second click brings that tab forward.
            int Tabs() =>
                CountTabs<ColorScopesTabViewModel>(editor, tab =>
                    tab.SelectedScopeType.Value == ColorScopeType.Vectorscope
                );
            Assert.That(Tabs(), Is.Zero);
            Click(Named<Button>(cards[0], "ToolOpenInTabButton"));
            ColorScopesTabViewModel? docked = editor.FindToolTab<ColorScopesTabViewModel>(tab =>
                tab.SelectedScopeType.Value == ColorScopeType.Vectorscope
            );
            Assert.That(docked, Is.Not.Null.And.Not.SameAs(scopes));
            Assert.That(docked!.ColorSpace.Value, Is.EqualTo(ScopeColorSpace.Linear));
            Click(Named<Button>(cards[0], "ToolOpenInTabButton"));
            Assert.That(Tabs(), Is.EqualTo(1), "Open in tab opened a second tab with the same settings.");

            // The dock tab keeps filling its buffer while another tab is in front, as before.
            Click(Named<Button>(cards[1], "ToolOpenInTabButton"));
            AudioVisualizerTabViewModel? dockedAudio = editor.FindToolTab<AudioVisualizerTabViewModel>(tab =>
                !ReferenceEquals(tab, audio)
            );
            Assert.That(dockedAudio, Is.Not.Null);
            Assert.That(dockedAudio!.DropFramesWhileUnselected, Is.False);
        }
        finally
        {
            window.Close();
            editorWindow.Close();
            HeadlessTestHelpers.Settle();
        }

        // Leaving the visual tree disposes the embedded tools.
        Assert.That(scopes.IsSelected.Value, Is.False);
    }

    [AvaloniaTest]
    public async Task Only_the_latest_two_shown_monitors_stay_live_and_a_paused_one_resumes_on_click()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync(
            "Live cap",
            640,
            360,
            duration: MediaTime.FromSeconds(10)
        );
        await using var workspace = new AgentEditorTestWorkspace("agent-tool-card");
        AddClip(scene, "Title", "#E0864B");
        editor.HistoryManager.Commit("test setup");

        var first = new AgentUiSurface(
            "first",
            "Before",
            new AgentUiStackNode([
                new AgentUiToolNode(AgentUiEmbeddableTools.ColorScopes, Config("""{"scopeType":"waveform"}""")),
                new AgentUiToolNode(AgentUiEmbeddableTools.AudioVisualizer, Config("""{"mode":"spectrum"}""")),
            ])
        );
        var second = new AgentUiSurface(
            "second",
            "After",
            new AgentUiToolNode(AgentUiEmbeddableTools.ColorScopes, Config("""{"scopeType":"histogram"}"""))
        );
        using var model = await PresentAsync(workspace, editor, first, second);

        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 420, 1800);
        try
        {
            window.Show();
            AgentEmbeddedToolCard[] cards = await WaitForCardsAsync(view, 3, card =>
                card.IsLive || card.Classes.Contains("agent-tool-paused")
            );
            await HeadlessTestHelpers.WaitUntilAsync(
                () => cards.Count(card => card.IsLive) == 2,
                message: "Two monitors did not go live."
            );
            Assert.Multiple(() =>
            {
                Assert.That(
                    cards.Select(card => card.IsLive),
                    Is.EqualTo(new[] { false, true, true }),
                    "The oldest monitor did not pause."
                );
                Assert.That(
                    cards.Select(card => card.Context!.IsSelected.Value),
                    Is.EqualTo(new[] { false, true, true })
                );
                Assert.That(cards[0].GetVisualDescendants().OfType<ColorScopesTabView>(), Is.Empty);
                Assert.That(Named<Button>(cards[0], "ToolResumeButton").IsEffectivelyVisible, Is.True);
            });
            HeadlessCapture.SaveIfRequested(view, CaptureFixture, "live-cap-420");

            // Resuming the paused one makes it the latest; the oldest live one pauses instead.
            Click(Named<Button>(cards[0], "ToolResumeButton"));
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(cards.Select(card => card.IsLive), Is.EqualTo(new[] { true, false, true }));
                Assert.That(
                    cards.Select(card => card.Context!.IsSelected.Value),
                    Is.EqualTo(new[] { true, false, true })
                );
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task A_pinned_color_grading_card_edits_its_effect_ignores_the_selection_and_survives_undo_of_a_delete()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync(
            "Workbench",
            640,
            360,
            duration: MediaTime.FromSeconds(10)
        );
        await using var workspace = new AgentEditorTestWorkspace("agent-tool-card");
        var (clipA, gradingA) = AddClip(scene, "Interview", "#C86B4B");
        var (clipB, gradingB) = AddClip(scene, "B-roll", "#4B8BC8", layer: 1);
        gradingA.Exposure.Value = 0.5f;
        editor.HistoryManager.Commit("test setup");

        // The workbench: scopes over the grading of clip A, named by its element.
        var surface = new AgentUiSurface(
            "workbench",
            "Warm up the interview",
            new AgentUiStackNode([
                new AgentUiToolNode(AgentUiEmbeddableTools.ColorScopes, Config("""{"scopeType":"vectorscope"}""")),
                new AgentUiToolNode(
                    AgentUiEmbeddableTools.ColorGrading,
                    Config("""{"wheelMode":"liftGammaGainOffset"}"""),
                    new AgentUiToolTarget(clipA.Id.Value.ToString("D"), SceneId: scene.Id.Value.ToString("D"))
                ),
            ])
        );
        using var model = await PresentAsync(workspace, editor, surface);

        var editorWindow = new Window
        {
            Width = 1280,
            Height = 800,
            Content = new EditView { DataContext = editor },
        };
        editorWindow.Show();
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 420, 1200);
        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        try
        {
            window.Show();
            AgentEmbeddedToolCard card = await WaitForGradingAsync(view, gradingA);
            var grading = (ColorGradingTabViewModel)card.Context!;

            // Showing the adjustment sliders or switching the wheel mode changes how tall the wheels need the card to be.
            double baseHeight = card.Bounds.Height;
            grading.IsNumberEditorsVisible.Value = true;
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return card.Bounds.Height > baseHeight + 1;
                },
                message: "The grading card did not grow when its sliders were shown."
            );
            grading.IsNumberEditorsVisible.Value = false;
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return Math.Abs(card.Bounds.Height - baseHeight) <= 1;
                },
                message: "The grading card did not shrink back when its sliders were hidden."
            );
            Assert.Multiple(() =>
            {
                Assert.That(grading.WheelMode.Value, Is.EqualTo(ColorGradingWheelMode.LiftGammaGainOffset));
                Assert.That(grading.IsPinned.Value, Is.True);
                Assert.That(card.IsFollowingSelection, Is.False);
                Assert.That(Named<Button>(card, "ToolJumpButton").IsVisible, Is.True);
                Assert.That(card.Bounds.Width, Is.LessThanOrEqualTo(420));
            });
            HeadlessCapture.SaveIfRequested(view, CaptureFixture, "color-workbench-420");
            card.BringIntoView();
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(view, CaptureFixture, "color-workbench-grading-420");

            // The tab's own controls edit the pinned effect as one undoable step.
            int undoCount = editor.HistoryManager.UndoCount;
            Named<Button>(card, "ResetAllButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Multiple(() =>
            {
                Assert.That(gradingA.Exposure.Value, Is.Zero);
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
            });
            Assert.That(editor.HistoryManager.Undo(), Is.True);
            Assert.That(gradingA.Exposure.Value, Is.EqualTo(0.5f));

            // Open in tab shows the same effect, mode and pin in the dock; a second click brings that tab forward.
            Click(Named<Button>(card, "ToolOpenInTabButton"));
            ColorGradingTabViewModel? docked = editor.FindToolTab<ColorGradingTabViewModel>(tab =>
                tab.Effect.Value == gradingA
            );
            Assert.That(docked, Is.Not.Null.And.Not.SameAs(grading));
            Assert.Multiple(() =>
            {
                Assert.That(docked!.WheelMode.Value, Is.EqualTo(ColorGradingWheelMode.LiftGammaGainOffset));
                Assert.That(docked.IsPinned.Value, Is.True);
            });
            Click(Named<Button>(card, "ToolOpenInTabButton"));
            Assert.That(
                CountTabs<ColorGradingTabViewModel>(editor, tab => tab.Effect.Value == gradingA),
                Is.EqualTo(1)
            );

            // Selecting another clip does not move a pinned card.
            selection.Select(clipB);
            HeadlessTestHelpers.Render(2);
            Assert.That(grading.Effect.Value, Is.SameAs(gradingA));

            // Deleting the clip leaves a read-only note and releases the tool; undoing it brings the tool back.
            ColorGradingTabViewModel removed = grading;
            scene.RemoveChild(clipA);
            editor.HistoryManager.Commit("delete clip");
            // The embedded tool is no dock tab: it lets go of the effect instead of asking the editor to close it.
            Assert.That(removed.Effect.Value, Is.Null);
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render(1);
                    return card.Classes.Contains("agent-tool-target-unavailable");
                },
                message: "The card did not show that its target is gone."
            );
            Assert.Multiple(() =>
            {
                Assert.That(card.Target, Is.Null);
                Assert.That(grading.ExposureEditor.Value, Is.Null, "The tool of a removed effect was not released.");
                Assert.That(((ColorGradingTabViewModel)card.Context!).Effect.Value, Is.Null);
                Assert.That(Named<TextBlock>(card, "ToolMessage").IsEffectivelyVisible, Is.True);
                Assert.That(Named<Button>(card, "ToolOpenInTabButton").IsEnabled, Is.False);
            });
            HeadlessCapture.SaveIfRequested(view, CaptureFixture, "color-grading-unavailable-420");

            Assert.That(editor.HistoryManager.Undo(), Is.True);
            card = await WaitForGradingAsync(view, gradingA);
            grading = (ColorGradingTabViewModel)card.Context!;

            // Following the selection edits the selected clip's grading; pinning again keeps what the card shows.
            Named<ToggleButton>(card, "ToolFollowSelectionButton").IsChecked = true;
            Assert.That(grading.Effect.Value, Is.SameAs(gradingB));
            selection.Select(clipA);
            HeadlessTestHelpers.Render(2);
            Assert.That(grading.Effect.Value, Is.SameAs(gradingA));
            Named<ToggleButton>(card, "ToolFollowSelectionButton").IsChecked = false;
            selection.Select(clipB);
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(grading.Effect.Value, Is.SameAs(gradingA));
                Assert.That(grading.IsPinned.Value, Is.True);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        // A card first shown after its clip was deleted never saw the effect; undoing the deletion still binds it.
        scene.RemoveChild(clipA);
        editor.HistoryManager.Commit("delete clip while hidden");
        var late = new AgentTabView { DataContext = model };
        var lateWindow = AgentTabViewTests.CreateDockWindow(late, ThemeVariant.Dark, 420, 1200);
        try
        {
            lateWindow.Show();
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render(1);
                    return late.GetVisualDescendants()
                        .OfType<AgentEmbeddedToolCard>()
                        .Any(card =>
                            card.Tool?.IsTargetBound == true && card.Classes.Contains("agent-tool-target-unavailable")
                        );
                },
                message: "The late card did not show that its target is gone."
            );
            Assert.That(editor.HistoryManager.Undo(), Is.True);
            await WaitForGradingAsync(late, gradingA);
        }
        finally
        {
            lateWindow.Close();
            HeadlessTestHelpers.Settle();
        }

        // The same holds when the clip stayed and only its grading effect was removed.
        RectShape shapeA = clipA.Objects.OfType<RectShape>().Single();
        shapeA.FilterEffect.Value = null;
        editor.HistoryManager.Commit("remove grading while hidden");
        var lateEffect = new AgentTabView { DataContext = model };
        var lateEffectWindow = AgentTabViewTests.CreateDockWindow(lateEffect, ThemeVariant.Dark, 420, 1200);
        try
        {
            lateEffectWindow.Show();
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render(1);
                    return lateEffect
                        .GetVisualDescendants()
                        .OfType<AgentEmbeddedToolCard>()
                        .Any(card =>
                            card.Tool?.IsTargetBound == true && card.Classes.Contains("agent-tool-target-unavailable")
                        );
                },
                message: "The card did not show that its effect is gone."
            );
            Assert.That(editor.HistoryManager.Undo(), Is.True);
            await WaitForGradingAsync(lateEffect, gradingA);
        }
        finally
        {
            lateEffectWindow.Close();
            editorWindow.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static JsonElement Config(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(2);
    }

    private static T Named<T>(Control root, string name)
        where T : Control => root.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    // A horizontal stack gives its children only the width they ask for, and the tool views are cut to it.
    [AvaloniaTest]
    public async Task Tool_cards_in_a_horizontal_stack_take_the_width_they_are_offered()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync(
            "Side by side",
            640,
            360,
            duration: MediaTime.FromSeconds(10)
        );
        await using var workspace = new AgentEditorTestWorkspace("agent-tool-stack");
        AddClip(scene, "Title", "#536DF2");
        editor.HistoryManager.Commit("test setup");

        var surface = new AgentUiSurface(
            "monitors",
            "Side by side",
            new AgentUiStackNode(
                [
                    new AgentUiToolNode(AgentUiEmbeddableTools.ColorScopes, Config("""{"scopeType":"vectorscope"}""")),
                    new AgentUiToolNode(AgentUiEmbeddableTools.AudioVisualizer, Config("""{"mode":"meter"}""")),
                ],
                AgentUiOrientation.Horizontal
            )
        );
        using var model = await PresentAsync(workspace, editor, surface);

        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 420, 1200);
        try
        {
            window.Show();
            AgentEmbeddedToolCard[] cards = await WaitForCardsAsync(view, 2, card => card.IsLive);
            HeadlessCapture.SaveIfRequested(view, CaptureFixture, "side-by-side-420");
            double offered = cards[0].GetVisualParent()!.Bounds.Width;
            Assert.That(cards.Select(card => card.Bounds.Width), Has.All.EqualTo(offered).Within(0.5));
            Assert.That(cards[1].Bounds.Top, Is.GreaterThanOrEqualTo(cards[0].Bounds.Bottom), "one under the other");
        }
        finally
        {
            window.Close();
        }
    }

    private static int CountTabs<T>(EditViewModel editor, Func<T, bool> condition)
        where T : IToolContext
    {
        int count = 0;
        editor.FindToolTab<T>(tab =>
        {
            if (condition(tab))
                count++;
            return false;
        });
        return count;
    }

    private static async Task<AgentEmbeddedToolCard[]> WaitForCardsAsync(
        AgentTabView view,
        int count,
        Func<AgentEmbeddedToolCard, bool> ready
    )
    {
        AgentEmbeddedToolCard[] found = [];
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render(1);
                found = [.. view.GetVisualDescendants().OfType<AgentEmbeddedToolCard>()];
                return found.Length == count && found.All(ready);
            },
            message: $"{count} embedded tool cards did not get ready."
        );
        HeadlessTestHelpers.Render(2);
        return found;
    }

    private static async Task<AgentEmbeddedToolCard> WaitForGradingAsync(AgentTabView view, ColorGrading effect)
    {
        AgentEmbeddedToolCard? found = null;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render(1);
                found = view.GetVisualDescendants()
                    .OfType<AgentEmbeddedToolCard>()
                    .SingleOrDefault(card => card.Tool?.IsTargetBound == true);
                return found?.Context is ColorGradingTabViewModel { Effect.Value: { } shown }
                    && shown == effect
                    && found.Classes.Contains("agent-tool-target-live");
            },
            message: "The color grading card did not bind to its effect."
        );
        HeadlessTestHelpers.Render(3);
        return found!;
    }

    private static async Task<AgentTabViewModel> PresentAsync(
        AgentEditorTestWorkspace workspace,
        EditViewModel editor,
        params AgentUiSurface[] surfaces
    )
    {
        AgentTabViewModel model = workspace.Host.CreateWorkspace(editor)!;
        await model.InitializeAsync();
        workspace.Bridge.Script = (request, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            for (int i = 0; i < surfaces.Length; i++)
            {
                string envelope = JsonSerializer.Serialize(
                    new
                    {
                        isSuccess = true,
                        value = new
                        {
                            uiVersion = AgentUiSurfaceLimits.CurrentSchemaVersion,
                            surface = AgentUiSurfaceCodec.ToJsonElement(surfaces[i]),
                        },
                    }
                );
                workspace.Bridge.Emit(
                    new AgentToolCallStarted(
                        request.ThreadId,
                        request.TurnId,
                        now,
                        $"ui{i}",
                        "mcp__beutl__present_ui",
                        "beutl"
                    )
                );
                workspace.Bridge.Emit(
                    new AgentToolCallCompleted(
                        request.ThreadId,
                        request.TurnId,
                        now,
                        $"ui{i}",
                        AgentToolStatus.Completed,
                        [new AgentToolOutput("text", envelope)]
                    )
                );
            }
            workspace.Bridge.Emit(
                new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, now, "Adjust it here.")
            );
            return Task.CompletedTask;
        };
        model.Prompt = "Show me the tools.";
        await model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            !model.IsRunning && model.DisplayTimeline.OfType<AgentSurfaceItem>().Count() == surfaces.Length
        );
        return model;
    }

    private static (Element Element, ColorGrading Grading) AddClip(
        Scene scene,
        string name,
        string color,
        int layer = 0
    )
    {
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = layer },
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.belm")),
        };
        var grading = new ColorGrading();
        var shape = new RectShape
        {
            Width = { Value = 320 },
            Height = { Value = 180 },
            Fill = { Value = new SolidColorBrush(Color.Parse(color)) },
            FilterEffect = { Value = grading },
        };
        element.AddObject(shape);
        scene.Children.Add(element);
        return (element, grading);
    }
}
