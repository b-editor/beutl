using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PreviewSettingsTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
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
    private string _sound = null!;

    [OneTimeSetUp]
    public void CreateSound()
    {
        _sound = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"timeline-menu-{Guid.NewGuid():N}.wav");
        using var writer = new WaveFileWriter(_sound, WaveFormat.CreateIeeeFloatWaveFormat(44100, 1));
        writer.WriteSamples(new float[44100], 0, 44100);
    }

    [OneTimeTearDown]
    public void DeleteSound() => File.Delete(_sound);

    [AvaloniaTest]
    public async Task Element_menu_offers_what_the_element_allows()
    {
        using TimelineTestHost host = await CreateHostAsync();
        host.Model.Seek(MediaTime.FromSeconds(2));
        FAMenuFlyout menu = OpenMenu(host, 0, "element");

        Assert.That(ItemTexts(menu), Is.EqualTo(new string?[]
        {
            Strings.Split, Strings.SplitByCurrentFrame, Strings.TrimToPlayhead, null,
            Strings.Cut, Strings.Copy, Strings.Paste, Strings.Duplicate, Strings.Delete, null,
            Strings.AddMarker, null,
            Strings.Group_Make, GraphicsStrings.ClipTransition, Strings.TrackMatte, Strings.Follow, null,
            Strings.RenameMenu, Strings.ChangeColor, Strings.Element_Enabled, Strings.Lock, null,
            Strings.BulkSelection, Strings.SaveAsTemplateMenu, AgentStrings.SendToAgent,
        }));
        Assert.That(menu.Items.OfType<FAToggleMenuFlyoutItem>().Select(item => (item.Text, item.IsChecked)),
            Is.EqualTo(new[] { (Strings.Element_Enabled, true), (Strings.Lock, false) }));
        Assert.That(ItemsWithIcon(menu), Is.EqualTo(new[]
        {
            Strings.Split, Strings.Cut, Strings.Copy, Strings.Paste, Strings.Duplicate, Strings.Delete, Strings.AddMarker,
            Strings.Group_Make, GraphicsStrings.ClipTransition, Strings.RenameMenu, Strings.SaveAsTemplateMenu, AgentStrings.SendToAgent,
        }));
        FAMenuFlyoutItem duplicate = FindItem(menu, Strings.Duplicate);
        Assert.That(duplicate.InputGesture?.Key, Is.EqualTo(Key.D));
        Assert.That(FindItem(menu, Strings.Group_Make).InputGesture?.Key, Is.EqualTo(Key.G));
        var original = host.Scene.Children.Single();
        Assert.That(host.Model.SelectedElements.Single().Model, Is.SameAs(original));

        HeadlessTestHelpers.Click(duplicate, move: true);

        Assert.That(host.Scene.Children, Has.Count.EqualTo(2));
        Assert.That(host.Scene.Children, Does.Contain(original));
        Assert.That(menu.IsOpen, Is.False);
    }

    [AvaloniaTest]
    [TestCase(1)]
    [TestCase(10)]
    public async Task Duplicate_command_keeps_copies_outside_the_original_group(int rows)
    {
        using TimelineTestHost host = await CreateHostAsync(clipCount: 2);
        Element original = host.Scene.Children.Single(e => e.ZIndex.Value == 0);
        original.Objects.Clear();
        original.AddObject(new Beutl.Graphics.DrawableGroup());
        original.Objects.OfType<PortalObject>().Single().Count.Value = rows;
        HeadlessTestHelpers.Settle();
        GroupElement group = GroupElement.Of(original)!.Value;
        Assert.That(group.GetMembers(host.Scene).Select(e => e.ZIndex.Value), Is.EqualTo(new[] { 1 }));
        host.Model.SelectElement(host.Model.GetViewModelFor(original)!);

        host.Model.Duplicate.Execute();

        Assert.That(host.Scene.Children.Select(e => e.ZIndex.Value), Is.EquivalentTo(new[] { 0, 1, rows + 1, rows + 2 }));
        Assert.That(group.GetMembers(host.Scene).Select(e => e.ZIndex.Value), Is.EqualTo(new[] { 1 }));
    }

    [AvaloniaTest]
    public async Task Duplicate_command_places_the_copy_beside_the_selection()
    {
        using TimelineTestHost host = await CreateHostAsync();
        Element original = host.Scene.Children.Single();
        host.Model.SelectElement(host.Model.GetViewModelFor(original)!);
        host.Model.ClickedFrame = MediaTime.FromSeconds(6);

        host.Model.Duplicate.Execute();

        Element copy = host.Scene.Children.Single(element => element != original);
        Assert.That((copy.Start.Value, copy.ZIndex.Value), Is.EqualTo((original.Start.Value, 1)));
    }

    [AvaloniaTest]
    public async Task Duplicate_in_the_element_menu_places_the_copy_at_the_click()
    {
        using TimelineTestHost host = await CreateHostAsync();
        Element original = host.Scene.Children.Single();
        FAMenuFlyout menu = OpenMenu(host, 0);
        host.Model.ClickedFrame = MediaTime.FromSeconds(6);

        HeadlessTestHelpers.Click(FindItem(menu, Strings.Duplicate), move: true);

        Element copy = host.Scene.Children.Single(element => element != original);
        Assert.That((copy.Start.Value, copy.ZIndex.Value), Is.EqualTo((MediaTime.FromSeconds(6), 0)));
    }

    [AvaloniaTest]
    public async Task Element_menu_offers_what_several_elements_allow()
    {
        using TimelineTestHost host = await CreateHostAsync(clipCount: 2);
        var clips = host.Model.AllElements();
        clips[1].Model.Start.Value = MediaTime.FromSeconds(2);
        host.Model.SelectElement(clips[0]);
        host.Model.SelectElement(clips[1]);
        HeadlessTestHelpers.Render(3);
        FAMenuFlyout menu = OpenMenu(host, 0, "several");

        Assert.That(ItemTexts(menu), Is.EqualTo(new string?[]
        {
            Strings.Split, null,
            Strings.Cut, Strings.Copy, Strings.Paste, Strings.Duplicate, Strings.Delete, null,
            Strings.Group_Make, Strings.Element_Link, Strings.CollectIntoScene, Strings.AlignTime, Strings.TrackMatte, Strings.Follow, null,
            Strings.ChangeColor, Strings.Element_Enabled, Strings.Lock, null,
            Strings.BulkSelection, Strings.SaveAsTemplateMenu, AgentStrings.SendToAgent,
        }));
        FAMenuFlyoutSubItem align = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.AlignTime);
        FAMenuFlyoutItem[] choices = [.. align.Items.OfType<FAMenuFlyoutItem>().Where(static item => item.IsVisible)];
        Assert.That(choices.Select(item => item.Text), Is.EqualTo(new[]
        {
            Strings.AlignTime_Start, Strings.AlignTime_End, Strings.AlignTime_Playhead, Strings.AlignTime_Sequence,
        }));
        choices[0].RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        Assert.That(clips.Select(clip => clip.Model.Start.Value), Is.All.EqualTo(MediaTime.FromSeconds(1)));

        // Of a group, the bar is what can be clicked, and it goes into another group only by its key.
        host.Model.GroupSelection();
        menu.Hide();
        HeadlessTestHelpers.Render(3);
        Element group = host.Model.SelectedElements.Single().Model;
        menu = OpenMenu(host, group.ZIndex.Value, "group");
        Assert.That(ItemTexts(menu), Does.Contain(Strings.Group_Ungroup).And.Not.Contain(Strings.Group_Make));
    }

    // The clicked element is turned, and the others that are selected get the same state.
    [AvaloniaTest]
    public async Task Enabled_and_Lock_act_on_every_selected_element()
    {
        using TimelineTestHost host = await CreateHostAsync(clipCount: 3);
        Element[] elements = [.. host.Model.AllElements().Select(clip => clip.Model)];
        elements[1].IsEnabled.Value = false;
        var history = host.Model.EditorContext.GetRequiredService<HistoryManager>();
        history.Commit("Set up");
        int before = history.UndoCount;
        host.Model.SelectElement(host.Model.GetViewModelFor(elements[0])!);
        host.Model.SelectElement(host.Model.GetViewModelFor(elements[1])!);
        HeadlessTestHelpers.Render(3);

        Choose(Strings.Element_Enabled, wasChecked: true);
        Assert.That(elements.Select(element => element.IsEnabled.Value), Is.EqualTo(new[] { false, false, true }));
        Assert.That(history.UndoCount, Is.EqualTo(before + 1));
        history.Undo();
        Assert.That(elements.Select(element => element.IsEnabled.Value), Is.EqualTo(new[] { true, false, true }));

        Choose(Strings.Lock, wasChecked: false);
        Assert.That(elements.Select(element => element.IsLocked.Value), Is.EqualTo(new[] { true, true, false }));
        FAMenuFlyout menu = OpenMenu(host, 0);
        Assert.That(ItemTexts(menu), Does.Not.Contain(Strings.Element_Enabled).And.Not.Contain(Strings.ChangeColor));
        menu.Hide();
        Choose(Strings.Lock, wasChecked: true);
        Assert.That(elements.Select(element => element.IsLocked.Value), Is.All.False);

        // A locked one keeps its state, so the check in its menu shows that of the other, which a second click turns back.
        elements[0].IsLocked.Value = true;
        HeadlessTestHelpers.Render(3);
        Choose(Strings.Element_Enabled, wasChecked: false);
        Assert.That(elements.Select(element => element.IsEnabled.Value), Is.EqualTo(new[] { true, true, true }));
        Choose(Strings.Element_Enabled, wasChecked: true);
        Assert.That(elements.Select(element => element.IsEnabled.Value), Is.EqualTo(new[] { true, false, true }));

        void Choose(string text, bool wasChecked)
        {
            var item = (FAToggleMenuFlyoutItem)FindItem(OpenMenu(host, 0), text);
            Assert.That(item.IsChecked, Is.EqualTo(wasChecked));
            HeadlessTestHelpers.Click(item, move: true, ticks: 5);
        }
    }

    // Also from the menu of one that is locked, which keeps its own color. The picker stays open while something else is selected.
    [AvaloniaTest]
    public async Task Change_color_colors_what_was_selected_when_the_picker_opened()
    {
        using TimelineTestHost host = await CreateHostAsync(clipCount: 4);
        Element[] elements = [.. host.Model.AllElements().Select(clip => clip.Model)];
        elements[0].IsLocked.Value = true;
        elements[0].AccentColor.Value = Beutl.Media.Colors.Red;
        elements[1].AccentColor.Value = Beutl.Media.Colors.Teal;
        elements[2].AccentColor.Value = Beutl.Media.Colors.Lime;
        var history = host.Model.EditorContext.GetRequiredService<HistoryManager>();
        history.Commit("Set up");
        int before = history.UndoCount;
        Beutl.Media.Color[] colors = [.. elements.Select(element => element.AccentColor.Value)];
        foreach (Element element in elements[..3])
            host.Model.SelectElement(host.Model.GetViewModelFor(element)!);
        HeadlessTestHelpers.Render(3);

        HeadlessTestHelpers.Click(FindItem(OpenMenu(host, 0), Strings.ChangeColor), move: true, ticks: 5);
        var presenter = (DraggablePickerFlyoutPresenter)host.Window.OpenedPopups.Single(popup => popup.Child is DraggablePickerFlyoutPresenter).Child!;
        var picker = (SimpleColorPicker)presenter.Content!;
        Assert.That((Avalonia.Media.Color)picker.Color, Is.EqualTo(Avalonia.Media.Colors.Teal));
        host.Model.EditorContext.GetRequiredService<IEditorSelection>().Select(elements[3]);
        picker.Color = Avalonia.Media.Colors.Orange;
        presenter.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "AcceptButton")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render(3);

        Assert.Multiple(() =>
        {
            Assert.That(elements.Select(element => element.AccentColor.Value),
                Is.EqualTo(new[] { colors[0], Beutl.Media.Colors.Orange, Beutl.Media.Colors.Orange, colors[3] }));
            Assert.That(history.UndoCount, Is.EqualTo(before + 1));
        });
        history.Undo();
        Assert.That(elements.Select(element => element.AccentColor.Value), Is.EqualTo(colors));
    }

    [AvaloniaTest]
    public async Task Element_menu_of_a_locked_element_offers_what_does_not_change_it()
    {
        using TimelineTestHost host = await CreateClipHostAsync(DescribeSound());
        Element element = host.Scene.Children.Single();
        element.IsLocked.Value = true;
        host.Model.Seek(MediaTime.FromSeconds(2));
        HeadlessTestHelpers.Render(3);
        FAMenuFlyout menu = OpenMenu(host, 0, "locked");

        Assert.That(ItemTexts(menu), Is.EqualTo(new string?[]
        {
            Strings.Copy, Strings.Paste, null,
            Strings.Lock, Strings.Element_Thumbnails, null,
            Strings.BulkSelection, Strings.SaveAsTemplateMenu, AgentStrings.SendToAgent,
        }));
        Assert.That(((FAToggleMenuFlyoutItem)FindItem(menu, Strings.Lock)).IsChecked, Is.True);
        menu.Hide();

        // What is linked with it can be edited, but that is not what the menu was opened for.
        await ((IElementAdder)host.Model.EditorContext.GetService(typeof(IElementAdder))!).AddAsync(
            [new(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 1, new ElementSource.EngineObject(() => new RectShape()))],
            CancellationToken.None);
        host.Scene.Groups.Add([.. host.Scene.Children.Select(child => child.Id.Value)]);
        host.Model.SelectElement(host.Model.GetViewModelFor(element)!);
        HeadlessTestHelpers.Render(3);
        Assert.That(ItemTexts(OpenMenu(host, 0)), Does.Not.Contain(Strings.Group_Make).And.Not.Contain(Strings.Duplicate));
    }

    [AvaloniaTest]
    public async Task The_thumbnails_item_is_checked_while_they_are_shown()
    {
        using TimelineTestHost host = await CreateClipHostAsync(DescribeSound());
        var model = host.Model.AllElements().Single();
        Assert.That(model.IsThumbnailsDisabled.Value, Is.False);

        for (int i = 0; i < 2; i++)
        {
            FAMenuFlyout menu = OpenMenu(host, 0);
            var thumbnails = (FAToggleMenuFlyoutItem)FindItem(menu, Strings.Element_Thumbnails);
            Assert.That(thumbnails.IsChecked, Is.EqualTo(!model.IsThumbnailsDisabled.Value));
            HeadlessTestHelpers.Click(thumbnails, move: true, ticks: 5);
            Assert.That(model.IsThumbnailsDisabled.Value, Is.EqualTo(i == 0));
        }
    }

    // A scene without markers still has beats, and an Element whose marker was deleted can still stop following it.
    [AvaloniaTest]
    public async Task Follow_menu_works_in_a_scene_without_markers()
    {
        using TimelineTestHost host = await CreateHostAsync();
        host.Scene.Children.Single().FollowMarker.Value = "deleted";
        var border = host.View.GetVisualDescendants().OfType<ElementView>().Single().FindControl<Border>("border")!;
        FAMenuFlyout menu = OpenMenu(border, "element");

        FAMenuFlyoutSubItem follow = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.Follow);
        FAMenuFlyoutItem[] choices = [.. follow.Items.OfType<FAMenuFlyoutItem>()];
        Assert.Multiple(() =>
        {
            Assert.That(follow.IsEnabled, Is.True);
            Assert.That(choices.Select(item => item.Text), Is.EqualTo(new[] { Strings.FollowNearestBeat, Strings.StopFollowing }));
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

        ElementView view = host.View.GetVisualDescendants().OfType<ElementView>()
            .Single(view => ReferenceEquals(view.DataContext, clips[0]));
        FAMenuFlyout menu = OpenMenu(view.FindControl<Border>("border")!);
        var follow = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.Follow);
        var choices = follow.Items.OfType<FAMenuFlyoutItem>().ToArray();
        Assert.That(follow.IsEffectivelyEnabled, Is.True);
        Assert.That(choices.Select(item => item.Text), Is.EqualTo(new[] { "hit", "later", Strings.FollowNearestBeat }));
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
            Assert.That(ToolTip.GetTip(view.FindControl<StackPanel>("followIndicator")!), Is.EqualTo(string.Format(
                CultureInfo.CurrentCulture, Strings.FollowsMarkerTooltip, "hit", 0.1.ToString("+0.00", CultureInfo.CurrentCulture))));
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
            Assert.That(clips[0].FollowIndicator.Value?.Label, Is.EqualTo($"♩ {4.5.ToString(CultureInfo.CurrentCulture)}"));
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

        var border = host.View.GetVisualDescendants().OfType<ElementView>()
            .Single(view => ReferenceEquals(view.DataContext, clips[2])).FindControl<Border>("border")!;
        FAMenuFlyout menu = OpenMenu(border, "toggle-link-mixed");
        FAMenuFlyoutItem link = FindItem(menu, Strings.Element_Link);
        FAMenuFlyoutItem unlink = FindItem(menu, Strings.Element_Unlink);
        // The keys of this machine: a Mac has others than the test platform.
        KeyGesture? gesture = GetCommandGestureExtension.GetKeyGesture(
            typeof(TimelineTabExtension), TimelineTabExtension.ToggleGroupCommandId);
        // The menu takes its key from the same lookup, so say once which key that is.
        Assert.That(gesture, Is.Not.Null.And.EqualTo(
            new KeyGesture(Key.L, OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control)));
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
        var modifiers = (RawInputModifiers)(int)gesture!.KeyModifiers;
        host.Window.KeyPress(gesture.Key, modifiers, PhysicalKey.L, null);
        host.Window.KeyRelease(gesture.Key, modifiers, PhysicalKey.L, null);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Scene.Groups, Is.Empty);

        OpenMenu(border, "toggle-link-unlinked");
        Assert.Multiple(() =>
        {
            Assert.That(link.InputGesture, Is.EqualTo(gesture));
            Assert.That(menu.Items, Does.Not.Contain(unlink));
        });
    }

    [AvaloniaTest]
    public async Task Only_audio_analyses_are_offered_for_a_sound_clip()
    {
        using TimelineTestHost host = await CreateClipHostAsync(DescribeSound());
        FAMenuFlyout menu = OpenMenu(host, 0, "audio-clip");

        // A sound clip has no picture to matte.
        Assert.That(ItemTexts(menu), Does.Contain(Strings.AutoSplitMenu)
            .And.Contain(Strings.EstimateBpmMenu)
            .And.Contain(Strings.ChangeToOriginalLength)
            .And.Not.Contain(Strings.TrackMatte));
    }

    [AvaloniaTest]
    public async Task Several_sounds_are_split_together_and_have_no_tempo_of_their_own()
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync("timeline-context-menu", MediaTime.FromSeconds(10),
            [DescribeSound(), DescribeSound(layer: 1)], theme: ThemeVariant.Dark);
        host.Window.Height = 880;
        host.Model.EditorContext.GetRequiredService<IEditorSelection>().SelectOnly(host.Scene.Children);
        host.Scene.Children.Single(element => element.ZIndex.Value == 0).IsLocked.Value = true;
        HeadlessTestHelpers.Render(5);

        // From a locked element too, as the other one can be split.
        foreach (int layer in new[] { 0, 1 })
        {
            FAMenuFlyout menu = OpenMenu(host, layer);
            Assert.That(ItemTexts(menu), Does.Contain(Strings.AutoSplitMenu).And.Not.Contain(Strings.EstimateBpmMenu));
            menu.Hide();
            HeadlessTestHelpers.Render(5);
        }
    }

    [AvaloniaTest]
    public async Task A_tempo_is_not_offered_for_a_video_clip()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "deinterlace-offset-tff.mp4");
        using TimelineTestHost host = await CreateClipHostAsync(new ElementDescription(
            MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 0,
            new ElementSource.EngineObject(() => new SourceVideo
            {
                Source = { Value = VideoSource.Open(path) },
            })));
        FAMenuFlyout menu = OpenMenu(host, 0, "video-clip");

        // A video without sound has no tempo to estimate.
        Assert.That(ItemTexts(menu), Does.Contain(Strings.AutoSplitMenu)
            .And.Contain(Strings.TrackMatte)
            .And.Not.Contain(Strings.EstimateBpmMenu));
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

        var border = host.View.GetVisualDescendants().OfType<ElementView>()
            .Single(view => ReferenceEquals(view.DataContext, lockedViewModel)).FindControl<Border>("border")!;
        FAMenuFlyout menu = OpenMenu(border);
        Assert.That(host.Model.SelectedElements.Select(item => item.Model), Is.EquivalentTo(new[] { locked, alsoLocked }));
        Assert.That(ItemTexts(menu), Does.Not.Contain(Strings.Duplicate));
        menu.Hide();

        host.Scene.Groups.Add([locked.Id.Value, editable.Id.Value]);
        HeadlessTestHelpers.Render(3);
        OpenMenu(border);
        Assert.That(host.Model.SelectedElements.Select(item => item.Model), Is.EquivalentTo(new[] { locked, alsoLocked }));

        HeadlessTestHelpers.Click(FindItem(menu, Strings.Duplicate), move: true);
        Assert.That(host.Scene.Children, Has.Count.EqualTo(4));
    }

    [AvaloniaTest]
    public async Task Empty_area_menu_groups_actions()
    {
        using TimelineTestHost host = await CreateHostAsync();
        FAMenuFlyout menu = OpenMenu(host.Timeline, "empty-area", new Point(600, 100));

        Assert.That(ItemTexts(menu), Is.EqualTo(new string?[]
        {
            Strings.AddElement, Strings.AddFromTemplate, Strings.AddHtmlComposition, Strings.AddAdjustmentLayer, Strings.Narration_Record, null,
            Strings.EditingMode, null,
            Strings.Paste, Strings.SetStartTime, Strings.SetEndTime, Strings.Gaps, Strings.BulkSelection, null,
            SettingsStrings.AutoAdjustSceneDuration, Strings.TimelineSnap, null,
            Strings.SceneSettings, null,
            Strings.BpmGrid, null,
            Strings.TimelineZoom,
        }));

        var gaps = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.Gaps);
        var closeGap = gaps.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.CloseGap);
        Assert.That(closeGap.InputGesture, Is.Null);
    }

    [AvaloniaTest]
    public async Task Scene_settings_ends_the_selection_and_brings_the_property_tab_forward()
    {
        using TimelineTestHost host = await CreateHostAsync();
        IEditorContext editor = host.Model.EditorContext;
        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        ElementPropertyTabViewModel tab = editor.FindToolTab<ElementPropertyTabViewModel>()!;
        selection.Select(host.Scene.Children[0]);
        Assert.That(tab.ScenePanel.Value, Is.Null);

        FAMenuFlyout menu = OpenMenu(host.Timeline, point: new Point(600, 100));
        HeadlessTestHelpers.Click(FindItem(menu, Strings.SceneSettings), move: true);
        Assert.Multiple(() =>
        {
            Assert.That(selection.SelectedElements, Is.Empty);
            Assert.That(tab.ScenePanel.Value, Is.Not.Null);
        });

        selection.Select(host.Scene.Children[0]);
        editor.OpenToolTab(new PreviewSettingsTabViewModel(editor));
        Assert.That(tab.IsSelected.Value, Is.False, "Another tool is in front.");
        TestShell.MainViewModel.MenuBar.ShowSceneSettings.Execute();
        Assert.Multiple(() =>
        {
            Assert.That(selection.SelectedObject.Value, Is.Null);
            Assert.That(tab.ScenePanel.Value, Is.Not.Null);
            Assert.That(tab.IsSelected.Value, Is.True);
        });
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

        MediaTime EditedFrame() => isStart
            ? host.Scene.Start.Value
            : host.Scene.FromWindowTime(host.Scene.Duration.Value) - SceneTimeRangeService.GetFrameDuration(host.Scene);
    }

    private static FAMenuFlyoutItem FindItem(FAMenuFlyout menu, string text)
        => menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == text);

    private static IEnumerable<string?> ItemTexts(FAMenuFlyout menu) => menu.Items.Cast<object>().Select(item => item switch
    {
        FAMenuFlyoutItem command => command.Text,
        FAMenuFlyoutSubItem submenu => submenu.Text,
        FAMenuFlyoutSeparator => null,
        _ => throw new InvalidOperationException($"Unexpected menu item type: {item.GetType().Name}"),
    });

    private static IEnumerable<string?> ItemsWithIcon(FAMenuFlyout menu) => menu.Items.Cast<object>().Select(item => item switch
    {
        FAMenuFlyoutItem { IconSource: not null } command => command.Text,
        FAMenuFlyoutSubItem { IconSource: not null } submenu => submenu.Text,
        _ => null,
    }).OfType<string>();

    private ElementDescription DescribeSound(int layer = 0)
        => new(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), layer,
            new ElementSource.EngineObject(() => new SourceSound { Source = { Value = SoundSource.Open(_sound) } }));

    private static async Task<TimelineTestHost> CreateHostAsync(int clipCount = 1)
    {
        var clips = Enumerable.Range(0, clipCount)
            .Select(layer => new ElementDescription(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), layer,
                new ElementSource.EngineObject(() => new RectShape())))
            .ToArray();
        var host = await TimelineTestHost.CreateAsync("timeline-context-menu", MediaTime.FromSeconds(10),
            clips, theme: ThemeVariant.Dark);
        host.Window.Height = 880;
        HeadlessTestHelpers.Render(5);
        return host;
    }

    private static async Task<TimelineTestHost> CreateClipHostAsync(ElementDescription clip)
    {
        var host = await TimelineTestHost.CreateAsync("timeline-context-menu", MediaTime.FromSeconds(10),
            [clip], theme: ThemeVariant.Dark);
        host.Window.Height = 880;
        HeadlessTestHelpers.Render(5);
        return host;
    }

    private static FAMenuFlyout OpenMenu(TimelineTestHost host, int layer, string? capture = null)
        => OpenMenu(host.View.GetVisualDescendants().OfType<ElementView>()
            .Single(view => ((ElementViewModel)view.DataContext!).Model.ZIndex.Value == layer).FindControl<Border>("border")!, capture);

    private static FAMenuFlyout OpenMenu(Control target, string? capture = null, Point? point = null)
    {
        var flyout = (FAMenuFlyout)target.ContextFlyout!;
        HeadlessTestHelpers.Click(target, point, MouseButton.Right, move: true, ticks: 5);
        Assert.That(flyout.IsOpen, Is.True);
        if (capture is not null)
            HeadlessCapture.SaveIfRequested(flyout.Popup.Child!, nameof(TimelineContextMenuTests), capture);
        return flyout;
    }
}
