using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class AgentEasingCardTests
{
    // EasingCurveEditor insets its plot so handles on the corners stay inside the bounds.
    private const double PlotInset = 12;

    [Test]
    public void Presets_are_the_easings_Beutl_ships()
    {
        string[] shipped = typeof(Easing)
            .Assembly.GetTypes()
            .Where(type =>
                type.Namespace == typeof(Easing).Namespace
                && type.IsPublic
                && !type.IsAbstract
                && type.IsAssignableTo(typeof(Easing))
                && type != typeof(SplineEasing)
                && type.GetConstructor(Type.EmptyTypes) is not null
            )
            .Select(type => type.Name)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(AgentUiEasingPresets.Names, Is.EquivalentTo(shipped));
            Assert.That(AgentUiEasingPresets.Names.Select(AgentEasingCard.FindPresetType), Has.None.Null);
            Assert.That(AgentEasingCard.FindPresetType("SplineEasing"), Is.Null);
            Assert.That(
                AgentEasingCard.CreateSnapshot(new AgentUiEasingNode("BounceEaseOut")),
                Is.TypeOf<BounceEaseOut>()
            );
        });
    }

    [AvaloniaTest]
    public void Card_without_a_target_draws_a_read_only_snapshot()
    {
        var spline = new AgentUiEasingNode(Spline: [0.22, 1, 0.36, 1], Label: "Snappy ease-out");
        var preset = new AgentUiEasingNode("BackEaseOut");
        var services = new AgentUiSurfaceServices(
            new AgentUiSurfaceChoices(),
            null,
            _ => Task.FromResult(false),
            (_, _, _) => Task.FromResult(false),
            () => new Rational(30, 1),
            null
        );
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(AgentUiNodeRenderer.Render(spline, (_, _) => { }, services));
        panel.Children.Add(AgentUiNodeRenderer.Render(preset, (_, _) => { }, services));
        var window = new Window
        {
            Width = 420,
            Height = 600,
            RequestedThemeVariant = ThemeVariant.Dark,
            Content = panel,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            AgentEasingCard[] cards = panel.Children.Cast<AgentEasingCard>().ToArray();
            Assert.Multiple(() =>
            {
                foreach (AgentEasingCard card in cards)
                {
                    Assert.That(card.Live, Is.Null);
                    Assert.That(card.Classes, Does.Contain("agent-easing-snapshot"));
                    Assert.That(card.GetVisualDescendants().OfType<EasingEditor>(), Is.Empty);
                    // Without a target there is nothing to be live, so no note says it is not.
                    Assert.That(Named<TextBlock>(card, "EasingNotLiveNote"), Is.Null);
                    Assert.That(card.Bounds.Width, Is.LessThanOrEqualTo(420));
                }

                var curve = (SplineEasing)Snapshot(cards[0]).Easing!;
                Assert.That(Snapshot(cards[0]).IsReadOnly, Is.True);
                Assert.That(
                    new[] { curve.X1, curve.Y1, curve.X2, curve.Y2 },
                    Is.EqualTo(new[] { 0.22f, 1f, 0.36f, 1f })
                );
                Assert.That(Snapshot(cards[1]).Easing, Is.TypeOf<BackEaseOut>());
                Assert.That(Snapshot(cards[0]).Bounds.Width, Is.GreaterThan(300), "The curve fills the card's width.");
                Assert.That(AutomationProperties.GetName(cards[0]), Is.EqualTo("Snappy ease-out"));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Card_edits_the_keyframe_easing_live_with_undo_and_falls_back_when_it_is_gone()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync(
            "Easing card",
            640,
            360,
            duration: MediaTime.FromSeconds(10)
        );
        await using var workspace = new AgentEditorTestWorkspace("agent-easing-card");
        var (clip, shape, animation) = AddAnimatedClip(scene);
        editor.HistoryManager.Commit("test setup");
        var slideIn = (KeyFrame)animation.KeyFrames[1];
        var settle = (KeyFrame)animation.KeyFrames[2];
        Easing slideInEasing = slideIn.Easing.Value;

        string shapeId = shape.Id.Value.ToString("D");
        var surface = new AgentUiSurface(
            "title-motion",
            "Title motion",
            new AgentUiStackNode([
                new AgentUiEasingNode(
                    "CubicEaseOut",
                    Target: new AgentUiEasingTarget(shapeId, "Width", clip.Id.Value.ToString("D"), KeyFrameIndex: 1),
                    Label: "Slide in"
                ),
                // Found by key time, as the keyframe shorthand writes it.
                new AgentUiEasingNode(
                    Spline: [0.25, 0.1, 0.25, 1],
                    Target: new AgentUiEasingTarget(shapeId, "Width", KeyTimeSeconds: 2.5),
                    Label: "Settle"
                ),
                new AgentUiEasingNode(
                    "BounceEaseOut",
                    Target: new AgentUiEasingTarget(Guid.NewGuid().ToString("D"), "Opacity", KeyFrameIndex: 0),
                    Label: "Removed bounce"
                ),
            ])
        );
        string envelope = JsonSerializer.Serialize(
            new
            {
                isSuccess = true,
                value = new
                {
                    uiVersion = AgentUiSurfaceLimits.CurrentSchemaVersion,
                    surface = AgentUiSurfaceCodec.ToJsonElement(surface),
                },
            }
        );

        using var model = workspace.Host.CreateWorkspace(editor)!;
        await model.InitializeAsync();
        workspace.Bridge.Script = (request, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(
                new AgentToolCallStarted(request.ThreadId, request.TurnId, now, "ui", "mcp__beutl__present_ui", "beutl")
            );
            workspace.Bridge.Emit(
                new AgentToolCallCompleted(
                    request.ThreadId,
                    request.TurnId,
                    now,
                    "ui",
                    AgentToolStatus.Completed,
                    [new AgentToolOutput("text", envelope)]
                )
            );
            workspace.Bridge.Emit(
                new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, now, "Tune the motion here.")
            );
            return Task.CompletedTask;
        };
        model.Prompt = "Make the title slide in snappier.";
        await model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            !model.IsRunning && model.DisplayTimeline.OfType<AgentSurfaceItem>().Any()
        );

        var editorWindow = new Window
        {
            Width = 1280,
            Height = 800,
            Content = new EditView { DataContext = editor },
        };
        editorWindow.Show();
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 420, 1400);
        EasingEditorViewModel<Easing> slideInEditor;
        try
        {
            window.Show();
            AgentEasingCard[] cards = await WaitForCardsAsync(view, live: 2);
            // Each section names its keyframe, so the embedded editors do not repeat their own "Easing" header.
            Assert.That(
                cards
                    .SelectMany(card => card.GetVisualDescendants().OfType<TextBlock>())
                    .Where(text => text.Name == "PART_HeaderTextBlock")
                    .Select(text => text.IsEffectivelyVisible),
                Is.Not.Empty.And.All.False
            );
            Assert.Multiple(() =>
            {
                Assert.That(
                    cards.Select(card => card.Live?.KeyFrame),
                    Is.EqualTo(new KeyFrame?[] { slideIn, settle, null })
                );
                Assert.That(cards[0].Live!.Animation, Is.SameAs(animation));
                Assert.That(cards[0].Live!.Property, Is.SameAs(shape.Width));
                Assert.That(Named<TextBlock>(cards[2], "EasingNotLiveNote"), Is.Not.Null);
                Assert.That(Named<TextBlock>(cards[0], "EasingNotLiveNote"), Is.Null);
                Assert.That(Snapshot(cards[2]).Easing, Is.TypeOf<BounceEaseOut>());
                // Fitted to the narrow dock: nothing spills past the card.
                Assert.That(
                    cards.SelectMany(card =>
                        card.GetVisualDescendants()
                            .OfType<Control>()
                            .Where(control => control is Button or EasingCurveEditor or ComboBox)
                            .Select(control =>
                                control.TranslatePoint(new Point(control.Bounds.Width, 0), card)!.Value.X
                                - card.Bounds.Width
                            )
                    ),
                    Has.All.LessThanOrEqualTo(0.5)
                );
            });
            slideInEditor = (EasingEditorViewModel<Easing>)cards[0].Live!.Editor.Editors.Single();
            HeadlessCapture.SaveIfRequested(view, string.Empty, "easing-card-live-420");

            // Picking a preset replaces the keyframe's easing as one undo step.
            int undoCount = editor.HistoryManager.UndoCount;
            ComboBox presets = cards[0].GetVisualDescendants().OfType<ComboBox>().Single();
            presets.SelectedItem = presets.Items.OfType<EasingItem>().Single(item => item.Type == typeof(BackEaseOut));
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(slideIn.Easing.Value, Is.TypeOf<BackEaseOut>());
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
            });
            Assert.That(editor.HistoryManager.Undo(), Is.True);
            HeadlessTestHelpers.Settle();
            Assert.That(slideIn.Easing.Value, Is.SameAs(slideInEasing));

            // Dragging the first handle of the spline replaces the spline as one undo step.
            undoCount = editor.HistoryManager.UndoCount;
            EasingCurveEditor curve = cards[1].GetVisualDescendants().OfType<EasingCurveEditor>().Single();
            Assert.That(curve.IsReadOnly, Is.False);
            curve.BringIntoView();
            HeadlessTestHelpers.Render(2);
            Point start = ToWindow(window, curve, 0.25, 0.1);
            TimelineTestHost.WaitForHitTest(window, curve, start);
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(ToWindow(window, curve, 0.4, 0.3));
            Point end = ToWindow(window, curve, 0.5, 0.6);
            window.MouseMove(end);
            window.MouseUp(end, MouseButton.Left);
            HeadlessTestHelpers.Settle();
            var dragged = (SplineEasing)settle.Easing.Value;
            Assert.Multiple(() =>
            {
                Assert.That(dragged.X1, Is.EqualTo(0.5).Within(0.02));
                Assert.That(dragged.Y1, Is.EqualTo(0.6).Within(0.02));
                Assert.That(dragged.X2, Is.EqualTo(0.25f));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
            });

            // The jump seeks to the keyframe and selects its clip; the Graph Editor opens on the property's keyframes.
            Button jump = Named<Button>(cards[0], "EasingJumpButton")!;
            jump.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            IEditorClock clock = editor.GetRequiredService<IEditorClock>();
            await HeadlessTestHelpers.WaitUntilAsync(
                () => clock.CurrentTime.Value == MediaTime.FromSeconds(1),
                message: "The jump did not move the playhead to the keyframe."
            );
            Assert.That(editor.GetRequiredService<IEditorSelection>().SelectedObject.Value, Is.SameAs(clip));

            Button graph = Named<Button>(cards[0], "EasingGraphEditorButton")!;
            graph.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Settle();
            GraphEditorTabViewModel? graphEditor = editor.FindToolTab<GraphEditorTabViewModel>();
            Assert.That(graphEditor, Is.Not.Null);
            Assert.Multiple(() =>
            {
                Assert.That(graphEditor!.Element.Value, Is.SameAs(clip));
                Assert.That(graphEditor.SelectedItem.Value?.Object, Is.SameAs(animation));
            });

            // Deleting the keyframe leaves its card read-only and disposes its editor; undoing it brings the editor back.
            animation.KeyFrames.Remove(slideIn);
            editor.HistoryManager.Commit("delete keyframe");
            cards = await WaitForCardsAsync(view, live: 1);
            Assert.Multiple(() =>
            {
                Assert.That(cards[0].Live, Is.Null);
                Assert.That(Named<TextBlock>(cards[0], "EasingNotLiveNote"), Is.Not.Null);
                Assert.That(Snapshot(cards[0]).Easing, Is.TypeOf<CubicEaseOut>());
                Assert.That(
                    slideInEditor.PropertyAdapter,
                    Is.Null,
                    "The editor of a removed keyframe was not disposed."
                );
            });
            Assert.That(editor.HistoryManager.Undo(), Is.True);
            cards = await WaitForCardsAsync(view, live: 2);
            Assert.That(cards[0].Live!.KeyFrame, Is.SameAs(slideIn));

            // Deleting the clip leaves every card read-only.
            scene.RemoveChild(clip);
            editor.HistoryManager.Commit("delete clip");
            cards = await WaitForCardsAsync(view, live: 0);
            Assert.Multiple(() =>
            {
                Assert.That(cards.Select(card => Named<TextBlock>(card, "EasingNotLiveNote")), Has.None.Null);
                Assert.That(cards.SelectMany(card => card.GetVisualDescendants().OfType<EasingEditor>()), Is.Empty);
                Assert.That(cards.Select(card => Snapshot(card).IsReadOnly), Has.All.True);
            });
            HeadlessCapture.SaveIfRequested(view, string.Empty, "easing-card-readonly-420");
            slideInEditor =
                (EasingEditorViewModel<Easing>)(await UndoAndWaitAsync(editor, view))[0].Live!.Editor.Editors.Single();
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        // Leaving the visual tree releases the editors.
        Assert.That(slideInEditor.PropertyAdapter, Is.Null, "The card kept its editor after it left the visual tree.");

        // Cards first shown after the clip was deleted never saw its object; undoing the deletion still makes them live.
        scene.RemoveChild(clip);
        editor.HistoryManager.Commit("delete clip while hidden");
        var late = new AgentTabView { DataContext = model };
        var lateWindow = AgentTabViewTests.CreateDockWindow(late, ThemeVariant.Dark, 420, 1400);
        try
        {
            lateWindow.Show();
            await WaitForCardsAsync(late, live: 0);
            await UndoAndWaitAsync(editor, late);
        }
        finally
        {
            lateWindow.Close();
            HeadlessTestHelpers.Settle();
        }

        // The same holds when only the keyframe was missing while the clip stayed (the Settle card finds it by time).
        animation.KeyFrames.Remove(settle);
        editor.HistoryManager.Commit("delete keyframe while hidden");
        var lateKeyFrame = new AgentTabView { DataContext = model };
        var lateKeyFrameWindow = AgentTabViewTests.CreateDockWindow(lateKeyFrame, ThemeVariant.Dark, 420, 1400);
        try
        {
            lateKeyFrameWindow.Show();
            await WaitForCardsAsync(lateKeyFrame, live: 1);
            await UndoAndWaitAsync(editor, lateKeyFrame);
        }
        finally
        {
            lateKeyFrameWindow.Close();
            HeadlessTestHelpers.Settle();
            editorWindow.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static async Task<AgentEasingCard[]> UndoAndWaitAsync(
        Beutl.ViewModels.EditViewModel editor,
        AgentTabView view
    )
    {
        Assert.That(editor.HistoryManager.Undo(), Is.True);
        return await WaitForCardsAsync(view, live: 2);
    }

    private static async Task<AgentEasingCard[]> WaitForCardsAsync(AgentTabView view, int live)
    {
        AgentEasingCard[] found = [];
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render(1);
                found = view.GetVisualDescendants()
                    .OfType<AgentEasingCard>()
                    .Where(card => card.IsEffectivelyVisible)
                    .ToArray();
                return found.Length == 3
                    && found.Count(card => card.Live is not null) == live
                    && found.Count(card => card.Classes.Contains("agent-easing-live")) == live;
            },
            message: $"The easing cards did not show {live} live keyframes."
        );
        HeadlessTestHelpers.Render(3);
        return found;
    }

    private static EasingCurveEditor Snapshot(AgentEasingCard card) =>
        card.GetVisualDescendants().OfType<EasingCurveEditor>().Single(curve => curve.Name == "EasingSnapshot");

    private static T? Named<T>(Control root, string name)
        where T : Control => root.GetVisualDescendants().OfType<T>().SingleOrDefault(control => control.Name == name);

    private static Point ToWindow(Window window, EasingCurveEditor curve, double x, double y)
    {
        Rect plot = new Rect(curve.Bounds.Size).Deflate(PlotInset);
        var local = new Point(plot.X + x * plot.Width, plot.Bottom - y * plot.Height);
        return curve.TranslatePoint(local, window)!.Value;
    }

    private static (Element Element, RectShape Shape, KeyFrameAnimation<float> Animation) AddAnimatedClip(Scene scene)
    {
        var element = new Element
        {
            Name = { Value = "Opening title" },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(4) },
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.belm")),
        };
        var shape = new RectShape
        {
            Name = { Value = "Title plate" },
            Width = { Value = 410 },
            Height = { Value = 198 },
            Fill = { Value = new SolidColorBrush(Color.Parse("#536DF2")) },
        };
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 40 } });
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(1) },
                Value = { Value = 410 },
                Easing = { Value = new CubicEaseOut() },
            }
        );
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(2.5) },
                Value = { Value = 380 },
                Easing = { Value = new SplineEasing(0.25f, 0.1f, 0.25f, 1f) },
            }
        );
        shape.Width.SetKeyFrameAnimation(animation);
        element.AddObject(shape);
        scene.Children.Add(element);
        return (element, shape, animation);
    }
}
