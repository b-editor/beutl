using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Extensibility;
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
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync("Title card", 640, 360, duration: MediaTime.FromSeconds(10));
        await using var workspace = new Workspace();
        var (clip, shape) = AddClip(scene);
        editor.HistoryManager.Commit("test setup");

        var surface = new AgentUiSurface(
            "tune-title",
            "Fine-tune the title",
            new AgentUiPropertyEditorNode(
            [
                new AgentUiPropertyTarget(shape.Id.Value.ToString("D"), "Width", clip.Id.Value.ToString("D"), Label: "Title width"),
                // Names match the way the document spells them, whatever the case.
                new AgentUiPropertyTarget(shape.Id.Value.ToString("N"), "height", SceneId: scene.Id.Value.ToString("D")),
                new AgentUiPropertyTarget(Guid.NewGuid().ToString("D"), "Opacity", Label: "Removed glow"),
                // An object of another scene is not edited from this scene's tab.
                new AgentUiPropertyTarget(shape.Id.Value.ToString("D"), "Width", SceneId: Guid.NewGuid().ToString("D")),
                // The object is here but has no such property, so the row stays unavailable and is never retried.
                new AgentUiPropertyTarget(shape.Id.Value.ToString("D"), "NoSuchProperty", Label: "Missing property")
            ]),
            Subtitle: "Drag to adjust");
        string envelope = JsonSerializer.Serialize(new
        {
            isSuccess = true,
            value = new { uiVersion = AgentUiSurfaceLimits.CurrentSchemaVersion, surface = AgentUiSurfaceCodec.ToJsonElement(surface) }
        });

        using var model = workspace.Host.CreateWorkspace(editor)!;
        await model.InitializeAsync();
        workspace.Bridge.Script = (request, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, now, "ui", "mcp__beutl__present_ui", "beutl"));
            workspace.Bridge.Emit(new AgentToolCallCompleted(request.ThreadId, request.TurnId, now, "ui", AgentToolStatus.Completed,
                [new AgentToolOutput("text", envelope)]));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, now, "Adjust the title here."));
            return Task.CompletedTask;
        };
        model.Prompt = "Make the title a bit narrower.";
        await model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsRunning && model.DisplayTimeline.OfType<AgentSurfaceItem>().Any());

        var editorWindow = new Window { Width = 1280, Height = 800, Content = new EditView { DataContext = editor } };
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
                Assert.That(card.LiveEditors.Select(item => item.Property), Is.EqualTo(new IProperty[] { shape.Width, shape.Height }));
                Assert.That(Rows(card, "agent-property-unavailable").Select(AutomationName),
                    Is.EqualTo(new[] { "Removed glow", "Width", "Missing property" }));
                // Fitted to the narrow dock: nothing spills past the card.
                Assert.That(card.GetVisualDescendants().OfType<NumberEditor<float>>()
                    .Select(control => control.TranslatePoint(new Point(control.Bounds.Width, 0), card)!.Value.X),
                    Has.All.LessThanOrEqualTo(card.Bounds.Width + 0.5));
            });
            widthEditor = (NumberEditorViewModel<float>)card.LiveEditors[0].Editors.Single();
            NumberEditor<float>[] controls = card.GetVisualDescendants().OfType<NumberEditor<float>>().ToArray();
            Assert.That(controls.Select(control => control.DataContext), Is.EqualTo(new object[]
            {
                widthEditor, card.LiveEditors[1].Editors.Single()
            }));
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
            Button jump = Rows(card, "agent-property-live").First().GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "PropertyJumpButton");
            jump.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTestHelpers.WaitUntilAsync(() => revealed is not null);
            Assert.That(editor.GetRequiredService<IEditorSelection>().SelectedObject.Value, Is.SameAs(clip));
            Assert.That(revealed!.Value.Item.Model, Is.SameAs(shape));
            Assert.That(revealed.Value.Property, Is.SameAs(revealed.Value.Item.FindPropertyEditor(shape, "Width")).And.Not.Null);

            // Deleting the clip leaves read-only rows and disposes the editors; undoing it brings them back.
            scene.RemoveChild(clip);
            editor.HistoryManager.Commit("delete clip");
            card = await WaitForCardAsync(view, live: 0);
            Assert.Multiple(() =>
            {
                Assert.That(Rows(card, "agent-property-unavailable").Select(AutomationName),
                    Is.EqualTo(new[] { "Title width", "height", "Removed glow", "Width", "Missing property" }));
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

    private static async Task<AgentPropertyEditorCard> WaitForCardAsync(AgentTabView view, int live)
    {
        AgentPropertyEditorCard? found = null;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render(1);
            found = view.GetVisualDescendants().OfType<AgentPropertyEditorCard>().SingleOrDefault(card => card.IsEffectivelyVisible);
            return found is not null && found.LiveEditors.Count == live
                && Rows(found, "agent-property-live").Count() == live;
        }, message: $"The property editor card did not show {live} live rows.");
        HeadlessTestHelpers.Render(3);
        return found!;
    }

    private static IEnumerable<Border> Rows(AgentPropertyEditorCard card, string kind)
        => card.GetVisualDescendants().OfType<Border>().Where(border => border.Classes.Contains(kind));

    private static string? AutomationName(Control control) => Avalonia.Automation.AutomationProperties.GetName(control);

    private static (Element Element, RectShape Shape) AddClip(Scene scene)
    {
        var element = new Element
        {
            Name = { Value = "Opening title" },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(4) },
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.belm"))
        };
        var shape = new RectShape
        {
            Name = { Value = "Title plate" },
            Width = { Value = 410 },
            Height = { Value = 198 },
            Fill = { Value = new SolidColorBrush(Color.Parse("#536DF2")) }
        };
        element.AddObject(shape);
        scene.Children.Add(element);
        return (element, shape);
    }

    private sealed class Workspace : IAsyncDisposable
    {
        private readonly Beutl.Editor.Components.AgentTab.IAgentWorkspaceHost? _previous;
        private readonly AgentHostEndpoint _endpoint;
        private readonly AgentRuntimeManager _runtime;

        public Workspace()
        {
            string home = TestShell.NewWorkspace($"agent-property-card-{Guid.NewGuid():N}");
            var config = new AiAgentConfig
            {
                StdioCommand = { Value = "test-mcp" },
                CodexExecutablePath = { Value = Environment.ProcessPath! },
                DefaultRuntimeProviderId = { Value = "codex" }
            };
            _endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor, UnavailableAgentAiBackend.Instance, config, home);
            _runtime = new AgentRuntimeManager(Bridge, new AgentThreadStore(home), new AgentBinaryLocator(probeVersions: false));
            Host = new BeutlAgentWorkspaceHost(_runtime, _endpoint, config, home);
            _previous = TestShell.Editor.AgentWorkspaceHost;
            TestShell.Editor.AgentWorkspaceHost = Host;
        }

        public BeutlAgentWorkspaceHost Host { get; }

        public AgentTabTestBridge Bridge { get; } = new();

        public async ValueTask DisposeAsync()
        {
            TestShell.Editor.AgentWorkspaceHost = _previous;
            await TestReset.ResetShellAsync();
            await Host.ThreadSessions.DisposeAsync();
            await _runtime.DisposeAsync();
            await _endpoint.DisposeAsync();
        }
    }
}
