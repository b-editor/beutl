using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Composition;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using PixelSize = Beutl.Media.PixelSize;

namespace Beutl.HeadlessUITests;

// The settings of the scene, which the property tab shows while nothing is selected.
[TestFixture]
public sealed class ScenePanelTests
{
    [AvaloniaTest]
    public async Task The_property_tab_shows_the_scene_until_an_element_is_selected_and_again_after_that()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene-panel-selection");
        Element first = await AddAsync(editor, () => new RectShape(), layer: 0);
        Element second = await AddAsync(editor, () => new EllipseShape(), layer: 1);
        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        ElementPropertyTabViewModel tab = editor.FindToolTab<ElementPropertyTabViewModel>()!;
        selection.Select(null);
        ScenePanelViewModel? panel = tab.ScenePanel.Value;
        Assert.That(panel, Is.Not.Null);

        selection.Select(first);
        Assert.That(tab.ScenePanel.Value, Is.Null);
        selection.SelectedElements.Add(second);
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.MultipleElements.Value is not null);
        Assert.That(tab.ScenePanel.Value, Is.Null, "Several elements have a panel of their own.");

        selection.SelectOnly([]);
        Assert.Multiple(() =>
        {
            Assert.That(tab.ScenePanel.Value, Is.SameAs(panel), "The rows of the inputs are not made again.");
            Assert.That(tab.HasTarget.Value, Is.False, "There is no element to pin.");
        });

        selection.Select(first);
        tab.IsPinned.Value = true;
        selection.Select(null);
        Assert.That(tab.Element.Value, Is.SameAs(first), "A pinned tab keeps its element.");

        tab.IsPinned.Value = false;
        scene.Children.Remove(first);
        Assert.That(tab.ScenePanel.Value, Is.SameAs(panel), "The element that the tab showed is gone.");
    }

    [AvaloniaTest]
    public async Task A_click_beside_everything_on_the_preview_shows_the_scene()
    {
        TestGpu.RequireAnyDevice();
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene-panel-preview");
        Element element = await AddAsync(
            editor, () => new RectShape { Width = { Value = 200 }, Height = { Value = 100 } }, layer: 0);
        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        ElementPropertyTabViewModel tab = editor.FindToolTab<ElementPropertyTabViewModel>()!;
        editor.Player.IsMoveMode.Value = true;
        var preview = new PlayerView { DataContext = editor.Player };
        var window = new Window { Content = preview, Width = 900, Height = 600 };
        window.Show();
        try
        {
            Task rendered = editor.Player.AfterRendered.Take(1).ToTask();
            editor.Player.QueuePreviewRender();
            await rendered.WaitAsync(TestLimits.Hang);
            HeadlessTestHelpers.Render(2);

            Click(new Point(preview.image.Bounds.Width / 2, preview.image.Bounds.Height / 2));
            Assert.That((selection.SelectedObject.Value, tab.ScenePanel.Value), Is.EqualTo((element, (ScenePanelViewModel?)null)));

            Click(new Point(8, 8));
            Assert.Multiple(() =>
            {
                Assert.That(selection.SelectedObject.Value, Is.Null);
                Assert.That(selection.SelectedElements, Is.Empty);
                Assert.That(tab.ScenePanel.Value, Is.Not.Null);
            });
        }
        finally
        {
            window.Close();
        }

        void Click(Point onImage)
        {
            Point at = preview.image.TranslatePoint(onImage, window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Choosing_a_ratio_changes_the_size_and_a_frame_of_another_size_says_its_own_ratio()
    {
        using PanelHost host = await PanelHost.OpenAsync("scene-panel-ratio");
        ComboBox ratio = host.Find<ComboBox>("aspectBox");
        Vector2Editor<int> size = host.Find<Vector2Editor<int>>("sizeEditor");
        int before = host.History.UndoCount;

        ratio.SelectedItem = SceneFrameShape.All.Single(shape => shape.Ratio == "9:16");
        await host.WaitForAsync(() => host.Scene.FrameSize.Value == new PixelSize(1080, 1920));
        Assert.Multiple(() =>
        {
            Assert.That((size.FirstValue, size.SecondValue), Is.EqualTo((1080, 1920)));
            Assert.That(host.History.UndoCount, Is.EqualTo(before + 1));
        });

        host.History.Undo();
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That((size.FirstValue, size.SecondValue), Is.EqualTo((640, 480)));
            Assert.That(ratio.SelectedItem, Is.Null);
            Assert.That(ratio.PlaceholderText, Is.EqualTo("4:3"));
        });

        // Of the same shape as a choice, but larger, so that the choice can still be taken.
        host.Scene.FrameSize.Value = new PixelSize(3840, 2160);
        Assert.That((ratio.SelectedItem, ratio.PlaceholderText), Is.EqualTo(((object?)null, "16:9")));
    }

    [AvaloniaTest]
    public async Task What_is_typed_applies_with_Enter_and_what_the_scene_cannot_be_goes_back()
    {
        using PanelHost host = await PanelHost.OpenAsync("scene-panel-typing");
        Scene scene = host.Scene;
        MediaTimeEditor duration = host.Find<MediaTimeEditor>("durationEditor");
        Vector2Editor<int> size = host.Find<Vector2Editor<int>>("sizeEditor");
        ComboBox rate = host.Find<ComboBox>("frameRateBox");

        host.Type(TextBoxOf(duration), "00:00:07");
        await host.WaitForAsync(() => scene.Duration.Value == MediaTime.FromSeconds(7));
        host.Type(TextBoxOf(duration), "00:00:00");
        await host.WaitForAsync(() => TextBoxOf(duration).Text == "00:00:07");

        host.Type(TextBoxOf(size), "1280");
        await host.WaitForAsync(() => scene.FrameSize.Value == new PixelSize(1280, 480));
        host.Type(TextBoxOf(size), "0");
        await host.WaitForAsync(() => size.FirstValue == 1280);

        host.Type(TextBoxOf(rate), "29.97");
        await host.WaitForAsync(() => scene.FrameRate.Value == new Rational(30000, 1001));
        Assert.That(rate.Text, Is.EqualTo("29.97"));
        host.Type(TextBoxOf(rate), "fast");
        await host.WaitForAsync(() => rate.Text == "29.97");

        Assert.Multiple(() =>
        {
            Assert.That(scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
            Assert.That(scene.FrameSize.Value, Is.EqualTo(new PixelSize(1280, 480)));
            Assert.That(scene.FrameRate.Value, Is.EqualTo(new Rational(30000, 1001)));
        });
    }

    // As with a unit behind it. The scene and the field have the same value after that, and the volume, which was heard on the
    // way, is one step to undo.
    [AvaloniaTest]
    public async Task A_number_counts_although_its_text_goes_on_with_something_else()
    {
        using PanelHost host = await PanelHost.OpenAsync("scene-panel-number-and-more");
        Scene scene = host.Scene;
        NumberSliderEditor<float> volume = host.Find<NumberSliderEditor<float>>("masterVolumeEditor");
        Vector2Editor<int> size = host.Find<Vector2Editor<int>>("sizeEditor");
        MediaTimeEditor duration = host.Find<MediaTimeEditor>("durationEditor");
        int before = host.History.UndoCount;

        host.Type(TextBoxOf(volume), "50x");
        Assert.Multiple(() =>
        {
            Assert.That((scene.MasterVolume.Value, volume.Value), Is.EqualTo((50f, 50f)));
            Assert.That(TextBoxOf(volume).Text, Is.EqualTo("50x"), "It stays to be corrected, as in the fields of an element.");
            Assert.That(host.History.UndoCount, Is.EqualTo(before + 1));
        });
        host.History.Undo();
        Assert.That((scene.MasterVolume.Value, volume.Value), Is.EqualTo((100f, 100f)));

        host.Type(TextBoxOf(size), "1280x");
        await host.WaitForAsync(() => scene.FrameSize.Value == new PixelSize(1280, 480));
        Assert.That(size.FirstValue, Is.EqualTo(1280));

        // A time is read as a whole, so this one is none.
        MediaTime length = scene.Duration.Value;
        host.Type(TextBoxOf(duration), "0:07x");
        await host.WaitForAsync(() => TextBoxOf(duration).Text == length.ToTimeSpan().ToString());
        Assert.That((scene.Duration.Value, duration.Value), Is.EqualTo((length, length)));
    }

    [AvaloniaTest]
    public async Task The_channel_layout_applies_undoes_and_redoes_with_the_preview_composer()
    {
        using PanelHost host = await PanelHost.OpenAsync("scene-panel-channels");
        ComboBox channels = host.Find<ComboBox>("channelsBox");
        SceneComposer previous = host.Editor.Composer.Value;
        int before = host.History.UndoCount;

        channels.SelectedIndex = (int)SpeakerLayout.Surround51;
        await WaitForLayout(6);
        Assert.Multiple(() =>
        {
            Assert.That(host.Scene.ChannelLayout.Value, Is.EqualTo(SpeakerLayout.Surround51));
            Assert.That(previous.IsDisposed, Is.True);
            Assert.That(host.History.UndoCount, Is.EqualTo(before + 1));
        });

        host.History.Undo();
        await WaitForLayout(2);
        Assert.That(channels.SelectedIndex, Is.EqualTo((int)SpeakerLayout.Stereo));
        host.History.Redo();
        await WaitForLayout(6);

        Task WaitForLayout(int count) => host.WaitForAsync(() => host.Editor.Composer.Value.ChannelLayout.ChannelCount == count);
    }

    [AvaloniaTest]
    public async Task The_rates_apply_and_undo_with_the_player_and_the_composer()
    {
        using PanelHost host = await PanelHost.OpenAsync("scene-panel-rates");
        await host.Panel.SetFrameRateAsync("29.97");
        await host.Panel.SetSampleRateAsync(48000);
        await host.WaitForAsync(() => host.Editor.Composer.Value.SampleRate == 48000);
        Assert.That(host.Editor.Player.FrameRate.Value, Is.EqualTo(new Rational(30000, 1001)));

        host.History.Undo();
        host.History.Undo();
        await host.WaitForAsync(() => host.Editor.Composer.Value.SampleRate == 44100);
        Assert.That(host.Editor.Player.FrameRate.Value, Is.EqualTo(new Rational(30)));
    }

    [AvaloniaTest]
    public async Task A_frame_size_change_stops_playback_before_the_composer_is_replaced()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("frame-size-composer");
        SceneComposer previous = editor.Composer.Value;
        bool? playingAtSwap = null;
        using var subscription = editor.Composer.Skip(1).Subscribe(_ => playingAtSwap = editor.Player.IsPlaying.Value);
        editor.Player.IsPlaying.Value = true;

        scene.FrameSize.Value = new PixelSize(640, 360);
        await HeadlessTestHelpers.WaitUntilAsync(() => !ReferenceEquals(editor.Composer.Value, previous));

        Assert.That(playingAtSwap, Is.False, "Playback must stop before the composer is replaced.");
        Assert.That(previous.IsDisposed, Is.True);
    }

    // The player reads the volume with each buffer, so a drag is heard at once. It is one step to undo.
    [AvaloniaTest]
    public async Task Every_number_takes_a_drag_anywhere_in_its_field_and_the_volume_changes_on_the_way()
    {
        using PointerLockScope pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        using PanelHost host = await PanelHost.OpenAsync("scene-panel-drag");
        (int Layers, int SampleRate, float Volume) before = Values();
        int steps = host.History.UndoCount;
        float onTheWay = 0;
        foreach (string name in new[] { "layersEditor", "sampleRateEditor", "masterVolumeEditor" })
        {
            PropertyEditor editor = host.Find<PropertyEditor>(name);
            editor.BringIntoView();
            HeadlessTestHelpers.Render();
            ValueSliderField field = editor.GetVisualDescendants().OfType<ValueSliderField>().Single();
            Assert.That(field.ShowsValue, Is.False, $"{name} has no range to show.");
            Point press = HeadlessTestHelpers.Center(field, host.Window);
            host.Window.MouseMove(press);
            host.Window.MouseDown(press, MouseButton.Left);
            host.Window.MouseMove(press + new Point(4, 0), RawInputModifiers.LeftMouseButton);
            host.Window.MouseMove(press + new Point(14, 0), RawInputModifiers.LeftMouseButton);
            onTheWay = host.Scene.MasterVolume.Value;
            host.Window.MouseUp(press + new Point(14, 0), MouseButton.Left);
            HeadlessTestHelpers.Settle();
            // The sample rate is set a moment after the drag, and has to be the step before that of the volume.
            if (name == "sampleRateEditor")
                await host.WaitForAsync(() => host.Scene.SampleRate.Value > before.SampleRate);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Values().Layers, Is.GreaterThan(before.Layers));
            Assert.That(Values().Volume, Is.GreaterThan(before.Volume));
            Assert.That(onTheWay, Is.EqualTo(Values().Volume));
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 2), "One step each for the sample rate and the volume.");
        });

        host.History.Undo();
        Assert.That(host.Scene.MasterVolume.Value, Is.EqualTo(before.Volume));

        (int Layers, int SampleRate, float Volume) Values()
            => (host.Panel.LayerCount.Value, host.Scene.SampleRate.Value, host.Scene.MasterVolume.Value);
    }

    [AvaloniaTest]
    public async Task The_duration_can_be_fitted_to_the_last_element_while_it_differs()
    {
        using PanelHost host = await PanelHost.OpenAsync("scene-panel-fit", duration: MediaTime.FromSeconds(30));
        Assert.That(host.Panel.CanFitDuration.Value, Is.False, "There is nothing to fit it to.");
        Element element = await AddAsync(host.Editor, () => new RectShape(), layer: 0, start: 2, length: 5);
        host.Scene.Start.Value = MediaTime.FromSeconds(1);
        await host.WaitForAsync(() => host.Panel.CanFitDuration.Value);

        await RevealHostTests.UntilSettled(host.Window);
        HeadlessTestHelpers.Click(host.Find<Button>("fitDurationButton"));
        await host.WaitForAsync(() => host.Scene.Duration.Value == MediaTime.FromSeconds(6));
        Assert.That(host.Panel.CanFitDuration.Value, Is.False);

        element.Length.Value = MediaTime.FromSeconds(8);
        host.History.Commit("test");
        await host.WaitForAsync(() => host.Panel.CanFitDuration.Value);
    }

    [AvaloniaTest]
    public async Task A_new_scene_starts_with_what_it_needs_first_and_a_new_text_is_selected()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene-panel-first-steps");
        ElementPropertyTabViewModel tab = editor.FindToolTab<ElementPropertyTabViewModel>()!;
        var view = new ElementPropertyTabView { DataContext = tab };
        var window = new Window { Content = view, Width = 375, Height = 900 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            Button addText = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "addTextButton");
            HeadlessTestHelpers.Click(addText);
            await HeadlessTestHelpers.WaitUntilAsync(() => tab.Element.Value is not null);

            Element added = scene.Children.Single();
            Assert.Multiple(() =>
            {
                Assert.That(added.Objects.Single(), Is.InstanceOf<Beutl.Graphics.Shapes.TextBlock>());
                Assert.That(tab.Element.Value, Is.SameAs(added));
                Assert.That(tab.ScenePanel.Value, Is.Null);
            });

            editor.GetRequiredService<IEditorSelection>().Select(null);
            HeadlessTestHelpers.Render(3);
            Assert.That(view.GetVisualDescendants().OfType<Control>().Single(control => control.Name == "firstSteps").IsVisible, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    // The inputs lie below the settings, so a person who comes back to them finds them there. A text that is no time is gone
    // by then.
    [AvaloniaTest]
    public async Task The_panel_comes_back_scrolled_as_it_was_and_without_what_was_not_a_value()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene-panel-scroll");
        Element element = await AddAsync(editor, () => new RectShape(), layer: 0);
        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        selection.Select(null);
        var view = new ElementPropertyTabView { DataContext = editor.FindToolTab<ElementPropertyTabViewModel>() };
        var window = new Window { Content = view, Width = 375, Height = 260 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            MediaTimeEditor duration = Panel().FindControl<MediaTimeEditor>("durationEditor")!;
            TextBoxOf(duration).Focus();
            TextBoxOf(duration).SelectAll();
            window.KeyTextInput("long");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.That(TextBoxOf(duration).Text, Is.EqualTo("long"), "It stays to be corrected, as in the fields of an element.");
            Panel().FindControl<ScrollViewer>("scrollViewer")!.Offset = new Vector(0, 120);
            HeadlessTestHelpers.Render(3);

            selection.Select(element);
            HeadlessTestHelpers.Render(3);
            Assert.That(view.GetVisualDescendants().OfType<ScenePanelView>(), Is.Empty);
            selection.Select(null);
            HeadlessTestHelpers.Render(1);

            Assert.Multiple(() =>
            {
                Assert.That(Panel().FindControl<ScrollViewer>("scrollViewer")!.Offset.Y, Is.EqualTo(120));
                Assert.That(TextBoxOf(Panel().FindControl<MediaTimeEditor>("durationEditor")!).Text,
                    Is.EqualTo(scene.Duration.Value.ToTimeSpan().ToString()));
            });
        }
        finally
        {
            window.Close();
        }

        ScenePanelView Panel() => view.GetVisualDescendants().OfType<ScenePanelView>().Single();
    }

    [AvaloniaTest]
    public async Task The_time_line_moves_the_playhead_within_the_scene()
    {
        using PanelHost host = await PanelHost.OpenAsync("scene-panel-seek", duration: MediaTime.FromSeconds(10));
        IEditorClock clock = host.Editor.GetRequiredService<IEditorClock>();
        host.Scene.Start.Value = MediaTime.FromSeconds(2);

        host.Panel.Seek(MediaTime.FromSeconds(4));
        Assert.Multiple(() =>
        {
            Assert.That(clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
            Assert.That(host.Panel.Position.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
        });

        host.Panel.Seek(MediaTime.FromSeconds(10));
        Assert.That(clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(12) - MediaTime.FromFrames(1, new Rational(30))),
            "The end is no part of the scene.");
    }

    private static async Task<Element> AddAsync(
        EditViewModel editor, Func<Beutl.Engine.EngineObject> create, int layer, double start = 0, double length = 5)
        => (await TestShell.AddElementAsync(editor, create, MediaTime.FromSeconds(start), MediaTime.FromSeconds(length), layer)).Elements.Single();

    private static TextBox TextBoxOf(Control editor) => editor.GetVisualDescendants().OfType<TextBox>().First();

    // The panel in a window of its own, for a scene of 640 x 480.
    private sealed class PanelHost : IDisposable
    {
        private readonly ScenePanelView _view;

        private PanelHost(Scene scene, EditViewModel editor)
        {
            Scene = scene;
            Editor = editor;
            Panel = new ScenePanelViewModel(editor, scene, Observable.Return(true));
            _view = new ScenePanelView { DataContext = Panel };
            Window = new Window { Content = _view, Width = 420, Height = 900 };
            ControlConfiguration.SetConfiguration(Window, TestShell.Configuration);
            Window.Show();
            HeadlessTestHelpers.Render(3);
        }

        public Scene Scene { get; }
        public EditViewModel Editor { get; }
        public ScenePanelViewModel Panel { get; }
        public Window Window { get; }
        public Beutl.Editor.HistoryManager History => Editor.HistoryManager;

        public static async Task<PanelHost> OpenAsync(string name, MediaTime? duration = null)
        {
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(name, duration: duration ?? MediaTime.FromSeconds(6));
            return new PanelHost(scene, editor);
        }

        public T Find<T>(string name) where T : Control => _view.FindControl<T>(name)!;

        // One character after the other, as a person does.
        public void Type(TextBox box, string text)
        {
            box.Focus();
            box.SelectAll();
            foreach (char character in text)
                Window.KeyTextInput(character.ToString());
            Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            HeadlessTestHelpers.Settle();
        }

        public Task WaitForAsync(Func<bool> condition)
            => HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return condition();
            });

        public void Dispose()
        {
            Window.Close();
            Panel.Dispose();
        }
    }
}
