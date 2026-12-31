using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Editor;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The scene that the menu makes of the selected elements, and the card that tells of it.
[TestFixture, NonParallelizable]
public sealed class SceneCollectionTests
{
    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_selected_elements_become_a_scene_of_the_project_and_come_back()
    {
        using Shown shown = await Shown.OpenAsync();
        await shown.CaptureAsync("unselected");
        Assert.That(shown.FindMenuItem(shown.Name, Strings.CollectIntoScene), Is.Null, "One element is no scene.");
        shown.Select(shown.Line, shown.Name, shown.Job);
        await shown.CaptureAsync("before");
        Assert.That(shown.FindMenuItem(shown.Name, "シーンにまとめる"), Is.Not.Null);

        shown.Timeline.CollectSelection();
        await shown.SettleAsync();
        await shown.CaptureAsync("collected");

        Scene made = shown.Project.Items.OfType<Scene>().Single(scene => scene != shown.Scene);
        string folder = Path.GetDirectoryName(made.Uri!.LocalPath)!;
        Element placed = shown.Selected.Single();
        Assert.Multiple(() =>
        {
            Assert.That(shown.Timeline.Notice.Value!.Text, Is.EqualTo("「山田 花子」にまとめました"));
            Assert.That(shown.Timeline.Notice.Value.Actions.Select(action => action.Text), Is.EqualTo(new[] { "文字を入力にする", "元に戻す" }));
            Assert.That((made.Name.Value, Path.GetFileName(folder)), Is.EqualTo(("山田 花子", "山田 花子")));
            Assert.That(Directory.GetFiles(folder), Has.Length.EqualTo(4));
            Assert.That(File.ReadAllText(shown.Project.Uri!.LocalPath), Does.Contain(".scene").And.Contain(Uri.EscapeDataString("山田 花子")).Or.Contain("山田 花子"));
            Assert.That(shown.Editor.EditorService.SelectedTabItem.Value!.Context.Value, Is.SameAs(shown.Editor), "The timeline stays in front.");
            Assert.That(shown.FindMenuItem(placed, "シーンを展開"), Is.Not.Null);
        });

        shown.Timeline.Notice.Value!.Actions[0].Run();
        await shown.SettleAsync();
        await shown.CaptureAsync("inputs");
        Assert.That(shown.Timeline.Notice.Value!.Text, Is.EqualTo("2個の文字を入力にしました"));
        Assert.That(CoreSerializer.RestoreFromUri<Scene>(made.Uri).Inputs.Select(input => input.Name.Value), Is.EqualTo(new[] { "名前", "肩書き" }));

        shown.History.Undo();
        shown.History.Undo();
        await shown.SettleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(shown.Scene.Children, Is.SupersetOf(new[] { shown.Line, shown.Name, shown.Job }));
            Assert.That(shown.Project.Items, Is.EqualTo(new[] { shown.Scene }));
            Assert.That(Directory.Exists(folder), Is.False);
        });

        // Its tab closes with it, and nothing is saved again then.
        EditorService editors = shown.Editor.EditorService;
        shown.History.Redo();
        await shown.SettleAsync();
        Assert.That(Directory.GetFiles(folder), Has.Length.EqualTo(4));
        editors.ActivateTabItem(made);
        await shown.SettleAsync();
        Assert.That(editors.TryGetTabItem(made, out _), Is.True);
        editors.ActivateTabItem(shown.Scene);
        shown.History.Undo();
        await HeadlessTestHelpers.WaitUntilAsync(() => !editors.TryGetTabItem(made, out _));
        await shown.SettleAsync();
        // How the editor was laid out is still there.
        Assert.That(Directory.Exists(folder) ? Directory.GetFiles(folder) : [], Is.Empty);

        // Another scene shows it by now, so it stays.
        shown.History.Redo();
        var other = new Scene(960, 540, "別のシーン") { Uri = new Uri(Path.Combine(Path.GetDirectoryName(shown.Project.Uri.LocalPath)!, "other", "other.scene")) };
        other.Children.Add(PlacedScene.CreatePicture(made, other.FrameSize.Value, "", new TimeRange(default, made.Duration.Value), 0));
        using (editors.SuppressProjectItemActivation()) shown.Project.Items.Add(other);
        shown.History.Undo();
        Assert.That(shown.Project.Items, Does.Contain(made));
        Assert.That(File.Exists(made.Uri.LocalPath), Is.True);

        shown.History.Redo();
        await shown.SettleAsync();
        shown.Timeline.ExpandScene(shown.Scene.Children.Single(element => element.Objects[0] is SceneDrawable));
        await shown.SettleAsync();
        await shown.CaptureAsync("expanded");
        Assert.That(shown.Selected.Select(element => element.Name.Value), Is.EquivalentTo(new[] { "線", "名前", "肩書き" }));
        Assert.That(shown.Project.Items, Does.Contain(made));
    }

    // A video of a room with the name and the job of someone over it, and a line beside them.
    private sealed class Shown : IDisposable
    {
        private readonly DarkBorderTheme _theme = new();

        public required EditViewModel Editor { get; init; }

        public required Project Project { get; init; }

        public required Window Window { get; init; }

        public Scene Scene => Editor.Scene;

        public Element Line { get; private set; } = null!;

        public Element Name { get; private set; } = null!;

        public Element Job { get; private set; } = null!;

        public TimelineTabViewModel Timeline => Editor.FindToolTab<TimelineTabViewModel>()!;

        public HistoryManager History => Editor.HistoryManager;

        public IEnumerable<Element> Selected => Editor.GetRequiredService<IEditorSelection>().SelectedElements;

        public static async Task<Shown> OpenAsync()
        {
            (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene-collection", 960, 540, duration: MediaTime.FromSeconds(12));
            var window = new Window { Content = new EditView { DataContext = editor }, Width = 1500, Height = 900 };
            window.Show();
            HeadlessTestHelpers.Render(4);
            var shown = new Shown { Editor = editor, Project = project, Window = window };
            Add("背景", new RectShape { Width = { Value = 960 }, Height = { Value = 540 }, Fill = { Value = new SolidColorBrush(Colors.DarkSlateGray) } }, 0, 12, 0, 0, 0);
            shown.Line = Add("線", new RectShape { Width = { Value = 8 }, Height = { Value = 90 }, Fill = { Value = new SolidColorBrush(Colors.Orange) } }, 1.4, 4.6, 1, -380, 165);
            shown.Name = Add("名前", new TextBlock { Text = { Value = "山田 花子" }, Size = { Value = 46 } }, 1.4, 4.6, 2, -250, 148);
            shown.Job = Add("肩書き", new TextBlock { Text = { Value = "バリスタ" }, Size = { Value = 26 } }, 1.7, 4.3, 3, -305, 192);
            editor.HistoryManager.Commit("Setup");
            shown.Timeline.Seek(MediaTime.FromSeconds(3));
            await shown.SettleAsync();
            shown.Timeline.FitAll.Execute();
            await shown.SettleAsync();
            return shown;

            Element Add(string name, Drawable content, double start, double length, int layer, float x, float y)
            {
                content.Transform.Value = new TransformGroup { Children = { new TranslateTransform(x, y) } };
                Element element = ElementDescriptionMaterializer.CreateElement(
                    content, name, MediaTime.FromSeconds(start), MediaTime.FromSeconds(length), layer, position: null);
                element.Uri = ElementFileNaming.GetUri(scene.Uri!, element.Id.Value);
                scene.Children.Add(element);
                return element;
            }
        }

        public void Select(params Element[] elements)
        {
            Timeline.ClearSelected();
            foreach (Element element in elements) Timeline.SelectElement(Timeline.GetViewModelFor(element)!);
            HeadlessTestHelpers.Render(4);
        }

        public FAMenuFlyoutItem? FindMenuItem(Element element, string text)
        {
            Border target = Window.GetVisualDescendants().OfType<ElementView>()
                .Single(view => (view.DataContext as ElementViewModel)?.Model == element).FindControl<Border>("border")!;
            var menu = (FAMenuFlyout)target.ContextFlyout!;
            HeadlessTestHelpers.Click(target, null, MouseButton.Right, move: true, ticks: 5);
            FAMenuFlyoutItem? item = menu.Items.OfType<FAMenuFlyoutItem>().SingleOrDefault(item => item.Text == text);
            if (item is not null) HeadlessCapture.SaveIfRequested(menu.Popup.Child!, nameof(SceneCollectionTests), $"menu-{text}");
            menu.Hide();
            HeadlessTestHelpers.Render(4);
            return item;
        }

        public async Task SettleAsync()
        {
            for (int i = 0; i < 10; i++)
            {
                HeadlessTestHelpers.Render();
                await Task.Delay(10);
            }
        }

        // With the pictures of now, which wait for a while without edits.
        public async Task CaptureAsync(string name)
        {
            if (!HeadlessCapture.IsRequested) return;

            await Task.Delay(1500);
            await SettleAsync();
            HeadlessTestHelpers.Render(4);
            HeadlessCapture.SaveIfRequested(Window, nameof(SceneCollectionTests), name);
        }

        public void Dispose()
        {
            Window.Close();
            _theme.Dispose();
        }
    }
}
