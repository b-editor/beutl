using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using NAudio.Wave;
using RectShape = Beutl.Graphics.Shapes.RectShape;
using SourceVideo = Beutl.Graphics.SourceVideo;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class TimelineContextMenuTests
{
    [AvaloniaTest]
    public async Task Element_menu_groups_actions()
    {
        using TimelineTestHost host = await CreateHostAsync();
        var border = host.View.GetVisualDescendants().OfType<ElementView>().Single().FindControl<Border>("border")!;
        FAMenuFlyout menu = OpenMenu(border, "element");

        Assert.That(
            VisibleItemTexts(menu),
            Is.EqualTo(
                new string?[]
                {
                    Strings.EnableElement,
                    Strings.Lock,
                    Strings.EditingMode,
                    null,
                    Strings.Split,
                    Strings.SplitByCurrentFrame,
                    null,
                    Strings.Cut,
                    Strings.Copy,
                    Strings.Duplicate,
                    Strings.Delete,
                    Strings.RenameMenu,
                    Strings.ChangeToOriginalLength,
                    Strings.AddMarker,
                    Strings.Follow,
                    null,
                    Strings.BulkSelection,
                    Strings.GroupSelectedElements,
                    Strings.UngroupSelectedElements,
                    Strings.LinkSelectedElements,
                    Strings.UnlinkSelectedElements,
                    null,
                    Strings.ChangeColor,
                    Strings.DisableThumbnails,
                    null,
                    Strings.TrackMatte,
                    GraphicsStrings.ClipTransition,
                    null,
                    Strings.SaveAsTemplateMenu,
                    AgentStrings.SendToAgent,
                    null,
                    Strings.Animation,
                }
            )
        );
        FAMenuFlyoutItem duplicate = menu
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Text == Strings.Duplicate);
        Assert.That(duplicate.InputGesture, Is.EqualTo(new KeyGesture(Key.D, KeyGestureHelper.GetCommandModifier())));
        Assert.That(
            FindItem(menu, Strings.EstimateBpmMenu).IsVisible,
            Is.False,
            "A clip with no audio has no tempo to estimate."
        );
        Assert.That(
            FindItem(menu, Strings.GroupSelectedElements).InputGesture,
            Is.EqualTo(new KeyGesture(Key.G, KeyGestureHelper.GetCommandModifier()))
        );
        Assert.That(FindItem(menu, Strings.UngroupSelectedElements).IsEffectivelyEnabled, Is.False);
        Assert.That(FindItem(menu, Strings.LinkSelectedElements).InputGesture, Is.Null);
        Assert.That(FindItem(menu, Strings.UnlinkSelectedElements).InputGesture, Is.Null);
        var original = host.Scene.Children.Single();
        Assert.That(host.Model.SelectedElements.Single().Model, Is.SameAs(original));
        Assert.That(duplicate.IsEffectivelyEnabled, Is.True);

        HeadlessTestHelpers.Click(duplicate, move: true);

        Assert.That(host.Scene.Children, Has.Count.EqualTo(2));
        Assert.That(host.Scene.Children, Does.Contain(original));
        Assert.That(menu.IsOpen, Is.False);
    }

    // A scene without markers still has beats, and an Element whose marker was deleted can still stop following it.
    [AvaloniaTest]
    public async Task Follow_menu_works_in_a_scene_without_markers()
    {
        using TimelineTestHost host = await CreateHostAsync();
        host.Scene.Children.Single().FollowMarker.Value = "deleted";
        var border = host.View.GetVisualDescendants().OfType<ElementView>().Single().FindControl<Border>("border")!;
        FAMenuFlyout menu = OpenMenu(border, "element");

        FAMenuFlyoutSubItem follow = menu
            .Items.OfType<FAMenuFlyoutSubItem>()
            .Single(item => item.Text == Strings.Follow);
        FAMenuFlyoutItem[] choices = [.. follow.Items.OfType<FAMenuFlyoutItem>()];
        Assert.Multiple(() =>
        {
            Assert.That(follow.IsEnabled, Is.True);
            Assert.That(
                choices.Select(item => item.Text),
                Is.EqualTo(new[] { Strings.FollowNearestBeat, Strings.StopFollowing })
            );
            Assert.That(choices.All(item => item.IsEnabled), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Follow_marker_applies_to_the_selection_and_uses_the_earliest_match()
    {
        using TimelineTestHost host = await CreateHostAsync(clipCount: 3);
        var clips = host.Model.AllElements();
        clips[0].Model.Start.Value = MediaTime.FromSeconds(1.1);
        host.Scene.Markers.AddRange([
            new SceneMarker(MediaTime.FromSeconds(3), "hit"),
            new SceneMarker(MediaTime.FromSeconds(2), "later"),
            new SceneMarker(MediaTime.FromSeconds(1), "hit"),
        ]);
        var history = host.Model.EditorContext.GetRequiredService<HistoryManager>();
        history.Commit("Set up follows");
        int before = history.UndoCount;
        host.Model.SelectElement(clips[0]);
        host.Model.SelectElement(clips[1]);
        HeadlessTestHelpers.Render(3);

        ElementView view = host
            .View.GetVisualDescendants()
            .OfType<ElementView>()
            .Single(view => ReferenceEquals(view.DataContext, clips[0]));
        FAMenuFlyout menu = OpenMenu(view.FindControl<Border>("border")!);
        var follow = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.Follow);
        var choices = follow.Items.OfType<FAMenuFlyoutItem>().ToArray();
        Assert.That(follow.IsEffectivelyEnabled, Is.True);
        Assert.That(
            choices.Select(item => item.Text),
            Is.EqualTo(new[] { "hit", "later", Strings.FollowNearestBeat, Strings.StopFollowing })
        );
        Assert.That(choices[^1].IsEnabled, Is.False);
        choices[0].Command!.Execute(choices[0].CommandParameter);
        menu.Hide();
        HeadlessTestHelpers.Render(3);

        Assert.Multiple(() =>
        {
            Assert.That(clips[0].Model.FollowMarker.Value, Is.EqualTo("hit"));
            Assert.That(clips[1].Model.FollowMarker.Value, Is.EqualTo("hit"));
            Assert.That(clips[2].Model.FollowMarker.Value, Is.Null);
            Assert.That(clips[0].Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1.1)));
            Assert.That(clips[1].Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(clips[0].Model.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(0.1)));
            Assert.That(clips[1].Model.FollowOffset.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(view.FindControl<TextBlock>("followIndicatorLabel")!.Text, Is.EqualTo("hit"));
            Assert.That(
                ToolTip.GetTip(view.FindControl<StackPanel>("followIndicator")!),
                Is.EqualTo(
                    string.Format(
                        CultureInfo.CurrentCulture,
                        Strings.FollowsMarkerTooltip,
                        "hit",
                        0.1.ToString("+0.00", CultureInfo.CurrentCulture)
                    )
                )
            );
            Assert.That(history.UndoCount, Is.EqualTo(before + 1));
            Assert.That(history.PeekUndo()!.DisplayName, Is.EqualTo(CommandNames.FollowMarker));
        });

        Assert.That(history.Undo(), Is.True);
        Assert.That(clips[0].Model.FollowMarker.Value, Is.Null);
        Assert.That(clips[1].Model.FollowMarker.Value, Is.Null);
        Assert.That(clips[0].Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1.1)));
    }

    [AvaloniaTest]
    public async Task Nearest_beat_uses_each_elements_grid_subdivision_and_keeps_its_start()
    {
        using TimelineTestHost host = await CreateHostAsync(clipCount: 2);
        var clips = host.Model.AllElements();
        host.Scene.Bpm.Value = 120;
        host.Scene.BeatSubdivisions.Value = 2;
        host.Scene.BeatOffset.Value = MediaTime.FromSeconds(0.125);
        host.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(1), "hit"));
        clips[0].Model.FollowMarker.Value = "hit";
        clips[0].Model.Start.Value = MediaTime.FromSeconds(2.37);
        clips[1].Model.Start.Value = MediaTime.FromSeconds(2.6);
        var history = host.Model.EditorContext.GetRequiredService<HistoryManager>();
        history.Commit("Set up follows");
        int before = history.UndoCount;
        host.Model.SelectElement(clips[0]);
        host.Model.SelectElement(clips[1]);

        clips[0].FollowNearestBeat.Execute();

        Assert.Multiple(() =>
        {
            Assert.That(clips[0].Model.FollowMarker.Value, Is.Null);
            Assert.That(clips[0].Model.FollowBeat.Value, Is.EqualTo(4.5));
            Assert.That(clips[1].Model.FollowBeat.Value, Is.EqualTo(5));
            Assert.That(clips[0].Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.37)));
            Assert.That(clips[1].Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.6)));
            Assert.That(clips[0].Model.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(-0.005)));
            Assert.That(clips[1].Model.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(-0.025)));
            Assert.That(
                clips[0].FollowIndicator.Value?.Label,
                Is.EqualTo($"♩ {4.5.ToString(CultureInfo.CurrentCulture)}")
            );
            Assert.That(history.UndoCount, Is.EqualTo(before + 1));
            Assert.That(history.PeekUndo()!.DisplayName, Is.EqualTo(CommandNames.FollowBeat));
        });

        Assert.That(history.Undo(), Is.True);
        Assert.That(clips[0].Model.FollowMarker.Value, Is.EqualTo("hit"));
        Assert.That(clips[0].Model.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(1.37)));
        Assert.That(clips[1].Model.FollowBeat.Value, Is.Null);
    }

    [AvaloniaTest]
    public async Task Stop_following_clears_both_kinds_of_anchor_in_one_step()
    {
        using TimelineTestHost host = await CreateHostAsync(clipCount: 2);
        var clips = host.Model.AllElements();
        host.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(2), "hit"));
        clips[0].Model.FollowMarker.Value = "hit";
        clips[0].Model.FollowOffset.Value = MediaTime.FromSeconds(-0.25);
        clips[1].Model.FollowBeat.Value = 3;
        clips[1].Model.FollowOffset.Value = MediaTime.FromSeconds(0.5);
        MediaTime[] starts = [.. clips.Select(clip => clip.Model.Start.Value)];
        var history = host.Model.EditorContext.GetRequiredService<HistoryManager>();
        history.Commit("Set up follows");
        int before = history.UndoCount;
        host.Model.SelectElement(clips[0]);
        host.Model.SelectElement(clips[1]);

        clips[0].StopFollowing.Execute();

        Assert.Multiple(() =>
        {
            Assert.That(clips.Select(clip => clip.Model.FollowMarker.Value), Is.All.Null);
            Assert.That(clips.Select(clip => clip.Model.FollowBeat.Value), Is.All.Null);
            Assert.That(clips.Select(clip => clip.Model.FollowOffset.Value), Is.All.EqualTo(MediaTime.Zero));
            Assert.That(clips.Select(clip => clip.Model.Start.Value), Is.EqualTo(starts));
            Assert.That(clips.Select(clip => clip.FollowIndicator.Value), Is.All.Null);
            Assert.That(history.UndoCount, Is.EqualTo(before + 1));
            Assert.That(history.PeekUndo()!.DisplayName, Is.EqualTo(CommandNames.StopFollowing));
        });

        Assert.That(history.Undo(), Is.True);
        Assert.That(clips[0].Model.FollowMarker.Value, Is.EqualTo("hit"));
        Assert.That(clips[1].Model.FollowBeat.Value, Is.EqualTo(3));
        Assert.That(clips.Select(clip => clip.Model.Start.Value), Is.EqualTo(starts));
    }

    [AvaloniaTest]
    public async Task The_link_shortcut_labels_the_action_it_runs_for_a_mixed_selection()
    {
        using TimelineTestHost host = await CreateHostAsync(clipCount: 3);
        var clips = host.Model.AllElements();
        host.Scene.Groups.Add([clips[0].Model.Id.Value, clips[1].Model.Id.Value]);
        host.Model.SelectElement(clips[1]);
        host.Model.SelectElement(clips[2]);
        HeadlessTestHelpers.Render(3);

        var border = host
            .View.GetVisualDescendants()
            .OfType<ElementView>()
            .Single(view => ReferenceEquals(view.DataContext, clips[2]))
            .FindControl<Border>("border")!;
        FAMenuFlyout menu = OpenMenu(border, "toggle-link-mixed");
        FAMenuFlyoutItem link = FindItem(menu, Strings.LinkSelectedElements);
        FAMenuFlyoutItem unlink = FindItem(menu, Strings.UnlinkSelectedElements);
        var gesture = new KeyGesture(Key.L, KeyGestureHelper.GetCommandModifier());
        Assert.Multiple(() =>
        {
            Assert.That(link.IsEffectivelyEnabled, Is.True);
            Assert.That(unlink.IsEffectivelyEnabled, Is.True);
            Assert.That(link.InputGesture, Is.Null);
            Assert.That(unlink.InputGesture, Is.EqualTo(gesture));
        });

        menu.Hide();
        TestShell.MainViewModel.ContextCommandManager!.Attach(host.View, TimelineTabExtension.Instance);
        Assert.That(host.View.Focus(), Is.True);
        host.Window.KeyPress(Key.L, TimelineTestHost.CommandModifier, PhysicalKey.L, null);
        host.Window.KeyRelease(Key.L, TimelineTestHost.CommandModifier, PhysicalKey.L, null);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Scene.Groups, Is.Empty);

        OpenMenu(border, "toggle-link-unlinked");
        Assert.Multiple(() =>
        {
            Assert.That(link.InputGesture, Is.EqualTo(gesture));
            Assert.That(unlink.InputGesture, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task Estimate_bpm_is_enabled_for_a_clip_with_audio()
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"bpm-menu-{Guid.NewGuid():N}.wav");
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, 1)))
        {
            writer.WriteSamples(new float[44100], 0, 44100);
        }

        try
        {
            var clips = new[]
            {
                new ElementDescription(
                    MediaTime.FromSeconds(1),
                    MediaTime.FromSeconds(2),
                    0,
                    new ElementSource.EngineObject(() =>
                        new SourceSound { Source = { Value = SoundSource.Open(path) } }
                    )
                ),
            };
            using TimelineTestHost host = await TimelineTestHost.CreateAsync(
                "timeline-context-menu-bpm",
                MediaTime.FromSeconds(10),
                clips,
                theme: ThemeVariant.Dark
            );
            host.Window.Height = 880;
            HeadlessTestHelpers.Render(5);
            var border = host.View.GetVisualDescendants().OfType<ElementView>().Single().FindControl<Border>("border")!;
            FAMenuFlyout menu = OpenMenu(border);

            Assert.That(FindItem(menu, Strings.EstimateBpmMenu).IsEffectivelyEnabled, Is.True);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaTest]
    public async Task Only_audio_analyses_are_offered_for_a_sound_clip()
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"menu-sound-{Guid.NewGuid():N}.wav");
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, 1)))
        {
            writer.WriteSamples(new float[44100], 0, 44100);
        }

        try
        {
            using TimelineTestHost host = await CreateClipHostAsync(
                new ElementDescription(
                    MediaTime.FromSeconds(1),
                    MediaTime.FromSeconds(2),
                    0,
                    new ElementSource.EngineObject(() =>
                        new SourceSound { Source = { Value = SoundSource.Open(path) } }
                    )
                )
            );
            var border = host.View.GetVisualDescendants().OfType<ElementView>().Single().FindControl<Border>("border")!;
            FAMenuFlyout menu = OpenMenu(border, "audio-clip");

            Assert.Multiple(() =>
            {
                Assert.That(FindItem(menu, Strings.AutoSplitBySilenceMenu).IsVisible, Is.True);
                Assert.That(FindItem(menu, Strings.EstimateBpmMenu).IsVisible, Is.True);
                Assert.That(
                    FindItem(menu, Strings.DetectCutsMenu).IsVisible,
                    Is.False,
                    "A sound clip has no video to detect cuts in."
                );
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaTest]
    public async Task Only_cut_detection_is_offered_for_a_video_clip()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "deinterlace-offset-tff.mp4");
        using TimelineTestHost host = await CreateClipHostAsync(
            new ElementDescription(
                MediaTime.FromSeconds(1),
                MediaTime.FromSeconds(2),
                0,
                new ElementSource.EngineObject(() => new SourceVideo { Source = { Value = VideoSource.Open(path) } })
            )
        );
        var border = host.View.GetVisualDescendants().OfType<ElementView>().Single().FindControl<Border>("border")!;
        FAMenuFlyout menu = OpenMenu(border, "video-clip");

        Assert.Multiple(() =>
        {
            Assert.That(
                FindItem(menu, Strings.AutoSplitBySilenceMenu).IsVisible,
                Is.False,
                "A video without sound has no audio to split by silence."
            );
            Assert.That(
                FindItem(menu, Strings.EstimateBpmMenu).IsVisible,
                Is.False,
                "A video without sound has no tempo to estimate."
            );
            Assert.That(FindItem(menu, Strings.DetectCutsMenu).IsVisible, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Analysis_items_are_hidden_for_a_clip_with_neither_audio_nor_video()
    {
        using TimelineTestHost host = await CreateHostAsync();
        var border = host.View.GetVisualDescendants().OfType<ElementView>().Single().FindControl<Border>("border")!;
        FAMenuFlyout menu = OpenMenu(border);

        string?[] texts = [.. VisibleItemTexts(menu)];
        Assert.Multiple(() =>
        {
            Assert.That(texts, Does.Not.Contain(Strings.AutoSplitBySilenceMenu));
            Assert.That(texts, Does.Not.Contain(Strings.EstimateBpmMenu));
            Assert.That(texts, Does.Not.Contain(Strings.DetectCutsMenu));
        });
        // Split and Split by current frame always show, so hiding the three leaves one separator
        // between them and Cut rather than a doubled or trailing one.
        int split = Array.IndexOf(texts, Strings.Split);
        int cut = Array.IndexOf(texts, Strings.Cut);
        Assert.That(texts[split..cut], Is.EqualTo(new[] { Strings.Split, Strings.SplitByCurrentFrame, null }));
    }

    [AvaloniaTest]
    public async Task An_analysis_item_stays_visible_but_disabled_when_the_clip_is_locked()
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"menu-locked-{Guid.NewGuid():N}.wav");
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, 1)))
        {
            writer.WriteSamples(new float[44100], 0, 44100);
        }

        try
        {
            using TimelineTestHost host = await CreateClipHostAsync(
                new ElementDescription(
                    MediaTime.FromSeconds(1),
                    MediaTime.FromSeconds(2),
                    0,
                    new ElementSource.EngineObject(() =>
                        new SourceSound { Source = { Value = SoundSource.Open(path) } }
                    )
                )
            );
            host.Scene.Children.Single().IsLocked.Value = true;
            HeadlessTestHelpers.Render(3);
            var border = host.View.GetVisualDescendants().OfType<ElementView>().Single().FindControl<Border>("border")!;
            FAMenuFlyout menu = OpenMenu(border);

            FAMenuFlyoutItem bpm = FindItem(menu, Strings.EstimateBpmMenu);
            FAMenuFlyoutItem silence = FindItem(menu, Strings.AutoSplitBySilenceMenu);
            Assert.Multiple(() =>
            {
                Assert.That(bpm.IsVisible, Is.True);
                Assert.That(bpm.IsEffectivelyEnabled, Is.False, "The locked clip's tempo cannot be applied.");
                Assert.That(silence.IsVisible, Is.True, "A locked clip still has audio to split.");
                Assert.That(silence.IsEffectivelyEnabled, Is.False, "A locked clip cannot be split.");
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaTest]
    public async Task Duplicate_requires_an_eligible_clip_in_the_selection_or_its_groups()
    {
        using TimelineTestHost host = await CreateHostAsync(clipCount: 3);
        var locked = host.Scene.Children.Single(element => element.ZIndex.Value == 0);
        var alsoLocked = host.Scene.Children.Single(element => element.ZIndex.Value == 1);
        var editable = host.Scene.Children.Single(element => element.ZIndex.Value == 2);
        locked.IsLocked.Value = true;
        alsoLocked.IsLocked.Value = true;
        var lockedViewModel = host.Model.GetViewModelFor(locked)!;
        host.Model.SelectElement(lockedViewModel);
        host.Model.SelectElement(host.Model.GetViewModelFor(alsoLocked)!);
        HeadlessTestHelpers.Render(3);

        var border = host
            .View.GetVisualDescendants()
            .OfType<ElementView>()
            .Single(view => ReferenceEquals(view.DataContext, lockedViewModel))
            .FindControl<Border>("border")!;
        FAMenuFlyout menu = OpenMenu(border);
        FAMenuFlyoutItem duplicate = menu
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(item => item.Text == Strings.Duplicate);
        Assert.That(
            host.Model.SelectedElements.Select(item => item.Model),
            Is.EquivalentTo(new[] { locked, alsoLocked })
        );
        Assert.That(duplicate.IsEffectivelyEnabled, Is.False);
        menu.Hide();

        host.Scene.Groups.Add([locked.Id.Value, editable.Id.Value]);
        HeadlessTestHelpers.Render(3);
        OpenMenu(border);
        Assert.That(
            host.Model.SelectedElements.Select(item => item.Model),
            Is.EquivalentTo(new[] { locked, alsoLocked })
        );
        Assert.That(duplicate.IsEffectivelyEnabled, Is.True);

        HeadlessTestHelpers.Click(duplicate, move: true);
        Assert.That(host.Scene.Children, Has.Count.EqualTo(4));
    }

    [AvaloniaTest]
    public async Task Empty_area_menu_groups_actions()
    {
        using TimelineTestHost host = await CreateHostAsync();
        FAMenuFlyout menu = OpenMenu(host.Timeline, "empty-area", new Point(600, 100));

        Assert.That(
            VisibleItemTexts(menu),
            Is.EqualTo(
                new string?[]
                {
                    Strings.AddElement,
                    Strings.AddFromTemplate,
                    Strings.AddHtmlComposition,
                    Strings.AddAdjustmentLayer,
                    null,
                    Strings.EditingMode,
                    null,
                    Strings.Paste,
                    Strings.SetStartTime,
                    Strings.SetEndTime,
                    Strings.Gaps,
                    Strings.BulkSelection,
                    null,
                    SettingsStrings.AutoAdjustSceneDuration,
                    Strings.TimelineSnap,
                    null,
                    Strings.SceneSettings,
                    null,
                    Strings.BpmGrid,
                    null,
                    Strings.TimelineZoom,
                }
            )
        );

        var gaps = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.Gaps);
        var closeGap = gaps.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.CloseGap);
        Assert.That(closeGap.InputGesture, Is.Null);
    }

    [AvaloniaTest]
    public async Task Scene_settings_opens_a_tab_and_the_main_menu_selects_the_same_tab()
    {
        using TimelineTestHost host = await CreateHostAsync();
        IEditorContext editor = host.Model.EditorContext;
        Assert.That(editor.FindToolTab<SceneSettingsTabViewModel>(), Is.Null);

        FAMenuFlyout menu = OpenMenu(host.Timeline, point: new Point(600, 100));
        HeadlessTestHelpers.Click(FindItem(menu, Strings.SceneSettings), move: true);
        var tab = editor.FindToolTab<SceneSettingsTabViewModel>();
        Assert.That(tab, Is.Not.Null);

        tab!.IsSelected.Value = false;
        TestShell.MainViewModel.MenuBar.ShowSceneSettings.Execute();
        Assert.That(editor.FindToolTab<SceneSettingsTabViewModel>(), Is.SameAs(tab));
        Assert.That(tab.IsSelected.Value, Is.True);
    }

    [AvaloniaTest]
    [TestCase(true, Key.OemOpenBrackets, "[")]
    [TestCase(false, Key.OemCloseBrackets, "]")]
    public async Task The_time_menu_uses_the_pointer_and_the_key_uses_the_playhead(bool isStart, Key key, string symbol)
    {
        using TimelineTestHost host = await CreateHostAsync();
        MediaTime pointer = MediaTime.FromSeconds(4);
        MediaTime playhead = MediaTime.FromSeconds(isStart ? 5 : 3);
        host.Model.Seek(playhead);

        var point = new Point(pointer.TimeToPixel(host.Model.Options.Value.Scale), 100);
        FAMenuFlyout menu = OpenMenu(host.Timeline, point: point);
        FAMenuFlyoutItem item = FindItem(menu, isStart ? Strings.SetStartTime : Strings.SetEndTime);
        Assert.That(item.InputGesture, Is.Null);
        HeadlessTestHelpers.Click(item, move: true);
        Assert.That(EditedFrame(), Is.EqualTo(pointer));

        // The app's ToolTabContent attaches these commands to the hosted view.
        TestShell.MainViewModel.ContextCommandManager!.Attach(host.View, TimelineTabExtension.Instance);
        Assert.That(host.View.Focus(), Is.True);
        host.Window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, symbol);
        host.Window.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, symbol);
        HeadlessTestHelpers.Settle();
        Assert.That(EditedFrame(), Is.EqualTo(playhead));

        MediaTime EditedFrame() =>
            isStart
                ? host.Scene.Start.Value
                : host.Scene.FromWindowTime(host.Scene.Duration.Value)
                    - SceneTimeRangeService.GetFrameDuration(host.Scene);
    }

    private static FAMenuFlyoutItem FindItem(FAMenuFlyout menu, string text) =>
        menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == text);

    // A hidden item is not part of the menu a user sees, so the list leaves it out.
    private static IEnumerable<string?> VisibleItemTexts(FAMenuFlyout menu) =>
        menu.Items.Cast<object>().Where(item => item is not Control { IsVisible: false }).Select(ItemText);

    private static string? ItemText(object item) =>
        item switch
        {
            FAMenuFlyoutItem command => command.Text,
            FAMenuFlyoutSubItem submenu => submenu.Text,
            FAMenuFlyoutSeparator => null,
            _ => throw new InvalidOperationException($"Unexpected menu item type: {item.GetType().Name}"),
        };

    private static async Task<TimelineTestHost> CreateHostAsync(int clipCount = 1)
    {
        var clips = Enumerable
            .Range(0, clipCount)
            .Select(layer => new ElementDescription(
                MediaTime.FromSeconds(1),
                MediaTime.FromSeconds(2),
                layer,
                new ElementSource.EngineObject(() => new RectShape())
            ))
            .ToArray();
        var host = await TimelineTestHost.CreateAsync(
            "timeline-context-menu",
            MediaTime.FromSeconds(10),
            clips,
            theme: ThemeVariant.Dark
        );
        host.Window.Height = 880;
        HeadlessTestHelpers.Render(5);
        return host;
    }

    private static async Task<TimelineTestHost> CreateClipHostAsync(ElementDescription clip)
    {
        var host = await TimelineTestHost.CreateAsync(
            "timeline-context-menu",
            MediaTime.FromSeconds(10),
            [clip],
            theme: ThemeVariant.Dark
        );
        host.Window.Height = 880;
        HeadlessTestHelpers.Render(5);
        return host;
    }

    private static FAMenuFlyout OpenMenu(Control target, string? capture = null, Point? point = null)
    {
        var flyout = (FAMenuFlyout)target.ContextFlyout!;
        HeadlessTestHelpers.Click(target, point, MouseButton.Right, move: true, ticks: 5);
        Assert.That(flyout.IsOpen, Is.True);
        if (capture is not null)
            HeadlessCapture.SaveIfRequested(flyout.Popup.Child!, nameof(TimelineContextMenuTests), capture);
        return flyout;
    }

    [AvaloniaTest]
    public async Task Ruler_menu_shows_frame_cache_actions()
    {
        using TimelineTestHost host = await CreateHostAsync();
        FAMenuFlyout menu = OpenMenu(host.Ruler, "ruler");

        Assert.That(
            menu.Items.OfType<FAMenuFlyoutItem>().Select(item => (item.Text, item.Command)),
            Is.EqualTo(
                new (string, ICommand?)[]
                {
                    (Strings.MarkerSearch_Title, null),
                    (Strings.DeleteAllCachedFrames, host.Model.DeleteAllFrameCache),
                    (Strings.DeleteCachedFrameRange, host.Model.DeleteFrameCache),
                    (Strings.LockCachedFrameRange, host.Model.LockFrameCache),
                    (Strings.UnlockCachedFrameRange, host.Model.UnlockFrameCache),
                }
            )
        );
    }
}
