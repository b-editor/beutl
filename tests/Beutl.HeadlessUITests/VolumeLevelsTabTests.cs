using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Components.VolumeLevelsTab.ViewModels;
using Beutl.Editor.Components.VolumeLevelsTab.Views;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// Bringing the voices of several elements to one loudness, from the menu of an element and from the list.
[TestFixture, NonParallelizable]
public sealed class VolumeLevelsTabTests
{
    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_menu_levels_at_once_and_says_what_has_changed()
    {
        using Shown shown = await Shown.OpenAsync();
        shown.Select(shown.A1, shown.B1, shown.A2, shown.B2);
        shown.OpenMenu(shown.A1);

        shown.Timeline.LevelVolume(shown.A1, toAverage: false);
        TimelineNotice running = shown.Timeline.Notice.Value!;
        Assert.That((running.Text, running.CanClose, running.Actions.Single().Text), Is.EqualTo(("音量を測定中 0%", false, "キャンセル")));
        await shown.SettleAsync();
        await shown.CaptureAsync("leveled");

        Assert.Multiple(() =>
        {
            Assert.That(shown.Timeline.Notice.Value?.Text, Is.EqualTo("音量を揃えました"));
            Assert.That((Gain(shown.A1), Gain(shown.A2)), Is.EqualTo((100f, 100f)));
            Assert.That(Gain(shown.B1), Is.EqualTo(Gain(shown.B2)).And.GreaterThan(250));
            Assert.That(shown.Label(shown.B1), Is.EqualTo(shown.Label(shown.B2)).And.Match(@"^\+\d+\.\d dB$"));
            Assert.That(shown.Label(shown.A1), Is.Null);
            Assert.That(shown.Timeline.ShowsSelectionBar.Value, Is.False, "the card has its place");
        });

        TimelineNoticeAction undo = shown.Timeline.Notice.Value!.Actions[0];
        Assert.That(undo.Text, Is.EqualTo("元に戻す"));
        undo.Run();
        await shown.SettleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Gain(shown.B1), Is.EqualTo(100));
            Assert.That(shown.Timeline.Notice.Value, Is.Null);
            Assert.That(shown.Label(shown.B1), Is.Null);
            Assert.That(shown.Timeline.ShowsSelectionBar.Value, Is.True);
        });
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_notice_goes_with_the_next_edit_and_an_even_volume_is_no_edit()
    {
        using Shown shown = await Shown.OpenAsync();
        shown.Select(shown.A1, shown.A2);
        int steps = shown.History.UndoCount;

        shown.Timeline.LevelVolume(shown.A1, toAverage: true);
        await shown.SettleAsync();
        Assert.That((shown.Timeline.Notice.Value?.Text, shown.History.UndoCount), Is.EqualTo(("音量は揃っています", steps)));

        shown.A1.Start.Value = MediaTime.FromSeconds(0.5);
        shown.History.Commit("Move");
        Assert.That(shown.Timeline.Notice.Value, Is.Null);
    }

    [AvaloniaTest, SetCulture("ja-JP"), SetUICulture("ja-JP")]
    public async Task The_list_shows_each_recording_and_applies_what_is_chosen()
    {
        using Shown shown = await Shown.OpenAsync();
        shown.Select(shown.A1, shown.B1, shown.A2, shown.B2);
        shown.Timeline.OpenVolumeLevels(shown.A1, toValue: true);
        VolumeLevelsTabViewModel list = shown.List;
        await shown.SettleAsync();
        shown.Capture("list");

        Assert.Multiple(() =>
        {
            Assert.That(list.Rows.Value.Select(row => (row.Name.Value, row.Detail.Value)), Is.EqualTo(new[] { ("話者A", "2個の要素"), ("話者B", "2個の要素") }));
            Assert.That(list.CanApply.Value, Is.True);
            Assert.That(shown.View<NumberSliderEditor<float>>().Single().IsEffectivelyVisible, Is.True);
        });

        // To the element that was clicked, whose name is on the switch.
        TabStripItem[] words = [.. shown.View<TabStripItem>()];
        Assert.That(words.Select(word => word.Content), Is.EqualTo(new[] { "話者A 1", "平均", "数値" }));
        words[0].IsSelected = true;
        Assert.That(list.Rows.Value.Select(row => row.IsChanged.Value), Is.EqualTo(new[] { false, true }));

        // One that is left out keeps its volume.
        CheckBox second = shown.View<CheckBox>().ElementAt(1);
        second.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.That((list.Rows.Value[1].Change.Value, list.CanApply.Value), Is.EqualTo(("—", false)));
        second.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        list.TargetLufs.Value = -8;
        words[2].IsSelected = true;
        Assert.That(list.AddsLimiter.Value, Is.True);
        shown.Capture("list-limiter");
        shown.View<Button>().Single(button => button.Name == "applyButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await shown.SettleAsync();
        await shown.CaptureAsync("list-applied");
        Assert.Multiple(() =>
        {
            Assert.That(list.Status.Value, Does.Match(@"^音量を揃えました（リミッターを\d個に追加）$"));
            Assert.That(((AudioEffectGroup)((Sound)shown.B1.Objects[0]).Effect.Value!).Children, Has.Some.TypeOf<LimiterEffect>());
            // What came of it was measured again. The limiter takes some of it.
            Assert.That(list.Rows.Value.Select(row => double.Parse(row.Loudness.Value)), Is.All.EqualTo(-8).Within(1.5));
        });

        // After a cancel one can still go on.
        ((Sound)shown.A1.Objects[0]).Gain.Value *= 2;
        list.Apply();
        list.Stop();
        await list.Running.WaitAsync(TestLimits.Hang);
        Assert.That((list.IsRunning.Value, list.CanApply.Value), Is.EqualTo((false, true)));

        // A cut that gets the other file goes to its row, and a single one says where it is now.
        ((SourceSound)shown.A2.Objects[0]).Source.Value = SoundSource.Open(((SourceSound)shown.B1.Objects[0]).Source.Value!.Uri.LocalPath);
        Assert.That(list.Rows.Value.Select(row => row.Group.Elements.Count), Is.EqualTo(new[] { 1, 3 }));
        shown.A1.Start.Value = MediaTime.FromSeconds(3725);
        await shown.SettleAsync();
        Assert.That(list.Rows.Value[0].Detail.Value, Is.EqualTo("1:02:05"));
    }

    [AvaloniaTest]
    public async Task Nothing_changes_once_the_timeline_is_closed()
    {
        using Shown shown = await Shown.OpenAsync();
        TimelineTabViewModel timeline = shown.Timeline;
        shown.Select(shown.A1, shown.B1);
        timeline.LevelVolume(shown.A1, toAverage: false);

        shown.Editor.CloseToolTab(timeline);
        await timeline.Leveling.WaitAsync(TestLimits.Hang);

        Assert.That(Gain(shown.B1), Is.EqualTo(100));
    }

    private static float Gain(Element element) => ((Sound)element.Objects[0]).Gain.Value;

    // Two recordings of voices with two cuts each. The second one is quiet.
    private sealed class Shown : IDisposable
    {
        private readonly DarkBorderTheme _theme = new();

        public required EditViewModel Editor { get; init; }

        public required Window Window { get; init; }

        public Element A1 { get; private set; } = null!;

        public Element B1 { get; private set; } = null!;

        public Element A2 { get; private set; } = null!;

        public Element B2 { get; private set; } = null!;

        public TimelineTabViewModel Timeline => Editor.FindToolTab<TimelineTabViewModel>()!;

        public VolumeLevelsTabViewModel List => Editor.FindToolTab<VolumeLevelsTabViewModel>()!;

        public HistoryManager History => Editor.HistoryManager;

        public static async Task<Shown> OpenAsync()
        {
            TestShell.EnsureDecoder<WaveDecoderInfo>();
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("volume-levels", duration: MediaTime.FromSeconds(16));
            string directory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
            WriteVoice(Path.Combine(directory, "話者A.wav"), 0.35);
            WriteVoice(Path.Combine(directory, "話者B.wav"), 0.1);
            var window = new Window { Content = new EditView { DataContext = editor }, Width = 1500, Height = 900 };
            window.Show();
            HeadlessTestHelpers.Render(4);
            var shown = new Shown { Editor = editor, Window = window };
            shown.A1 = Add("話者A 1", "話者A.wav", 0, 1, 0);
            shown.B1 = Add("話者B 1", "話者B.wav", 4, 2, 0);
            shown.A2 = Add("話者A 2", "話者A.wav", 8, 1, 4);
            shown.B2 = Add("話者B 2", "話者B.wav", 12, 2, 4);
            editor.HistoryManager.Commit("Setup");
            await shown.SettleAsync();
            shown.Timeline.FitAll.Execute();
            await shown.SettleAsync();
            return shown;

            Element Add(string name, string file, double start, int layer, double offset)
            {
                var sound = new SourceSound
                {
                    Source = { Value = SoundSource.Open(Path.Combine(directory, file)) },
                    OffsetPosition = { Value = MediaTime.FromSeconds(offset) },
                };
                Element element = ElementDescriptionMaterializer.CreateElement(
                    sound, name, MediaTime.FromSeconds(start), MediaTime.FromSeconds(3.8), layer, position: null);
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

        public string? Label(Element element)
        {
            var label = (Border)FindView(element).GetVisualDescendants().Single(visual => visual.Name == "noticeLabel");
            return label.IsEffectivelyVisible ? ((Avalonia.Controls.TextBlock)label.Child!).Text : null;
        }

        public void OpenMenu(Element element)
        {
            Border target = FindView(element).FindControl<Border>("border")!;
            var menu = (FAMenuFlyout)target.ContextFlyout!;
            HeadlessTestHelpers.Click(target, null, MouseButton.Right, move: true, ticks: 5);
            FAMenuFlyoutSubItem level = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.LevelVolume);
            Assert.That(level.IsVisible, Is.True);
            HeadlessCapture.SaveIfRequested(menu.Popup.Child!, nameof(VolumeLevelsTabTests), "menu");
            menu.Hide();
            HeadlessTestHelpers.Render(4);
        }

        public IEnumerable<T> View<T>() where T : Control
            => Window.GetVisualDescendants().OfType<VolumeLevelsTabView>().Single().GetVisualDescendants().OfType<T>();

        // Until what was measured is shown, and the card has come or gone.
        public async Task SettleAsync()
        {
            for (int i = 0; i < 20; i++)
            {
                HeadlessTestHelpers.Render();
                await Task.Delay(20);
                await Timeline.Leveling.WaitAsync(TestLimits.Hang);
                if (Editor.FindToolTab<VolumeLevelsTabViewModel>() is { } list) await list.Running.WaitAsync(TestLimits.Hang);
            }
        }

        public void Capture(string name)
        {
            HeadlessTestHelpers.Render(4);
            HeadlessCapture.SaveIfRequested(Window, nameof(VolumeLevelsTabTests), name);
        }

        // With the waveforms of now, which wait for a while without edits.
        public async Task CaptureAsync(string name)
        {
            if (!HeadlessCapture.IsRequested) return;

            await Task.Delay(1500);
            await SettleAsync();
            Capture(name);
        }

        public void Dispose()
        {
            Window.Close();
            _theme.Dispose();
        }

        private ElementView FindView(Element element)
            => Window.GetVisualDescendants().OfType<ElementView>().Single(view => (view.DataContext as ElementViewModel)?.Model == element);

        // 8 seconds of a tone that swells as speech does.
        private static void WriteVoice(string path, double level)
        {
            const int Rate = 48000, Samples = Rate * 8;
            using var writer = new BinaryWriter(File.Create(path));
            writer.Write("RIFF"u8);
            writer.Write(36 + (Samples * 2));
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(Rate);
            writer.Write(Rate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(Samples * 2);
            for (int i = 0; i < Samples; i++)
            {
                double at = (double)i / Rate;
                double swell = Math.Pow(Math.Abs(Math.Sin(Math.PI * at * 1.7)), 5) * (0.5 + (0.5 * Math.Abs(Math.Sin(at * 0.9))));
                writer.Write((short)(short.MaxValue * level * swell * Math.Sin(2 * Math.PI * 330 * at)));
            }
        }
    }
}
