using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Components.Views;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using static Beutl.Editor.Components.TimelineTab.ViewModels.TimelineTabViewModel;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public class TimelineEditPointTests
{
    [AvaloniaTest]
    public async Task A_click_on_a_cut_chooses_both_sides_and_the_keys_move_it_in_one_step()
    {
        using Interview interview = await Interview.OpenAsync("edit-point-both");
        interview.Click(interview.PictureA, fromEnd: 2);

        Assert.That(interview.Point, Is.EqualTo(new EditPoint(interview.PictureA, EditPointSide.Both, IsAlone: false)));
        Assert.That(interview.Timeline.SelectedElements, Is.Empty);
        foreach (Element front in (Element[])[interview.PictureA, interview.SoundA])
            Assert.That(interview.MarkOf(front).Chosen, Is.EqualTo(ElementEdges.End));
        foreach (Element back in (Element[])[interview.PictureB, interview.SoundB])
            Assert.That(interview.MarkOf(back).Chosen, Is.EqualTo(ElementEdges.Start));

        interview.Press(Key.OemComma, PhysicalKey.Comma, ",");
        Assert.That(interview.PictureA.Range.End, Is.EqualTo(Interview.Cut - Frames(1)));
        interview.Timeline.FlushPendingNudgeCommit();
        // Nothing runs between these, so they are within the time that makes repeated keys one step, and the readout is still there.
        for (int i = 0; i < 5; i++)
            interview.Timeline.Nudge(-1, NudgeUnit.Frame);

        MediaTime cut = Interview.Cut - Frames(6);
        Assert.Multiple(() =>
        {
            Assert.That(interview.PictureA.Range.End, Is.EqualTo(cut));
            Assert.That(interview.SoundB.Range, Is.EqualTo(TimeRange.FromRange(cut, Interview.End)));
            Assert.That(interview.OffsetB, Is.EqualTo(Seconds(2) - Frames(6)), "The sound stays where it was.");
            Assert.That(interview.Overlay.DragReadout?.Change, Is.EqualTo("-6f"));
            Assert.That(interview.Overlay.DragReadout?.Details, Is.EqualTo(string.Format(Strings.TimelineDrag_RollLengths, "84f", "126f")));
        });
        interview.Capture("both");

        interview.Timeline.FlushPendingNudgeCommit();
        interview.Undo();
        Assert.That(interview.PictureA.Range.End, Is.EqualTo(Interview.Cut - Frames(1)));
        interview.Undo();
        Assert.That(interview.PictureA.Range.End, Is.EqualTo(Interview.Cut));
        Assert.That(interview.Point?.Time, Is.EqualTo(Interview.Cut), "The point goes back with its cut.");
    }

    [AvaloniaTest]
    public async Task A_second_click_leaves_only_the_sound_which_stays_linked_and_in_sync()
    {
        using Interview interview = await Interview.OpenAsync("edit-point-sound");
        interview.Click(interview.SoundB, fromStart: 2);
        interview.Click(interview.SoundB, fromStart: 2);
        Assert.That(interview.Point, Is.EqualTo(new EditPoint(interview.SoundA, EditPointSide.Both, IsAlone: true)));
        Assert.That(interview.MarkOf(interview.PictureA).IsEmpty);

        interview.Timeline.Nudge(-1, NudgeUnit.Large);
        interview.Timeline.Nudge(-1, NudgeUnit.Frame);
        interview.Timeline.Nudge(-1, NudgeUnit.Frame);

        Assert.Multiple(() =>
        {
            Assert.That(interview.PictureB.Start.Value, Is.EqualTo(Interview.Cut));
            Assert.That(interview.SoundB.Start.Value, Is.EqualTo(Interview.Cut - Frames(12)));
            Assert.That(interview.OffsetB, Is.EqualTo(Seconds(2) - Frames(12)));
            Assert.That(interview.Scene.FindGroup(interview.SoundB.Id.Value), Does.Contain(interview.PictureB.Id.Value));
            Assert.That(interview.Overlay.DragReadout?.Details, Is.EqualTo(string.Format(Strings.EditPoint_AheadOfPicture, "12f")));
        });
        interview.Capture("sound-only");

        interview.Click(interview.SoundB, fromStart: 2);
        Assert.That(interview.Point?.IsAlone, Is.False, "The next click takes what is linked again.");
    }

    [AvaloniaTest]
    [TestCase(true, -9, 81, 90)]
    [TestCase(false, 9, 90, 99)]
    public async Task Beside_the_cut_a_click_chooses_one_side(bool atEnd, int frames, int end, int start)
    {
        using Interview interview = await Interview.OpenAsync($"edit-point-end-{atEnd}");
        if (atEnd) interview.Click(interview.PictureA, fromEnd: 7);
        else interview.Click(interview.PictureB, fromStart: 7);
        Assert.That(interview.Point?.Side, Is.EqualTo(atEnd ? EditPointSide.End : EditPointSide.Start));

        for (int i = 0; i < Math.Abs(frames); i++)
            interview.Timeline.Nudge(Math.Sign(frames), NudgeUnit.Frame);
        interview.Capture(atEnd ? "end" : "start");

        Assert.Multiple(() =>
        {
            Assert.That(interview.PictureA.Range.End, Is.EqualTo(Frames(end)));
            Assert.That(interview.SoundA.Range.End, Is.EqualTo(Frames(end)));
            Assert.That(interview.PictureB.Start.Value, Is.EqualTo(Frames(start)));
            Assert.That(interview.SoundB.Start.Value, Is.EqualTo(Frames(start)));
        });
    }

    // Ripple would otherwise take the sounds behind it along and not the pictures.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Only_the_sound_moves_when_it_is_chosen_alone_also_with_ripple(bool end)
    {
        using Interview interview = await Interview.OpenAsync($"edit-point-ripple-{end}");
        interview.Timeline.IsRippleEnabled.Value = true;
        Element sound = end ? interview.SoundA : interview.SoundB;
        Element other = end ? interview.SoundB : interview.SoundA;
        TimeRange before = other.Range;
        for (int i = 0; i < 2; i++)
        {
            if (end) interview.Click(sound, fromEnd: 7);
            else interview.Click(sound, fromStart: 7);
        }

        interview.Timeline.Nudge(end ? -1 : 1, NudgeUnit.Large);

        Assert.Multiple(() =>
        {
            Assert.That(sound.Length.Value, Is.EqualTo(end ? Interview.Cut - Frames(10) : Interview.End - Interview.Cut - Frames(10)));
            Assert.That(other.Range, Is.EqualTo(before));
            Assert.That(interview.PictureB.Start.Value, Is.EqualTo(Interview.Cut));
            if (!end) Assert.That(interview.OffsetB, Is.EqualTo(Seconds(2) + Frames(10)), "What is heard stays in its place.");
        });
    }

    [AvaloniaTest]
    public async Task A_cut_stops_where_the_media_begin_and_says_so()
    {
        using Interview interview = await Interview.OpenAsync("edit-point-stop");
        interview.OffsetB = Frames(5);
        interview.Click(interview.PictureA, fromEnd: 2);
        interview.Timeline.Nudge(-1, NudgeUnit.Large);

        Assert.Multiple(() =>
        {
            Assert.That(interview.PictureA.Range.End, Is.EqualTo(Interview.Cut - Frames(5)));
            Assert.That(interview.OffsetB, Is.EqualTo(MediaTime.Zero));
            Assert.That(interview.Overlay.DragReadout?.Details, Is.EqualTo(Strings.EditPoint_MediaStart));
            Assert.That(interview.Overlay.IsReadoutStopped);
            Assert.That(interview.MarkOf(interview.PictureA).IsStopped);
        });
        interview.Capture("media-start");
    }

    [AvaloniaTest]
    public async Task Linked_ends_go_only_as_far_as_the_sound_has_media()
    {
        using Interview interview = await Interview.OpenAsync("edit-point-linked-end");
        ((SourceSound)interview.SoundC.Objects.Single()).OffsetPosition.Value = Seconds(20) - interview.SoundC.Length.Value - Frames(5);
        interview.Timeline.ChooseEditPoint(new EditPoint(interview.PictureC, EditPointSide.End, IsAlone: false));
        MediaTime end = interview.PictureC.Range.End + Frames(5);
        interview.Timeline.Nudge(1, NudgeUnit.Large);

        Assert.Multiple(() =>
        {
            Assert.That(interview.PictureC.Range.End, Is.EqualTo(end));
            Assert.That(interview.SoundC.Range.End, Is.EqualTo(end));
            Assert.That(interview.Overlay.DragReadout?.Details, Is.EqualTo(Strings.EditPoint_MediaEnd));
        });
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_drag_keeps_linked_ends_together_where_only_one_of_them_can_go_no_further(bool isMediaEnd)
    {
        using Interview interview = await Interview.OpenAsync($"edit-point-drag-linked-{isMediaEnd}");
        interview.Scene.RemoveChild(interview.SoundB);
        if (isMediaEnd)
        {
            interview.Scene.RemoveChild(interview.PictureB);
            ((SourceSound)interview.SoundA.Objects.Single()).OffsetPosition.Value = Seconds(20) - Interview.Cut - Frames(5);
        }
        else
        {
            interview.PictureB.Start.Value += Frames(5);
        }

        HeadlessTestHelpers.Render(5);
        Point press = interview.PointOn(interview.PictureA, fromEnd: 7);
        interview.Window.MouseMove(press);
        interview.Window.MouseDown(press, MouseButton.Left);
        Point release = press + new Vector(Frames(20).TimeToPixel(interview.Scale), 0);
        interview.Window.MouseMove(release, RawInputModifiers.LeftMouseButton);
        HeadlessTestHelpers.Render(4);
        double[] shown = [.. new[] { interview.PictureA, interview.SoundA }.Select(element => interview.Timeline.GetViewModelFor(element)!.Width.Value)];
        interview.Window.MouseUp(release, MouseButton.Left);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(shown, Has.All.EqualTo((Interview.Cut + Frames(5)).TimeToPixel(interview.Scale)).Within(0.01), "During the drag.");
            Assert.That(interview.PictureA.Range.End, Is.EqualTo(Interview.Cut + Frames(5)));
            Assert.That(interview.SoundA.Range.End, Is.EqualTo(Interview.Cut + Frames(5)));
        });
    }

    [AvaloniaTest]
    public async Task With_ripple_a_locked_element_behind_stops_the_end_and_the_readout_says_so()
    {
        using Interview interview = await Interview.OpenAsync("edit-point-ripple-locked");
        interview.Timeline.IsRippleEnabled.Value = true;
        interview.PictureB.IsLocked.Value = true;
        interview.Timeline.ChooseEditPoint(new EditPoint(interview.PictureA, EditPointSide.End, IsAlone: false));
        interview.Timeline.Nudge(1, NudgeUnit.Frame);

        Assert.That(interview.PictureA.Range.End, Is.EqualTo(Interview.Cut));
        Assert.That(interview.Overlay.DragReadout?.Details, Is.EqualTo(Strings.EditPoint_NeighborLocked));
    }

    [AvaloniaTest]
    public async Task A_locked_sound_keeps_the_cut_until_the_picture_is_chosen_alone()
    {
        using Interview interview = await Interview.OpenAsync("edit-point-locked");
        interview.SoundB.IsLocked.Value = true;
        interview.Click(interview.PictureA, fromEnd: 2);
        interview.Timeline.Nudge(-1, NudgeUnit.Frame);
        Assert.That(interview.PictureA.Range.End, Is.EqualTo(Interview.Cut));
        Assert.That(interview.Overlay.DragReadout?.Details, Is.EqualTo(Strings.EditPoint_LinkedLocked));
        interview.Capture("locked");

        interview.Timeline.ChooseEditPoint(interview.Point! with { IsAlone = true });
        interview.Timeline.Nudge(-1, NudgeUnit.Frame);
        Assert.That(interview.PictureA.Range.End, Is.EqualTo(Interview.Cut - Frames(1)));
        Assert.That(interview.SoundA.Range.End, Is.EqualTo(Interview.Cut));
    }

    [AvaloniaTest]
    public async Task A_drag_of_the_middle_rolls_without_the_tool_and_leaves_the_point_to_the_keys()
    {
        using Interview interview = await Interview.OpenAsync("edit-point-drag");
        Point press = interview.PointOn(interview.PictureA, fromEnd: 2);
        interview.Window.MouseMove(press);
        interview.Window.MouseDown(press, MouseButton.Left);
        Point release = press - new Vector(Frames(20).TimeToPixel(interview.Scale), 0);
        interview.Window.MouseMove(release, RawInputModifiers.LeftMouseButton);
        HeadlessTestHelpers.Render(4);
        interview.Window.MouseUp(release, MouseButton.Left);
        HeadlessTestHelpers.Settle();

        MediaTime cut = Interview.Cut - Frames(20);
        Assert.That(interview.PictureA.Range.End, Is.EqualTo(cut));
        Assert.That(interview.SoundB.Start.Value, Is.EqualTo(cut));

        interview.Timeline.Nudge(1, NudgeUnit.Frame);
        Assert.That(interview.PictureA.Range.End, Is.EqualTo(cut + Frames(1)));
    }

    [AvaloniaTest]
    public async Task A_slide_does_not_choose_the_cut_that_was_clicked_before_it()
    {
        using Interview interview = await Interview.OpenAsync("edit-point-slide");
        interview.Click(interview.PictureB, fromStart: 2);
        interview.Timeline.IsSlideMode.Value = true;
        Point press = interview.PointOn(interview.PictureB, fromStart: 62);
        interview.Window.MouseMove(press);
        interview.Window.MouseDown(press, MouseButton.Left);
        // Back to where the click was.
        Point release = press - new Vector(60, 0);
        interview.Window.MouseMove(release, RawInputModifiers.LeftMouseButton);
        HeadlessTestHelpers.Render(4);
        interview.Window.MouseUp(release, MouseButton.Left);
        HeadlessTestHelpers.Settle();

        Assert.That(interview.PictureB.Start.Value, Is.LessThan(Interview.Cut));
        Assert.That(interview.Point, Is.Null);
    }

    [AvaloniaTest]
    public async Task The_arrows_step_along_the_cuts_and_Escape_leaves_them()
    {
        using Interview interview = await Interview.OpenAsync("edit-point-step");
        interview.Click(interview.SoundA, fromEnd: 2);
        interview.Click(interview.SoundA, fromEnd: 2);
        interview.Press(Key.Down, PhysicalKey.ArrowDown);
        Assert.That(interview.Point, Is.EqualTo(new EditPoint(interview.SoundB, EditPointSide.Both, IsAlone: true)));
        interview.Press(Key.Down, PhysicalKey.ArrowDown);
        Assert.That(interview.Point?.Element, Is.EqualTo(interview.SoundB), "There is no cut after the last one.");
        interview.Press(Key.Up, PhysicalKey.ArrowUp);
        Assert.That(interview.Point?.Element, Is.EqualTo(interview.SoundA));

        interview.Press(Key.Escape, PhysicalKey.Escape);
        Assert.That(interview.Point, Is.Null);
        Assert.That(interview.MarkOf(interview.SoundA).IsEmpty);
    }

    [AvaloniaTest]
    public async Task Selecting_an_element_leaves_the_point()
    {
        using Interview interview = await Interview.OpenAsync("edit-point-element");
        interview.Click(interview.PictureA, fromEnd: 2);
        interview.Click(interview.PictureA, fromStart: 40);

        Assert.That(interview.Point, Is.Null);
        Assert.That(interview.Timeline.SelectedElements.Single().Model, Is.EqualTo(interview.PictureA));
    }

    [AvaloniaTest]
    public async Task A_click_where_the_cut_was_before_the_keys_moved_it_selects_the_element()
    {
        using Interview interview = await Interview.OpenAsync("edit-point-moved-away");
        Point press = interview.PointOn(interview.PictureA, fromEnd: 2);
        interview.Click(interview.PictureA, fromEnd: 2);
        interview.Timeline.Nudge(-1, NudgeUnit.Large);
        HeadlessTestHelpers.Render(4);

        // Without a move of the pointer in between, and too far from the first click to make a double click with it.
        press -= new Vector(12, 0);
        interview.Window.MouseDown(press, MouseButton.Left);
        interview.Window.MouseUp(press, MouseButton.Left);
        HeadlessTestHelpers.Settle();

        Assert.That(interview.Point, Is.Null);
        Assert.That(interview.Timeline.SelectedElements.Single().Model, Is.EqualTo(interview.PictureB));
    }

    [AvaloniaTest]
    public async Task What_is_around_the_point_is_played_and_the_playhead_goes_back()
    {
        using Interview interview = await Interview.OpenAsync("edit-point-play");
        interview.Scene.Duration.Value = Interview.Cut + Seconds(0.3);
        interview.Timeline.Seek(Seconds(1));
        interview.Click(interview.PictureA, fromEnd: 2);
        var shown = new List<MediaTime>();
        using IDisposable subscription = interview.Timeline.CurrentTime.Subscribe(shown.Add);

        await interview.Timeline.PlayAroundEditPointAsync().WaitAsync(TestLimits.Hang);

        Assert.That(shown, Has.Some.GreaterThan(Interview.Cut), "It was played across the cut.");
        Assert.That(shown.Skip(1).SkipLast(1), Has.All.InRange(Interview.Cut - Seconds(1.5), Interview.Cut + Seconds(0.3)));
        Assert.That(interview.Timeline.CurrentTime.Value, Is.EqualTo(Seconds(1)));
        Assert.That(interview.Point, Is.Not.Null, "The keys go on with it.");
    }

    private static MediaTime Seconds(double value) => MediaTime.FromSeconds(value);

    private static MediaTime Frames(int value) => MediaTime.FromFrames(value, new Rational(30, 1));

    // Three shots of a conversation, each a picture linked with its sound, which starts two seconds into its file.
    private sealed class Interview : IDisposable
    {
        public static readonly MediaTime Cut = Seconds(3);
        public static readonly MediaTime End = Seconds(7);

        private readonly TimelineTestHost _host;
        private readonly TimeDisplayFormat _format;
        private readonly List<(Element Picture, Element Sound)> _shots = [];

        private Interview(TimelineTestHost host, TimeDisplayFormat format)
        {
            _host = host;
            _format = format;
        }

        public static async Task<Interview> OpenAsync(string name)
        {
            await TestReset.ResetShellAsync();
            var setting = TestShell.Configuration.EditorConfig.TimeDisplayFormat;
            TimeDisplayFormat format = setting.Value;
            setting.Value = TimeDisplayFormat.Frames;
            var interview = new Interview(await TimelineTestHost.CreateAsync(name, Seconds(10), show: false), format);
            interview.Add("聞き手1", TimeRange.FromRange(MediaTime.Zero, Cut), phrases: 1.4);
            interview.Add("ゲスト1", TimeRange.FromRange(Cut, End), phrases: 0.9);
            interview.Add("聞き手2", TimeRange.FromRange(End, Seconds(9)), phrases: 1.1);
            interview.Timeline.IsSnapEnabled.Value = false;
            interview.Timeline.IsRippleEnabled.Value = false;
            // As the tab does in the editor.
            TestShell.MainViewModel.ContextCommandManager.Attach(interview._host.View, TimelineTabExtension.Instance);
            interview._host.Window.Show();
            HeadlessTestHelpers.Render(5);
            return interview;
        }

        public Scene Scene => _host.Scene;

        public TimelineTabViewModel Timeline => _host.Model;

        public Window Window => _host.Window;

        public float Scale => Timeline.Options.Value.Scale;

        public TimelineOverlay Overlay => _host.View.FindControl<TimelineOverlay>("overlay")!;

        public Element PictureA => _shots[0].Picture;

        public Element SoundA => _shots[0].Sound;

        public Element PictureB => _shots[1].Picture;

        public Element SoundB => _shots[1].Sound;

        public Element PictureC => _shots[2].Picture;

        public Element SoundC => _shots[2].Sound;

        // Where the sound of the second shot starts in its file.
        public MediaTime OffsetB
        {
            get => ((SourceSound)SoundB.Objects.Single()).OffsetPosition.Value;
            set => ((SourceSound)SoundB.Objects.Single()).OffsetPosition.Value = value;
        }

        public EditPoint? Point => Timeline.EditPoint.Value;

        public ElementEdgeMark MarkOf(Element element) => Timeline.GetViewModelFor(element)!.EdgeMark.Value;

        public Point PointOn(Element element, double? fromStart = null, double? fromEnd = null)
        {
            Border border = _host.View.GetVisualDescendants().OfType<ElementView>()
                .Single(view => (view.DataContext as ElementViewModel)?.Model == element).FindControl<Border>("border")!;
            double x = fromStart ?? border.Bounds.Width - fromEnd!.Value;
            Point point = border.TranslatePoint(new Point(x, border.Bounds.Height / 2), Window)!.Value;
            TimelineTestHost.WaitForHitTest(Window, border, point);
            return point;
        }

        public void Click(Element element, double? fromStart = null, double? fromEnd = null)
        {
            Point point = PointOn(element, fromStart, fromEnd);
            Window.MouseMove(point);
            Window.MouseDown(point, MouseButton.Left);
            Window.MouseUp(point, MouseButton.Left);
            HeadlessTestHelpers.Settle();
        }

        public void Press(Key key, PhysicalKey physical, string? symbol = null)
        {
            Window.KeyPress(key, RawInputModifiers.None, physical, symbol);
            HeadlessTestHelpers.Settle();
        }

        public void Undo()
        {
            ((HistoryManager)Timeline.EditorContext.GetService(typeof(HistoryManager))!).Undo();
            HeadlessTestHelpers.Settle();
        }

        public void Capture(string name)
        {
            HeadlessTestHelpers.Render(4);
            HeadlessCapture.SaveIfRequested(Window, nameof(TimelineEditPointTests), name);
        }

        private void Add(string name, TimeRange range, double phrases)
        {
            string path = Path.Combine(Path.GetDirectoryName(Scene.Uri!.LocalPath)!, $"{_shots.Count}.wav");
            WriteVoice(path, seconds: 20, phrases);
            Element picture = AddElement(name, range, 0, new RectShape());
            Element sound = AddElement(name, range, 1, new SourceSound
            {
                Source = { Value = SoundSource.Open(path) },
                OffsetPosition = { Value = Seconds(2) }
            });
            Scene.Groups.Add([picture.Id.Value, sound.Id.Value]);
            _shots.Add((picture, sound));
        }

        private Element AddElement(string name, TimeRange range, int layer, Engine.EngineObject content)
        {
            var element = new Element { Start = { Value = range.Start }, Length = { Value = range.Duration }, ZIndex = { Value = layer }, Name = { Value = name } };
            element.AccentColor.Value = layer == 0 ? Color.Parse("#77D383") : Color.Parse("#5FC4BD");
            element.Uri = new Uri(Scene.Uri!, $"{element.Id.Value:N}.belm");
            element.AddObject(content);
            Scene.AddChild(element, ElementOverlapHandling.Allow, true);
            return element;
        }

        // A tone that comes and goes, as speech does.
        private static void WriteVoice(string path, int seconds, double phrases)
        {
            const int Rate = 8000;
            using var writer = new BinaryWriter(File.Create(path));
            int bytes = Rate * seconds * 2;
            writer.Write("RIFF"u8);
            writer.Write(36 + bytes);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(Rate);
            writer.Write(Rate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(bytes);
            for (int i = 0; i < Rate * seconds; i++)
            {
                double time = (double)i / Rate;
                double phrase = Math.Max(0, Math.Sin(time * Math.PI * phrases));
                double syllable = 0.55 + 0.45 * Math.Sin(time * 31) * Math.Sin(time * 11);
                writer.Write((short)(Math.Sin(time * 2 * Math.PI * 180) * phrase * syllable * 22000));
            }
        }

        public void Dispose()
        {
            Timeline.FlushPendingNudgeCommit();
            _host.Dispose();
            HeadlessTestHelpers.Settle();
            TestShell.Configuration.EditorConfig.TimeDisplayFormat.Value = _format;
        }
    }
}
