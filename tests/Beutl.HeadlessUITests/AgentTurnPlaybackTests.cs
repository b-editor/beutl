using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.Views;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using SceneAgent = Beutl.HeadlessUITests.AgentTurnChangesTests.SceneAgent;

namespace Beutl.HeadlessUITests;

// The preview plays only what a turn changed, as it is and as it was.
[TestFixture]
[NonParallelizable]
public sealed class AgentTurnPlaybackTests
{
    // The scene has a title from 0 to 4 s and a logo from 5 to 8 s.
    [AvaloniaTest]
    public async Task ItPlaysTheChangesFromBothScenesAndGoesBack()
    {
        await using var agent = await SceneAgent.OpenAsync("Playback");
        var window = Show(agent);
        try
        {
            AgentHistoryItem item = await agent.EditAsync(
                () => (agent.Text.Size.Value, agent.Move.Y.Value) = (90, 60),
                () => agent.Scene.Children.Remove(agent.Logo));
            var playback = agent.Editor.GetRequiredService<AgentTurnPlayback>();
            var clock = agent.Editor.GetRequiredService<IEditorClock>();
            var preview = window.GetVisualDescendants().OfType<PlayerView>().Single();
            double height = preview.FindControl<Beutl.Controls.Player>("Player")!.Bounds.Height, frame = FrameHeight(preview);
            clock.Seek(MediaTime.FromSeconds(10));

            Button? play = null;
            await UntilAsync(() => (play = window.GetVisualDescendants().OfType<Button>().SingleOrDefault(button => button.Name == "PlayTurnButton")) is { IsEffectivelyVisible: true });
            HeadlessTestHelpers.Click(play!, move: true, ticks: 3);
            Assert.That(item.IsPlaying, Is.True);
            Assert.That(playback.State.Value!.Changes.Select(change => (change.Name, change.Detail, Seconds(change.After))), Is.EqualTo(new[]
            {
                ("Title", string.Format(AgentStrings.EditMark_Two, TypeName("Size"), Beutl.Language.GraphicsStrings.Position), (0d, 4d)),
                ("Logo", Strings.VersionChange_Removed, (4.5, 8.5)),
            }));

            // Nothing moves as the controls of the preview change.
            await UntilAsync(() => preview.GetVisualDescendants().OfType<AgentTurnPlaybackBar>().Any());
            HeadlessTestHelpers.Render(3);
            Assert.That((preview.FindControl<Beutl.Controls.Player>("Player")!.Bounds.Height, FrameHeight(preview)), Is.EqualTo((height, frame)));

            // The frame around the title is where the title of the scene that is shown has it.
            var marks = preview.GetVisualDescendants().OfType<AgentMarkOverlay>().Single();
            playback.GoTo(0);
            await UntilAsync(() => marks.Frames.Count == 1 && clock.CurrentTime.Value < MediaTime.FromSeconds(1));
            playback.TogglePause();
            Assert.That(marks.Tags.Single().Text, Does.Contain(TypeName("Size")));
            double after = marks.Frames.Single().Corners.Max(corner => corner.Y);
            HeadlessCapture.SaveIfRequested(window, nameof(AgentTurnPlaybackTests), "after");
            MediaTime moment = clock.CurrentTime.Value;
            playback.ShowVersion(before: true);
            await UntilAsync(() => marks.Tags is [{ Text: var text }] && text == AgentStrings.SurfaceCompareBefore);
            Assert.That(marks.Frames.Single().Corners.Max(corner => corner.Y), Is.LessThan(after - 5));
            Assert.That(clock.CurrentTime.Value, Is.EqualTo(moment), "The same moment of the other version.");
            Assert.That(agent.Text.Size.Value, Is.EqualTo(90), "The scene itself stays as it is.");
            HeadlessCapture.SaveIfRequested(window, nameof(AgentTurnPlaybackTests), "before");

            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            await UntilAsync(() => playback.State.Value is null && clock.CurrentTime.Value == MediaTime.FromSeconds(10));
            Assert.That(item.IsPlaying, Is.False);
            await UntilAsync(() => agent.Editor.Player.SceneCopy is null && !preview.GetVisualDescendants().OfType<AgentTurnPlaybackBar>().Any());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ItGoesOnToTheNextChangeAndStaysAtTheEndOfTheLast()
    {
        await using var agent = await SceneAgent.OpenAsync("Goes on");
        var window = Show(agent);
        try
        {
            // Two short ones, so that the test does not wait for more than what it is about.
            agent.Title.Length.Value = MediaTime.FromSeconds(0.2);
            agent.Logo.Length.Value = MediaTime.FromSeconds(0.2);
            agent.Editor.HistoryManager.Commit("Shorter");
            AgentHistoryItem item = await agent.EditAsync(() => agent.Text.Size.Value = 90, () => agent.Logo.IsEnabled.Value = false);
            var playback = agent.Editor.GetRequiredService<AgentTurnPlayback>();
            var clock = agent.Editor.GetRequiredService<IEditorClock>();
            var shown = new List<int>();
            using IDisposable watch = playback.State.Subscribe(state =>
            {
                if (state is not null) shown.Add(state.Index);
            });
            item.Play();
            await UntilAsync(() => playback.State.Value!.Status == AgentTurnPlaybackStatus.Ended);
            Assert.That(shown.Distinct(), Is.EqualTo(new[] { 0, 1 }));
            Assert.That(clock.CurrentTime.Value.ToSeconds(), Is.EqualTo(5.7).Within(0.1));

            // What the user does next ends it, and the playhead stays there.
            clock.Seek(MediaTime.FromSeconds(2));
            Assert.That(playback.State.Value, Is.Null);
            Assert.That(clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(2)));

            item.Play();
            agent.Text.Size.Value = 100;
            agent.Editor.HistoryManager.Commit("An edit of the user");
            Assert.That(playback.State.Value, Is.Null);
        }
        finally
        {
            window.Close();
        }
    }

    // A scene of a minute.
    [AvaloniaTest]
    public void TheStretchesShowWhatBecameOfTheElements()
    {
        var scene = new Scene(640, 360, "Stretches") { Duration = { Value = MediaTime.FromSeconds(60) } };
        ProjectChange size = Change(ProjectChangeKind.PropertyChanged, "Size");

        // From a little before the element, and only the start of a long one.
        Check([("BGM", 10, 14.5)], Edited("BGM", 10.5, 40, size));
        // Elements that are there together are one stretch. Of two that follow each other, neither is shown twice.
        Check([(string.Format(AgentStrings.EditMark_ElementsChanged, 2), 9.5, 14)], Edited("A", 10, 3.5, size), Edited("B", 11, 2.5, size));
        Check([("A", 9.5, 12.2), ("B", 12.2, 14.5)], Edited("A", 10, 2, size), Edited("B", 12.2, 1.8, size));
        // A keyframe far from the start, many of them that are told as one, and the end of an element that became shorter.
        ProjectChange keyFrame = Change(ProjectChangeKind.KeyFrameValueChanged, "Size") with { Time = MediaTime.FromSeconds(30) };
        Check([("A", 29.5, 30.5)], Edited("A", 0, 60, keyFrame with { PropertyName = nameof(Element.Length) }));
        Check([("A", 29.5, 34)], Edited("A", 0, 60, keyFrame with { Count = 4 }));
        Check([("A", 16, 20.5)], Edited("A", 0, 20, keyFrame with { Count = 4 }));
        Check([("A", 19, 23)], Edited("A", 0, 20, Change(ProjectChangeKind.Trimmed, nameof(Element.Length), 30)));
        // Its name is not in the picture.
        Check([], Edited("A", 0, 5, Change(ProjectChangeKind.ElementSettingChanged, nameof(Element.Name))));

        AgentTurnChange moved = Create(Edited("A", 30, 2, Change(ProjectChangeKind.Moved, nameof(Element.Start), 10))).Single();
        Assert.That((Seconds(moved.Before), Seconds(moved.After)), Is.EqualTo(((9.5, 12.5), (29.5, 32.5))));

        void Check((string, double, double)[] expected, params ElementChanges[] elements)
            => Assert.That(Create(elements).Select(change => (change.Name, Math.Round(change.After.Start.ToSeconds(), 3), Math.Round(change.After.End.ToSeconds(), 3))), Is.EqualTo(expected));

        AgentTurnChange[] Create(params ElementChanges[] elements) => [.. AgentTurnChange.Create(new SceneChanges("", "", [], elements), scene)];

        static ElementChanges Edited(string name, double start, double length, params ProjectChange[] items) => new(
            Guid.NewGuid(), ElementChangeStatus.Modified, name, "", 0, MediaTime.FromSeconds(start), MediaTime.FromSeconds(length), default, items);

        static ProjectChange Change(ProjectChangeKind kind, string property, double? old = null) => new(
            kind, property, null, old is { } seconds ? new ProjectChangeValue("", Time: MediaTime.FromSeconds(seconds)) : null, null, null, [], property);
    }

    private static Window Show(SceneAgent agent)
    {
        var window = new Window { Content = new EditView { DataContext = agent.Editor }, Width = 1440, Height = 900, RequestedThemeVariant = ThemeVariant.Dark };
        window.Show();
        HeadlessTestHelpers.Render();
        return window;
    }

    private static double FrameHeight(PlayerView preview) => preview.FindControl<Grid>("previewViewport")!.Bounds.Height;

    private static (double, double) Seconds(TimeRange range) => (range.Start.ToSeconds(), range.End.ToSeconds());

    private static string TypeName(string property) => AgentTurnChangesTests.Name<Beutl.Graphics.Shapes.TextBlock>(property);

    private static Task UntilAsync(Func<bool> isDone) => HeadlessTestHelpers.WaitUntilAsync(() =>
    {
        HeadlessTestHelpers.Render();
        return isDone();
    }, TestLimits.Hang);
}
