using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Point = Avalonia.Point;
using Rect = Avalonia.Rect;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;
using Vector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

// The marks on the preview and the timeline of what agents have just changed.
[TestFixture, NonParallelizable]
public sealed class AgentEditMarkTests
{
    private const int Title = 0;
    private const int Subtitle = 1;
    private const int Ending = 2;

    // Beside every text.
    private static readonly Point s_beside = new(60, 60);

    // A title and a subtitle, and an ending that is not there at the start.
    private static async Task<PreviewEditingHost> OpenAsync()
    {
        PreviewEditingHost host = await PreviewEditingHost.OpenAsync(
            () => PreviewEditingHost.Text("夏の旅", 130, 0, -40), () => PreviewEditingHost.Text("3日間の記録", 42, 0, 80), () => PreviewEditingHost.Text("また来年", 100));
        host.Elements[Title].Name.Value = "タイトル";
        host.Elements[Subtitle].Name.Value = "サブタイトル";
        host.Elements[Ending].Name.Value = "エンディング";
        host.Elements[Ending].Start.Value = MediaTime.FromSeconds(9);
        host.Elements[Ending].Length.Value = MediaTime.FromSeconds(3);
        host.History.Commit("test setup");
        host.Selection.Select(null);
        await host.RenderAsync();
        return host;
    }

    private static TextBlock TextOf(PreviewEditingHost host, int element) => host.Elements[element].Objects.OfType<TextBlock>().Single();

    private static TranslateTransform PlaceOf(PreviewEditingHost host, int element)
        => ((TransformGroup)TextOf(host, element).Transform.Value!).Children.OfType<TranslateTransform>().Single();

    private static AgentEditMarks MarksOf(PreviewEditingHost host) => host.Editor.GetRequiredService<AgentEditMarks>();

    private static AgentMarkOverlay OverlayOf(PreviewEditingHost host) => host.View.agentMarkOverlay;

    private static async Task EditAsync(PreviewEditingHost host, HistoryOrigin agent, Action edit)
    {
        using (HistoryOriginScope.Enter(agent)) host.History.ExecuteInTransaction(edit, "agent");
        await host.RenderAsync();
    }

    private static async Task MoveHistoryAsync(PreviewEditingHost host, HistoryOrigin? agent, bool redo = false)
    {
        using (HistoryOriginScope.Enter(agent)) Assert.That(redo ? host.History.Redo() : host.History.Undo(), Is.True);
        await host.RenderAsync();
    }

    private static ElementAgentMark? TimelineMarkOf(PreviewEditingHost host, int element)
        => host.Editor.FindToolTab<TimelineTabViewModel>()!.RealizedElements.Single(item => item.Model == host.Elements[element]).AgentMark.Value;

    private static string Changed(params string[] names)
        => string.Format(AgentStrings.EditMark_Changed, names is [var first, var second] ? string.Format(AgentStrings.EditMark_Two, first, second) : names[0]);

    // An agent of the Agent tab in one of its turns.
    private sealed class Turn : IDisposable
    {
        private readonly AgentEditMarks _marks;

        public Turn(PreviewEditingHost host)
        {
            _marks = MarksOf(host);
            Agent = HistoryOrigin.ForAgentTurn(Guid.NewGuid(), Guid.NewGuid());
            _marks.BeginTurn(Agent.TurnId!.Value);
        }

        public HistoryOrigin Agent { get; }

        public void Dispose() => _marks.EndTurn(Agent.TurnId!.Value);
    }

