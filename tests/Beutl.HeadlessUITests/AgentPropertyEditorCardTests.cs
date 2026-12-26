using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class AgentPropertyEditorCardTests
{
    private const string CaptureFixture = "agent-property-editor-card";

    [AvaloniaTest]
    public async Task Card_embeds_live_editors_that_edit_undo_jump_and_fall_back_when_the_object_is_gone()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync(
            "Title card",
            640,
            360,
            duration: MediaTime.FromSeconds(10)
        );
        await using var workspace = new AgentEditorTestWorkspace("agent-property-card");
        var (clip, shape) = AddClip(scene);
        editor.HistoryManager.Commit("test setup");

        var surface = new AgentUiSurface(
            "tune-title",
            "Fine-tune the title",
            new AgentUiPropertyEditorNode([
                new AgentUiPropertyTarget(
                    shape.Id.Value.ToString("D"),
                    "Width",
                    clip.Id.Value.ToString("D"),
                    Label: "Title width"
                ),
                // Names match the way the document spells them, whatever the case.
                new AgentUiPropertyTarget(
                    shape.Id.Value.ToString("N"),
                    "height",
                    SceneId: scene.Id.Value.ToString("D")
                ),
                new AgentUiPropertyTarget(Guid.NewGuid().ToString("D"), "Opacity", Label: "Removed glow"),
                // An object of another scene is not edited from this scene's tab.
                new AgentUiPropertyTarget(shape.Id.Value.ToString("D"), "Width", SceneId: Guid.NewGuid().ToString("D")),
                // The object is here but has no such property, so the row stays unavailable and is never retried.
                new AgentUiPropertyTarget(shape.Id.Value.ToString("D"), "NoSuchProperty", Label: "Missing property"),
            ]),
            Subtitle: "Drag to adjust"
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
                new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, now, "Adjust the title here.")
            );
            return Task.CompletedTask;
        };
        model.Prompt = "Make the title a bit narrower.";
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
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 420, 900);
        NumberEditorViewModel<float> widthEditor;
        try
        {
            window.Show();
            AgentPropertyEditorCard card = await WaitForCardAsync(view, live: 2);
            Assert.Multiple(() =>
            {
                Assert.That(
                    card.LiveEditors.Select(item => item.Property),
                    Is.EqualTo(new IProperty[] { shape.Width, shape.Height })
                );
                // One group per object: both properties of the shape share its header and its jump, and the property the
                // shape does not have is noted in that group. Each object that is not here gets one note.
                Assert.That(
                    Rows(card, "agent-property-live").Select(AutomationName),
                    Is.EqualTo(new[] { "Title plate" })
                );
                Assert.That(
                    card.GetVisualDescendants().OfType<Button>().Count(button => button.Name == "PropertyJumpButton"),
                    Is.EqualTo(1)
                );
                Assert.That(
                    card.GetVisualDescendants()
                        .OfType<Grid>()
                        .Where(row => row.Classes.Contains("agent-property-missing"))
                        .Select(AutomationName),
                    Is.EqualTo(new[] { "Missing property" })
                );
                Assert.That(
                    Rows(card, "agent-property-unavailable").Select(AutomationName),
                    Is.EqualTo(new[] { "Removed glow", "Width" })
                );
                // The editors name their properties; the agent's label, which says something else, is its row's tooltip.
                Assert.That(
                    card.GetVisualDescendants()
                        .OfType<ContentControl>()
                        .Where(row =>
                            row.GetType() == typeof(ContentControl) && row.DataContext is IPropertyEditorContext
                        )
                        .Select(row => ToolTip.GetTip(row)),
                    Is.EqualTo(new object?[] { "Title width", null })
                );
                // Fitted to the narrow dock: no editor's box spills past the card. The editors are drawn out over their
                // own row padding, so their boxes rather than their bounds are what reaches the card's edge.
                Assert.That(
                    card.GetVisualDescendants()
                        .OfType<NumberEditor<float>>()
                        .SelectMany(control => control.GetVisualDescendants().OfType<TextBox>())
                        .Select(box => box.TranslatePoint(new Point(box.Bounds.Width, 0), card)!.Value.X),
                    Is.Not.Empty.And.All.LessThanOrEqualTo(card.Bounds.Width + 0.5)
                );
            });
            widthEditor = (NumberEditorViewModel<float>)card.LiveEditors[0].Editors.Single();
            NumberEditor<float>[] controls = card.GetVisualDescendants().OfType<NumberEditor<float>>().ToArray();
            Assert.That(
                controls.Select(control => control.DataContext),
                Is.EqualTo(new object[] { widthEditor, card.LiveEditors[1].Editors.Single() })
            );
            HeadlessCapture.SaveIfRequested(view, CaptureFixture, "property-editor-card-420");

            // Typing into the embedded editor edits the shape at once and records one undo step.
            int undoCount = editor.HistoryManager.UndoCount;
            TextBox widthBox = controls[0].GetVisualDescendants().OfType<TextBox>().First();
            widthBox.Focus();
            widthBox.SelectAll();
            window.KeyTextInput("320");
            controls[1].GetVisualDescendants().OfType<TextBox>().First().Focus();
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(shape.Width.Value, Is.EqualTo(320f));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
            });
            Assert.That(editor.HistoryManager.Undo(), Is.True);
            Assert.That(shape.Width.Value, Is.EqualTo(410f));
            HeadlessTestHelpers.Render(2);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(controls[0].Value, Is.EqualTo(410f));
                // Edits did not rebuild the live rows for the target that can never be edited here.
                Assert.That(card.LiveEditors[0].Editors.Single(), Is.SameAs(widthEditor));
            });

            // The jump selects the clip and reveals the property, like the property's Markdown link.
            var properties = editor.FindToolTab<ElementPropertyTabViewModel>()!;
            (EngineObjectPropertyViewModel Item, IPropertyEditorContext? Property)? revealed = null;
            using var reveal = properties.RevealRequested.Subscribe(target => revealed = target);
            Button jump = Rows(card, "agent-property-live")
                .First()
                .GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button.Name == "PropertyJumpButton");
            jump.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTestHelpers.WaitUntilAsync(() => revealed is not null);
            Assert.That(editor.GetRequiredService<IEditorSelection>().SelectedObject.Value, Is.SameAs(clip));
            Assert.That(revealed!.Value.Item.Model, Is.SameAs(shape));
            Assert.That(
                revealed.Value.Property,
                Is.SameAs(revealed.Value.Item.Fields.Find(shape, "Width")).And.Not.Null
            );

            // Deleting the clip leaves read-only rows and disposes the editors; undoing it brings them back.
            scene.RemoveChild(clip);
            editor.HistoryManager.Commit("delete clip");
            card = await WaitForCardAsync(view, live: 0);
            Assert.Multiple(() =>
            {
                // The deleted shape keeps one note under its name for all three of its targets.
                Assert.That(
                    Rows(card, "agent-property-unavailable").Select(AutomationName),
                    Is.EqualTo(new[] { "Title plate", "Removed glow", "Width" })
                );
                Assert.That(widthEditor.PropertyAdapter, Is.Null, "The editor of a removed object was not disposed.");
                Assert.That(card.GetVisualDescendants().OfType<NumberEditor<float>>(), Is.Empty);
            });
            HeadlessCapture.SaveIfRequested(view, CaptureFixture, "property-editor-card-unavailable-420");

            Assert.That(editor.HistoryManager.Undo(), Is.True);
            card = await WaitForCardAsync(view, live: 2);
            widthEditor = (NumberEditorViewModel<float>)card.LiveEditors[0].Editors.Single();
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        // Leaving the visual tree releases the editors; showing the thread again binds a new set.
        Assert.That(widthEditor.PropertyAdapter, Is.Null, "The card kept its editors after it left the visual tree.");
        var reopened = new AgentTabView { DataContext = model };
        var reopenedWindow = AgentTabViewTests.CreateDockWindow(reopened, ThemeVariant.Dark, 420, 900);
        try
        {
            reopenedWindow.Show();
            AgentPropertyEditorCard card = await WaitForCardAsync(reopened, live: 2);
            Assert.That(card.LiveEditors[0].Object, Is.SameAs(shape));
        }
        finally
        {
            reopenedWindow.Close();
            HeadlessTestHelpers.Settle();
        }

        // A card first shown after the clip was deleted has no object to watch; undoing the deletion still brings it back.
        scene.RemoveChild(clip);
        editor.HistoryManager.Commit("delete clip while hidden");
        var late = new AgentTabView { DataContext = model };
        var lateWindow = AgentTabViewTests.CreateDockWindow(late, ThemeVariant.Dark, 420, 900);
        try
        {
            lateWindow.Show();
            await WaitForCardAsync(late, live: 0);
            Assert.That(editor.HistoryManager.Undo(), Is.True);
            AgentPropertyEditorCard card = await WaitForCardAsync(late, live: 2);
            Assert.That(card.LiveEditors[0].Object, Is.SameAs(shape));
        }
        finally
        {
            lateWindow.Close();
            editorWindow.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Finding a target that names no element walks the whole scene, so a card that has never seen it looks again only when
    // an element comes or goes. One that names its element is looked for after every change.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_target_never_found_is_looked_for_again_by_how_costly_the_search_is(bool namesElement)
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync(
            "Late target",
            640,
            360,
            duration: MediaTime.FromSeconds(10)
        );
        await using var workspace = new AgentEditorTestWorkspace("agent-property-late");
        var (clip, shape) = AddClip(scene);
        var blur = new Blur();
        shape.FilterEffect.Value = blur;
        editor.HistoryManager.Commit("test setup");
        shape.FilterEffect.Value = null;
        editor.HistoryManager.Commit("remove the effect");

        var surface = new AgentUiSurface(
            "late",
            "Soften",
            new AgentUiPropertyEditorNode([
                new AgentUiPropertyTarget(
                    blur.Id.Value.ToString(),
                    "Sigma",
                    namesElement ? clip.Id.Value.ToString() : null
                ),
            ])
        );
        using var model = workspace.Host.CreateWorkspace(editor)!;
        await model.InitializeAsync();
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
                new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, now, "Soften it here.")
            );
            return Task.CompletedTask;
        };
        model.Prompt = "Soften the title.";
        await model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            !model.IsRunning && model.DisplayTimeline.OfType<AgentSurfaceItem>().Any()
        );

        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 420, 900);
        try
        {
            window.Show();
            await WaitForCardAsync(view, live: 0);

            Assert.That(editor.HistoryManager.Undo(), Is.True);
            HeadlessTestHelpers.Settle();
            await WaitForCardAsync(view, live: namesElement ? 1 : 0);

            var later = new Element
            {
                Start = { Value = MediaTime.FromSeconds(5) },
                Length = { Value = MediaTime.FromSeconds(1) },
                Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.belm")),
            };
            scene.Children.Add(later);
            editor.HistoryManager.Commit("add a clip");
            await WaitForCardAsync(view, live: 1);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The elements of a scene report one by one, such as when subtitles are imported.
    [AvaloniaTest]
    public async Task Adding_many_elements_at_once_looks_for_a_missing_target_once()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync(
            "Many clips",
            640,
            360,
            duration: MediaTime.FromSeconds(10)
        );
        await using var workspace = new AgentEditorTestWorkspace("agent-property-many");
        using var model = workspace.Host.CreateWorkspace(editor)!;
        await model.InitializeAsync();
        var card = new SearchCountingCard(new AgentUiPropertyTarget(Guid.NewGuid().ToString("D"), "Opacity"));
        var window = new Window
        {
            Content = new Border { DataContext = model, Child = card },
            Width = 320,
            Height = 240,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Settle();

            for (int i = 0; i < 20; i++)
            {
                scene.Children.Add(
                    new Element
                    {
                        Start = { Value = MediaTime.FromSeconds(i) },
                        Length = { Value = MediaTime.FromSeconds(1) },
                        Uri = new Uri(
                            Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.belm")
                        ),
                    }
                );
            }

            HeadlessTestHelpers.Settle();
            Assert.That(card.Searches, Is.EqualTo(1));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private sealed class SearchCountingCard(AgentUiPropertyTarget target) : AgentLiveCard
    {
        public int Searches { get; private set; }

        protected override void Build(AgentTabViewModel? owner)
        {
            Unwatch();
            if (owner?.RetryChangesFor(target) is { } changes)
            {
                RetryOn(changes, () =>
                {
                    Searches++;
                    return false;
                });
            }
        }
    }

    private static async Task<AgentPropertyEditorCard> WaitForCardAsync(AgentTabView view, int live)
    {
        AgentPropertyEditorCard? found = null;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render(1);
                found = view.GetVisualDescendants()
                    .OfType<AgentPropertyEditorCard>()
                    .SingleOrDefault(card => card.IsEffectivelyVisible);
                return found is not null
                    && found.LiveEditors.Count == live
                    && Rows(found, "agent-property-live").Count()
                        == found.LiveEditors.Select(editor => editor.Object).Distinct().Count();
            },
            message: $"The property editor card did not show {live} live rows."
        );
        HeadlessTestHelpers.Render(3);
        return found!;
    }

    private static IEnumerable<Border> Rows(AgentPropertyEditorCard card, string kind) =>
        card.GetVisualDescendants().OfType<Border>().Where(border => border.Classes.Contains(kind));

    private static string? AutomationName(Control control) => Avalonia.Automation.AutomationProperties.GetName(control);

    private static (Element Element, RectShape Shape) AddClip(Scene scene)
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
        element.AddObject(shape);
        scene.Children.Add(element);
        return (element, shape);
    }
}
