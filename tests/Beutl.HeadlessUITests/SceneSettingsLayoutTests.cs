using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;
using Beutl.Editor.Components.SceneSettingsTab.Views;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class SceneSettingsLayoutTests
{
    [AvaloniaTest]
    public async Task Scene_layout_apply_undo_and_redo_rebuild_the_preview_composer()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("layout-settings");
        using var model = new SceneSettingsTabViewModel(editor);
        int before = editor.HistoryManager.UndoCount;
        var previous = editor.Composer.Value;
        model.ChannelLayout.Value = SpeakerLayout.Surround51;
        Assert.That(scene.ChannelLayout.Value, Is.EqualTo(SpeakerLayout.Stereo));
        await model.Apply.ExecuteAsync();
        HeadlessTestHelpers.Settle();
        Assert.That(scene.ChannelLayout.Value, Is.EqualTo(SpeakerLayout.Surround51));
        await WaitForLayout(6);
        Assert.That(previous.IsDisposed, Is.True);
        Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(scene.ChannelLayout.Value, Is.EqualTo(SpeakerLayout.Stereo));
        Assert.That(model.ChannelLayout.Value, Is.EqualTo(SpeakerLayout.Stereo));
        await WaitForLayout(2);
        editor.HistoryManager.Redo();
        HeadlessTestHelpers.Settle();
        await WaitForLayout(6);
        async Task WaitForLayout(int channels)
        {
            for (int attempt = 0; attempt < 200 && editor.Composer.Value.ChannelLayout.ChannelCount != channels; attempt++)
                await Task.Delay(10);
            Assert.That(editor.Composer.Value.ChannelLayout.ChannelCount, Is.EqualTo(channels));
        }
        model.ChannelLayout.Value = SpeakerLayout.Mono;
        model.Revert.Execute();
        Assert.That(model.ChannelLayout.Value, Is.EqualTo(SpeakerLayout.Surround51));
    }

    [AvaloniaTest]
    public async Task A_frame_size_change_stops_playback_before_the_composer_is_replaced()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("frame-size-composer");
        SceneComposer previous = editor.Composer.Value;
        bool? playingAtSwap = null;
        using var subscription = editor.Composer.Skip(1).Subscribe(_ => playingAtSwap = editor.Player.IsPlaying.Value);
        editor.Player.IsPlaying.Value = true;

        scene.FrameSize.Value = new Beutl.Media.PixelSize(640, 360);
        await HeadlessTestHelpers.WaitUntilAsync(() => !ReferenceEquals(editor.Composer.Value, previous));

        Assert.That(playingAtSwap, Is.False, "Playback must stop before the composer is replaced.");
        Assert.That(previous.IsDisposed, Is.True);
    }

    [AvaloniaTest]
    public async Task Scene_rates_apply_undo_and_redo_update_player_and_composer()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("rate-settings");
        using var model = new SceneSettingsTabViewModel(editor);
        model.FrameRateInput.Value = "29.97";
        model.SampleRate.Value = 48000;
        await model.Apply.ExecuteAsync();
        HeadlessTestHelpers.Settle();

        for (int attempt = 0; attempt < 200 && editor.Composer.Value.SampleRate != 48000; attempt++)
            await Task.Delay(10);

        Assert.Multiple(() =>
        {
            Assert.That(scene.FrameRate.Value, Is.EqualTo(new Rational(30000, 1001)));
            Assert.That(editor.Player.FrameRate.Value, Is.EqualTo(new Rational(30000, 1001)));
            Assert.That(scene.SampleRate.Value, Is.EqualTo(48000));
            Assert.That(editor.Composer.Value.SampleRate, Is.EqualTo(48000));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        for (int attempt = 0; attempt < 200 && editor.Composer.Value.SampleRate != 44100; attempt++)
            await Task.Delay(10);

        Assert.Multiple(() =>
        {
            Assert.That(scene.FrameRate.Value, Is.EqualTo(new Rational(30)));
            Assert.That(editor.Player.FrameRate.Value, Is.EqualTo(new Rational(30)));
            Assert.That(scene.SampleRate.Value, Is.EqualTo(44100));
            Assert.That(editor.Composer.Value.SampleRate, Is.EqualTo(44100));
        });
    }

    [AvaloniaTest]
    public async Task The_master_volume_is_edited_like_the_other_settings_and_can_be_undone()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene-settings-volume");
        using var model = new SceneSettingsTabViewModel(editor);
        var view = new SceneSettingsTabView { DataContext = model };
        var window = new Window { Content = view, Width = 420, Height = 480 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            NumberEditor<float> volume = view.FindControl<NumberEditor<float>>("masterVolumeEditor")!;
            Assert.That(volume.Value, Is.EqualTo(100f));

            volume.Value = 40f;
            HeadlessTestHelpers.Render();
            Capture(window, "master-volume");
            await model.Apply.ExecuteAsync();

            Assert.That(scene.MasterVolume.Value, Is.EqualTo(40f));
            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(scene.MasterVolume.Value, Is.EqualTo(100f));
                Assert.That(volume.Value, Is.EqualTo(100f));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Every_number_takes_a_drag_anywhere_in_its_field_as_in_the_property_panel()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene-settings-drag");
        using PointerLockScope pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        using var model = new SceneSettingsTabViewModel(editor);
        var view = new SceneSettingsTabView { DataContext = model };
        var window = new Window { Content = view, Width = 420, Height = 480 };
        ControlConfiguration.SetConfiguration(window, TestShell.Configuration);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            (int Layers, int SampleRate, float Volume) before = (model.LayerCount.Value, model.SampleRate.Value, model.MasterVolume.Value);
            foreach (string name in new[] { "countEditor", "sampleRateEditor", "masterVolumeEditor" })
            {
                ValueSliderField field = view.FindControl<PropertyEditor>(name)!.GetVisualDescendants().OfType<ValueSliderField>().Single();
                Assert.That(field.ShowsValue, Is.False, $"{name} has no range to show.");
                Point press = HeadlessTestHelpers.Center(field, window);
                window.MouseMove(press);
                window.MouseDown(press, MouseButton.Left);
                window.MouseMove(press + new Point(4, 0), RawInputModifiers.LeftMouseButton);
                window.MouseMove(press + new Point(14, 0), RawInputModifiers.LeftMouseButton);
                window.MouseUp(press + new Point(14, 0), MouseButton.Left);
                HeadlessTestHelpers.Render();
            }

            Assert.Multiple(() =>
            {
                Assert.That(model.LayerCount.Value, Is.GreaterThan(before.Layers));
                Assert.That(model.SampleRate.Value, Is.GreaterThan(before.SampleRate));
                Assert.That(model.MasterVolume.Value, Is.GreaterThan(before.Volume));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(320, 160, false)]
    [TestCase(320, 160, true)]
    [TestCase(640, 640, false)]
    [TestCase(640, 640, true)]
    public async Task Inputs_and_actions_remain_reachable_in_short_docks(int width, int height, bool light)
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("scene-settings");
        var options = (ITimelineOptionsProvider)editor.GetService(typeof(ITimelineOptionsProvider))!;
        using var model = new SceneSettingsTabViewModel(editor);
        var view = new SceneSettingsTabView { DataContext = model };
        var window = new Window
        {
            Content = view,
            Width = width,
            Height = height,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            ScrollViewer scroll = view.FindControl<ScrollViewer>("SettingsScrollViewer")!;
            Button apply = view.FindControl<Button>("ApplyButton")!;
            Button revert = view.FindControl<Button>("RevertButton")!;
            TextBox start = view.FindControl<TextBox>("StartInputTextBox")!;
            TextBox duration = view.FindControl<TextBox>("DurationInputTextBox")!;
            NumberEditor<int> layers = view.FindControl<NumberEditor<int>>("countEditor")!;
            Capture(window, $"initial-{width}x{height}-{light}");

            if (height == 160)
            {
                Assert.That(scroll.Extent.Height, Is.GreaterThan(scroll.Viewport.Height));
                // The inputs of the scene lie below the actions, so the wheel stops where the actions show.
                for (int notch = 0; notch < 40 && !IsInViewport(apply, scroll); notch++)
                {
                    window.MouseWheel(new Point(2, height / 2d), new Vector(0, -1));
                    HeadlessTestHelpers.Render();
                }
                Assert.That(scroll.Offset.Y, Is.GreaterThan(0));
            }
            AssertInViewport(apply, scroll);
            AssertInViewport(revert, scroll);
            Capture(window, $"actions-{width}x{height}-{light}");

            // Keyboard focus brings a field back into view from the bottom of the form.
            start.Focus(NavigationMethod.Tab);
            HeadlessTestHelpers.Render();
            AssertInViewport(start, scroll);
            start.Text = "invalid";
            HeadlessTestHelpers.Render();
            Assert.That(apply.IsEffectivelyEnabled, Is.False);

            MediaTime originalStart = scene.Start.Value;
            start.Text = "00:00:02";
            duration.Text = "00:00:12";
            layers.Value = 60;
            HeadlessTestHelpers.Render();
            Assert.That(scene.Start.Value, Is.EqualTo(originalStart), "Edits remain drafts until Apply is clicked.");
            Assert.That(apply.IsEffectivelyEnabled, Is.True);
            FocusAndClick(apply);
            for (int attempt = 0; attempt < 500 && options.Options.Value.MaxLayerCount != 60; attempt++)
            {
                await Task.Delay(10);
                HeadlessTestHelpers.Settle();
            }
            Assert.Multiple(() =>
            {
                Assert.That(scene.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
                Assert.That(scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(12)));
                Assert.That(options.Options.Value.MaxLayerCount, Is.EqualTo(60));
            });

            start.Text = "00:00:03";
            duration.Text = "00:00:15";
            layers.Value = 70;
            FocusAndClick(revert);
            Assert.Multiple(() =>
            {
                Assert.That(start.Text, Is.EqualTo("00:00:02"));
                Assert.That(duration.Text, Is.EqualTo("00:00:12"));
                Assert.That(layers.Value, Is.EqualTo(60));
            });

            void FocusAndClick(Button button)
            {
                button.Focus(NavigationMethod.Tab);
                HeadlessTestHelpers.Render();
                AssertInViewport(button, scroll);
                Point point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                HeadlessTestHelpers.Render();
            }
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Long_action_labels_wrap_without_horizontal_clipping(bool light)
    {
        using var command = new ReactiveCommand();
        var view = new SceneSettingsTabView();
        var window = new Window
        {
            Content = view,
            Width = 220,
            Height = 160,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark
        };
        try
        {
            Button apply = view.FindControl<Button>("ApplyButton")!;
            Button revert = view.FindControl<Button>("RevertButton")!;
            apply.Command = command;
            revert.Command = command;
            ((TextBlock)apply.Content!).Text = "Apply scene settings";
            ((TextBlock)revert.Content!).Text = "Discard all pending changes to the scene settings";
            window.Show();
            HeadlessTestHelpers.Render();
            ScrollViewer scroll = view.FindControl<ScrollViewer>("SettingsScrollViewer")!;
            Assert.That(revert.Bounds.Top, Is.GreaterThanOrEqualTo(apply.Bounds.Bottom));
            Assert.That(revert.Bounds.Height, Is.GreaterThan(apply.Bounds.Height));
            foreach (Button button in new[] { apply, revert })
            {
                button.Focus(NavigationMethod.Tab);
                HeadlessTestHelpers.Render();
                AssertInViewport(button, scroll);
                TextBlock label = (TextBlock)button.Content!;
                Assert.That(label.Bounds.Width, Is.LessThanOrEqualTo(button.Bounds.Width));
            }
            Capture(window, $"long-labels-220x160-{light}");
        }
        finally
        {
            window.Close();
        }
    }

    private static bool IsInViewport(Control control, ScrollViewer scroll)
        => control.TranslatePoint(default, scroll) is { Y: >= 0 } topLeft
           && topLeft.Y + control.Bounds.Height <= scroll.Viewport.Height;

    private static void AssertInViewport(Control control, ScrollViewer scroll)
    {
        Point topLeft = control.TranslatePoint(default, scroll)!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(topLeft.X, Is.GreaterThanOrEqualTo(0));
            Assert.That(topLeft.Y, Is.GreaterThanOrEqualTo(0));
            Assert.That(topLeft.X + control.Bounds.Width, Is.LessThanOrEqualTo(scroll.Viewport.Width + 0.001));
            Assert.That(topLeft.Y + control.Bounds.Height, Is.LessThanOrEqualTo(scroll.Viewport.Height + 0.001));
        });
    }

    private static void Capture(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("BEUTL_SCENE_SETTINGS_CAPTURE") is not { Length: > 0 } directory) return;
        Directory.CreateDirectory(directory);
        using var image = window.CaptureRenderedFrame();
        image?.Save(Path.Combine(directory, $"{name}.png"), PngBitmapEncoderOptions.Default);
    }
}