    [AvaloniaTest]
    public async Task The_element_that_was_just_changed_has_a_frame_and_a_tag()
    {
        using PreviewEditingHost host = await OpenAsync();
        using var turn = new Turn(host);
        await host.RenderAsync();
        Assert.That(OverlayOf(host).Children, Is.Empty, "Reading marks nothing.");

        await EditAsync(host, turn.Agent, () => TextOf(host, Title).Text.Value = "北海道の夏");
        Assert.Multiple(() =>
        {
            Assert.That(OverlayOf(host).Frames.Single().Style, Is.EqualTo(AgentFrameStyle.Strong));
            Assert.That(OverlayOf(host).Frames.Single().Color, Is.EqualTo(AgentEditMarks.Colors[0]));
            Assert.That(OverlayOf(host).Tags.Single().Text, Is.EqualTo(Changed(GraphicsStrings.TextBlock_Text)));
            Assert.That(OverlayOf(host).Chips, Is.Empty);
            Assert.That(TimelineMarkOf(host, Title), Is.EqualTo(new ElementAgentMark(AgentEditMarks.Colors[0], Changed(GraphicsStrings.TextBlock_Text))));
            Assert.That(TimelineMarkOf(host, Subtitle), Is.Null);
            Assert.That(host.Selection.SelectedObject.Value, Is.Null, "The selection stays.");
        });
        await host.CaptureAsync("agent-changed");

        await EditAsync(host, turn.Agent, () => PlaceOf(host, Title).Y.Value = -60);
        Assert.That(OverlayOf(host).Tags.Single().Text, Is.EqualTo(Changed(GraphicsStrings.Position)));

        await EditAsync(host, turn.Agent, () => ((SolidColorBrush)TextOf(host, Subtitle).Fill.Value!).Color.Value = Color.Parse("#FFD166"));
        Assert.Multiple(() =>
        {
            Assert.That(OverlayOf(host).Frames, Has.Count.EqualTo(1), "The mark goes on to the next element.");
            Assert.That(OverlayOf(host).Tags.Single().Text, Is.EqualTo(Changed(GraphicsStrings.Fill)));
            Assert.That(TimelineMarkOf(host, Title)?.IsLatest, Is.False, "A dot is left on the one before.");
            Assert.That(TimelineMarkOf(host, Subtitle)?.IsLatest, Is.True);
        });
        await host.CaptureAsync("agent-next");
    }

    [AvaloniaTest]
    public async Task After_the_turn_thin_frames_stay_until_the_user_goes_on()
    {
        using PreviewEditingHost host = await OpenAsync();
        using (var turn = new Turn(host))
        {
            await EditAsync(host, turn.Agent, () => TextOf(host, Title).Text.Value = "北海道の夏");
            await EditAsync(host, turn.Agent, () => TextOf(host, Subtitle).Size.Value = 50);
            await host.PressAsync(s_beside);
            Assert.That(OverlayOf(host).Tags, Has.Count.EqualTo(1), "While the agent works, its mark stays.");
        }

        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(OverlayOf(host).Frames.Select(frame => frame.Style), Is.EqualTo(new[] { AgentFrameStyle.Faint, AgentFrameStyle.Faint }));
            Assert.That(OverlayOf(host).Tags, Is.Empty);
            Assert.That(TimelineMarkOf(host, Title)?.IsLatest, Is.False);
            Assert.That(TimelineMarkOf(host, Subtitle)?.IsLatest, Is.False);
        });
        await host.CaptureAsync("agent-done");

        await host.PressAsync(s_beside);
        Assert.Multiple(() =>
        {
            Assert.That(MarksOf(host).Marks.Value, Is.Empty);
            Assert.That(OverlayOf(host).Children, Is.Empty);
            Assert.That(TimelineMarkOf(host, Title), Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task An_edit_that_comes_after_its_turn_is_over_at_once()
    {
        using PreviewEditingHost host = await OpenAsync();
        var turn = new Turn(host);
        turn.Dispose();

        await EditAsync(host, turn.Agent, () => TextOf(host, Title).Size.Value = 100);
        Assert.That(OverlayOf(host).Frames.Single().Style, Is.EqualTo(AgentFrameStyle.Faint));
        await host.PressAsync(s_beside);
        Assert.That(MarksOf(host).Marks.Value, Is.Empty);
    }

    [AvaloniaTest]
    public async Task An_edit_of_the_user_an_undo_and_a_press_on_the_timeline_end_the_thin_frames([Values(0, 1, 2)] int way)
    {
        using PreviewEditingHost host = await OpenAsync();
        using (var turn = new Turn(host))
        {
            await EditAsync(host, turn.Agent, () => TextOf(host, Title).Size.Value = 100);
            TextOf(host, Subtitle).Size.Value = 60;
            host.History.Commit("user");
            await host.RenderAsync();
            Assert.That(OverlayOf(host).Tags, Has.Count.EqualTo(1), "The agent still works.");
        }

        Assert.That(MarksOf(host).Marks.Value, Has.Length.EqualTo(1));
        switch (way)
        {
            case 0:
                TextOf(host, Subtitle).Size.Value = 70;
                host.History.Commit("user");
                break;
            case 1:
                host.History.Undo();
                break;
            default:
                TimelineTabView timeline = host.Window.GetVisualDescendants().OfType<TimelineTabView>().Single();
                HeadlessTestHelpers.Click(timeline.FindControl<Control>("RulerBar")!);
                break;
        }

        Assert.That(MarksOf(host).Marks.Value, Is.Empty);
    }

    [AvaloniaTest]
    public async Task What_does_not_show_at_this_time_has_a_button_that_goes_there()
    {
        using PreviewEditingHost host = await OpenAsync();
        using var turn = new Turn(host);

        await EditAsync(host, turn.Agent, () => TextOf(host, Ending).Text.Value = "また、夏に");
        AgentMarkOverlay.Chip chip = OverlayOf(host).Chips.Single();
        Assert.Multiple(() =>
        {
            Assert.That(chip.TimeText, Is.EqualTo("0:09"));
            Assert.That(chip.Text, Is.EqualTo(string.Format(AgentStrings.EditMark_ElementChanged, "エンディング", GraphicsStrings.TextBlock_Text)));
            Assert.That(OverlayOf(host).Frames, Is.Empty);
        });
        await host.CaptureAsync("agent-elsewhere");

        HeadlessTestHelpers.Click(OverlayOf(host).Children.OfType<Button>().Single());
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(host.Editor.GetRequiredService<IEditorClock>().CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(10)));
            Assert.That(OverlayOf(host).Frames, Has.Count.EqualTo(1));
            Assert.That(OverlayOf(host).Chips, Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task An_edit_that_shows_only_in_part_has_a_button_for_the_rest()
    {
        using PreviewEditingHost host = await OpenAsync();
        using var turn = new Turn(host);

        await EditAsync(host, turn.Agent, () =>
        {
            TextOf(host, Title).Size.Value = 100;
            TextOf(host, Ending).Text.Value = "また、夏に";
        });
        Assert.Multiple(() =>
        {
            Assert.That(OverlayOf(host).Frames, Has.Count.EqualTo(1));
            Assert.That(OverlayOf(host).Tags.Single().Text, Is.EqualTo(Changed(GraphicsStrings.TextBlock_Size)));
            Assert.That(OverlayOf(host).Chips.Single().TimeText, Is.EqualTo("0:09"));
            Assert.That(OverlayOf(host).Chips.Single().Text, Is.EqualTo(string.Format(AgentStrings.EditMark_ElementChanged, "エンディング", GraphicsStrings.TextBlock_Text)));
        });
        await host.CaptureAsync("agent-in-part");
    }

    [AvaloniaTest]
    public async Task What_is_undone_has_no_mark([Values] bool byUser)
    {
        using PreviewEditingHost host = await OpenAsync();
        using var turn = new Turn(host);
        HistoryOrigin? actor = byUser ? null : turn.Agent;
        await EditAsync(host, turn.Agent, () => TextOf(host, Title).Size.Value = 100);
        await EditAsync(host, turn.Agent, () => TextOf(host, Subtitle).Size.Value = 60);

        await MoveHistoryAsync(host, actor);
        Assert.Multiple(() =>
        {
            Assert.That(OverlayOf(host).Children, Is.Empty);
            Assert.That(TimelineMarkOf(host, Subtitle), Is.Null);
            Assert.That(TimelineMarkOf(host, Title)?.IsLatest, Is.False, "What was not undone keeps its dot.");
        });

        await MoveHistoryAsync(host, actor, redo: true);
        Assert.That(OverlayOf(host).Tags.Select(tag => tag.Text), Is.EqualTo(byUser ? [] : new[] { Changed(GraphicsStrings.TextBlock_Size) }));

        await EditAsync(host, turn.Agent, () => TextOf(host, Title).Text.Value = "北海道の夏");
        Assert.That(OverlayOf(host).Tags.Single().Text, Is.EqualTo(Changed(GraphicsStrings.TextBlock_Text)), "The agent goes on.");
    }

    [AvaloniaTest]
    public async Task An_element_whose_deletion_is_undone_has_no_mark()
    {
        using PreviewEditingHost host = await OpenAsync();
        using var turn = new Turn(host);
        await host.RenderAsync();

        await EditAsync(host, turn.Agent, () => host.Editor.Scene.Children.Remove(host.Elements[Subtitle]));
        Assert.That(OverlayOf(host).Frames.Single().Style, Is.EqualTo(AgentFrameStyle.Dashed));
        await MoveHistoryAsync(host, turn.Agent);
        Assert.That(OverlayOf(host).Children, Is.Empty);
        Assert.That(MarksOf(host).Marks.Value, Is.Empty);
    }

    [AvaloniaTest]
    public async Task What_the_user_has_selected_keeps_its_handles_and_gets_a_tag_alone()
    {
        using PreviewEditingHost host = await OpenAsync();
        await host.PressAsync(PreviewEditingHost.Middle + new Vector(0, -40));
        host.Selection.Select(host.Elements[Title]);
        await host.RenderAsync();
        using var turn = new Turn(host);

        await EditAsync(host, turn.Agent, () => TextOf(host, Title).Size.Value = 110);
        Assert.Multiple(() =>
        {
            Assert.That(host.View.transformHandlesOverlay.Drawable, Is.SameAs(TextOf(host, Title)));
            Assert.That(OverlayOf(host).Frames, Is.Empty);
            Assert.That(OverlayOf(host).Tags.Single().Text, Is.EqualTo(Changed(GraphicsStrings.TextBlock_Size)));
        });
        await host.CaptureAsync("agent-selected");
    }

    [AvaloniaTest]
    public async Task A_deleted_element_leaves_a_dashed_frame_for_a_while([Values] bool isLast)
    {
        using PreviewEditingHost host = await OpenAsync();
        using var turn = new Turn(host);
        await host.RenderAsync();

        await EditAsync(host, turn.Agent, () => host.Editor.Scene.Children.Remove(host.Elements[Subtitle]));
        if (isLast)
        {
            turn.Dispose();
            HeadlessTestHelpers.Render();
        }

        Assert.Multiple(() =>
        {
            Assert.That(OverlayOf(host).Frames.Single().Style, Is.EqualTo(AgentFrameStyle.Dashed));
            Assert.That(OverlayOf(host).Tags.Single().Text, Is.EqualTo(string.Format(AgentStrings.EditMark_ElementRemoved, "サブタイトル")));
        });
        await host.CaptureAsync("agent-deleted");

        MarksOf(host).ForgetRemovedElements();
        HeadlessTestHelpers.Render();
        Assert.That(OverlayOf(host).Children, Is.Empty);
    }

    [AvaloniaTest]
    public async Task Many_elements_at_once_have_thin_frames_and_one_tag()
    {
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync([
            .. Enumerable.Range(0, 6).Select(i => (Func<EngineObject>)(() => PreviewEditingHost.Rect(200, 120, -300 + (i % 3 * 300), -120 + (i / 3 * 240)))),
        ]);
        host.Selection.Select(null);
        using var turn = new Turn(host);

        await EditAsync(host, turn.Agent, () =>
        {
            foreach (Element element in host.Elements) element.Objects.OfType<RectShape>().Single().Opacity.Value = 60;
        });
        Assert.Multiple(() =>
        {
            Assert.That(OverlayOf(host).Frames, Has.Count.EqualTo(6));
            Assert.That(OverlayOf(host).Frames.Select(frame => frame.Style), Is.All.EqualTo(AgentFrameStyle.Faint));
            Assert.That(OverlayOf(host).Tags.Single().Text, Is.EqualTo(string.Format(AgentStrings.EditMark_ElementsChanged, 6)));
        });
        await host.CaptureAsync("agent-many");
    }

    [AvaloniaTest]
    public async Task The_frame_is_around_all_objects_of_an_element_that_are_drawn()
    {
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync(() => PreviewEditingHost.Rect(200, 120, -300, 0));
        RectShape left = host.Elements[0].Objects.OfType<RectShape>().Single();
        RectShape right = PreviewEditingHost.Rect(200, 120, 300, 0);
        host.Selection.Select(null);
        using var turn = new Turn(host);

        await EditAsync(host, turn.Agent, () => host.Elements[0].Objects.Add(right));
        Rect both = BoundsOfFrame();
        await EditAsync(host, turn.Agent, () => left.IsEnabled.Value = false);
        Rect one = BoundsOfFrame();
        Assert.Multiple(() =>
        {
            Assert.That(both.Width, Is.GreaterThan(one.Width * 2));
            Assert.That(one.Left, Is.GreaterThan(both.Center.X), "What is not drawn has no place in it.");
            Assert.That(one.Right, Is.EqualTo(both.Right).Within(1));
        });

        Rect BoundsOfFrame()
        {
            IReadOnlyList<Point> corners = OverlayOf(host).Frames.Single().Corners;
            return new Rect(
                new Point(corners.Min(corner => corner.X), corners.Min(corner => corner.Y)),
                new Point(corners.Max(corner => corner.X), corners.Max(corner => corner.Y)));
        }
    }

    [AvaloniaTest]
    public async Task Two_agents_have_a_color_each()
    {
        using PreviewEditingHost host = await OpenAsync();
        using var first = new Turn(host);
        using var second = new Turn(host);
        await EditAsync(host, first.Agent, () => PlaceOf(host, Title).X.Value = 20);
        await EditAsync(host, second.Agent, () => TextOf(host, Subtitle).Fill.Value = new SolidColorBrush(Colors.Orange));
        Assert.Multiple(() =>
        {
            Assert.That(OverlayOf(host).Frames.Select(frame => frame.Color), Is.EqualTo(new[] { AgentEditMarks.Colors[0], AgentEditMarks.Colors[1] }));
            Assert.That(OverlayOf(host).Tags.Select(tag => tag.Text), Is.EqualTo(new[] { Changed(GraphicsStrings.Position), Changed(GraphicsStrings.Fill) }));
            Assert.That(MarksOf(host).FindColor(second.Agent.ThreadId!.Value), Is.EqualTo(AgentEditMarks.Colors[1]));
        });
        await host.CaptureAsync("agent-two");
    }

    [AvaloniaTest]
    public async Task The_timeline_shows_the_last_agent_that_changed_an_element()
    {
        using PreviewEditingHost host = await OpenAsync();
        using var first = new Turn(host);
        using var second = new Turn(host);
        await EditAsync(host, first.Agent, () => TextOf(host, Title).Size.Value = 100);
        await EditAsync(host, second.Agent, () => TextOf(host, Title).Text.Value = "北海道の夏");
        Assert.That(TimelineMarkOf(host, Title), Is.EqualTo(new ElementAgentMark(AgentEditMarks.Colors[1], Changed(GraphicsStrings.TextBlock_Text))));

        await EditAsync(host, first.Agent, () => TextOf(host, Title).Size.Value = 90);
        Assert.That(TimelineMarkOf(host, Title), Is.EqualTo(new ElementAgentMark(AgentEditMarks.Colors[0], Changed(GraphicsStrings.TextBlock_Size))));

        await EditAsync(host, second.Agent, () => TextOf(host, Title).Text.Value = "夏");
        await EditAsync(host, second.Agent, () => TextOf(host, Subtitle).Size.Value = 50);
        Assert.That(TimelineMarkOf(host, Title), Is.EqualTo(new ElementAgentMark(AgentEditMarks.Colors[1], null)),
            "The last edit of the first agent is older, although it is still that agent's last one.");
    }

    [AvaloniaTest]
    public async Task Narrow_elements_have_the_ring_and_the_dot()
    {
        using PreviewEditingHost host = await OpenAsync();
        var timeline = host.Editor.FindToolTab<TimelineTabViewModel>()!;
        timeline.Options.Value = timeline.Options.Value with { Scale = 0.02f };
        await host.RenderAsync();
        var late = new Element { Start = { Value = MediaTime.FromSeconds(20) }, Length = { Value = MediaTime.FromSeconds(4) }, Objects = { PreviewEditingHost.Text("また来年") } };
        host.Editor.Scene.Children.Add(late);
        host.History.Commit("test setup");
        await host.RenderAsync();
        Assert.That(timeline.RealizedElements.Select(item => item.Model), Does.Contain(host.Elements[Title]).And.Not.Contain(late),
            "One is painted from its view model, and one from its element.");
        Panel panel = host.Window.GetVisualDescendants().OfType<TimelineTabView>().Single().FindControl<Panel>("TimelinePanel")!;
        using var turn = new Turn(host);

        foreach (Element element in new[] { host.Elements[Title], late })
        {
            Assert.That(IsMarked(element, isRing: true), Is.False);
            await EditAsync(host, turn.Agent, () => element.Objects.OfType<TextBlock>().Single().Size.Value = 90);
            Assert.That(IsMarked(element, isRing: true), Is.True, "It has the ring.");
            await host.CaptureAsync(element == late ? "agent-narrow-late" : "agent-narrow");
            await EditAsync(host, turn.Agent, () => TextOf(host, Subtitle).Size.Value++);
            Assert.That(IsMarked(element, isRing: true), Is.False);
            Assert.That(IsMarked(element, isRing: false), Is.True, "It has the dot.");
        }

        bool IsMarked(Element element, bool isRing)
        {
            HeadlessTestHelpers.Render(3);
            Rect bounds = timeline.GetElementBounds(element);
            Assert.That(bounds.Width, Is.InRange(5, 24));
            Point point = panel.TranslatePoint(isRing ? new Point(bounds.Left + 1, bounds.Center.Y) : new Point(bounds.Center.X, bounds.Top + 9), host.Window)!.Value * host.Window.RenderScaling;
            using var frame = host.Window.CaptureRenderedFrame()!;
            (int r, int g, int b) = HeadlessTestHelpers.ReadPixel(frame, new Avalonia.PixelPoint((int)point.X, (int)point.Y));
            Avalonia.Media.Color color = AgentEditMarks.Colors[0];
            return Math.Abs(r - color.R) + Math.Abs(g - color.G) + Math.Abs(b - color.B) < 60;
        }
    }

    [AvaloniaTest]
    public async Task An_agent_outside_of_Beutl_or_of_a_turn_is_done_after_a_pause([Values] bool isOfAgentTab)
    {
        using PreviewEditingHost host = await OpenAsync();
        HistoryOrigin agent = isOfAgentTab ? HistoryOrigin.ForAgentTurn(Guid.NewGuid()) : HistoryOrigin.ForExternalMcp("client", "Client");
        await EditAsync(host, agent, () => TextOf(host, Title).Size.Value = 100);
        Assert.That(OverlayOf(host).Tags, Has.Count.EqualTo(1));

        MarksOf(host).FinishOutsideTurns();
        HeadlessTestHelpers.Render();
        Assert.That(OverlayOf(host).Frames.Single().Style, Is.EqualTo(AgentFrameStyle.Faint));

        await EditAsync(host, agent, () => TextOf(host, Subtitle).Size.Value = 60);
        Assert.That(MarksOf(host).Marks.Value.Single().Touched.Keys, Is.EquivalentTo(new[] { host.Elements[Subtitle] }), "What it does next is another work.");
    }

    [AvaloniaTest]
    public async Task The_playback_and_the_frame_only_view_hide_the_marks_of_the_preview()
    {
        using PreviewEditingHost host = await OpenAsync();
        using var turn = new Turn(host);
        await EditAsync(host, turn.Agent, () => TextOf(host, Title).Size.Value = 100);

        host.Player.ToggleFrameOnlyView();
        await host.RenderAsync();
        Assert.That(OverlayOf(host).Children, Is.Empty);
        host.Player.ToggleFrameOnlyView();
        await host.RenderAsync();
        Assert.That(OverlayOf(host).Tags, Has.Count.EqualTo(1));

        host.Player.Play();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return OverlayOf(host).Children.Count == 0;
        }, message: "The marks stayed during the playback.");
        await host.Player.Pause();
        await host.RenderAsync();
        Assert.That(OverlayOf(host).Tags, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task The_tag_names_what_was_changed()
    {
        using PreviewEditingHost host = await OpenAsync();
        using var turn = new Turn(host);
        TextBlock text = TextOf(host, Title);
        Element element = host.Elements[Title];
        var blur = new Blur();
        var animation = new KeyFrameAnimation<float>();
        var key = new KeyFrame<float> { Value = { Value = 100 } };
        animation.KeyFrames.Add(key, out _);

        await Check(() => ((FilterEffectGroup)text.FilterEffect.Value!).Children.Add(blur), GraphicsStrings.FilterEffect);
        await Check(() => blur.Sigma.Value = new Beutl.Graphics.Size(4, 4), TypeDisplayHelpers.GetLocalizedName(typeof(Blur)));
        await Check(() => text.Opacity.SetKeyFrameAnimation(animation), GraphicsStrings.Opacity);
        await Check(() => key.Value.Value = 40, GraphicsStrings.Opacity);
        await Check(() => text.Transform.Value = new TransformGroup { Children = { new TranslateTransform(0, -100) } }, GraphicsStrings.Position);
        await Check(() => element.Length.Value = MediaTime.FromSeconds(3), Strings.DurationTime);
        await Check(() => element.ZIndex.Value = 5, AgentStrings.EditMark_Layer);
        await Check(() =>
        {
            text.Text.Value = "夏";
            text.Size.Value = 90;
        }, GraphicsStrings.TextBlock_Text, GraphicsStrings.TextBlock_Size);

        await EditAsync(host, turn.Agent, () =>
        {
            text.Text.Value = "冬";
            text.Size.Value = 91;
            text.LetterSpacing.Value = 3;
        });
        Assert.That(AgentEditMark.GetText(MarksOf(host).Marks.Value.Single().Latest),
            Is.EqualTo(string.Format(AgentStrings.EditMark_Changed, string.Format(AgentStrings.EditMark_More, GraphicsStrings.TextBlock_Text, 2))));

        async Task Check(Action edit, params string[] names)
        {
            await EditAsync(host, turn.Agent, edit);
            Assert.That(AgentEditMark.GetText(MarksOf(host).Marks.Value.Single().Latest), Is.EqualTo(Changed(names)));
        }
    }
}
