using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Export;
using Beutl.ViewModels.Tools;

namespace Beutl.HeadlessUITests;

// The markers of the scene as the chapters of an export.
[TestFixture, NonParallelizable]
[SetUICulture("en-US")]
public sealed class ExportPanelChaptersTests
{
    [SetUp]
    public void SetUp() => Preferences.Default.Set("Export.Chapters", false);

    [AvaloniaTest]
    public async Task The_row_is_there_for_files_that_take_chapters_once_the_scene_has_markers()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("chapters-row");
        await harness.SelectAsync(ExportPurpose.YouTube);
        Assert.That(HasRow(), Is.False);

        harness.Scene.Markers.Add(new SceneMarker(MediaTime.Zero, "Intro"));
        await ReopenAsync(harness);
        Assert.That((HasRow(), Chosen(harness)), Is.EqualTo((true, ExportStrings.Chapters_None)));

        var shown = new Dictionary<ExportPurpose, bool>();
        foreach (ExportPurpose purpose in Enum.GetValues<ExportPurpose>().Where(purpose => purpose < ExportPurpose.Preset))
        {
            await harness.SelectAsync(purpose);
            shown[purpose] = HasRow();
        }

        Assert.That(shown.Where(item => item.Value).Select(item => item.Key), Is.EqualTo(new[] { ExportPurpose.Mp4, ExportPurpose.YouTube, ExportPurpose.Editing }));
        await harness.SelectAsync(ExportPurpose.Audio);
        await harness.ChooseAsync(ExportStrings.Format, "AAC");
        Assert.That(HasRow(), Is.True, "MP3 and WAV have no place for them");

        bool HasRow() => harness.Panel.Choices.Any(choice => choice.Name == ExportStrings.Chapters && choice.IsUsed.Value);
    }

    [AvaloniaTest]
    public async Task Markers_that_change_while_the_panel_is_open_reach_the_list_and_the_export()
    {
        Preferences.Default.Set("Export.Chapters", true);
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("chapters-edits", seconds: 60);
        await harness.SelectAsync(ExportPurpose.Mp4);
        var marker = new SceneMarker(MediaTime.Zero, "Intro");
        harness.Scene.Markers.Add(marker);
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Panel.Draft.Value!.ChapterMarkers.Value is not null, TimeSpan.FromSeconds(10), "The new marker is no chapter.");
        Assert.That(Rows(harness), Is.EqualTo(new[] { ("0:00", "Intro", true) }));

        marker.Name.Value = "Opening";
        marker.Time.Value = MediaTime.FromSeconds(5);
        await HeadlessTestHelpers.WaitUntilAsync(() => Rows(harness) is [("0:05", "Opening", true)], TimeSpan.FromSeconds(10), "The list has the old marker.");
    }

    [AvaloniaTest]
    public async Task What_the_user_chooses_is_remembered_for_the_next_export()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("chapters-choice", seconds: 60);
        harness.Scene.Markers.Add(new SceneMarker(MediaTime.Zero, "Intro"));
        harness.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(30), "Fix this"));
        harness.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(20), MarkerNames.GetDefault(2)));
        await harness.SelectAsync(ExportPurpose.Mp4);
        await harness.ChooseAsync(ExportStrings.Chapters, ExportStrings.Chapters_Markers);
        // By their times, and one that has only the name that Beutl gave it is no chapter by itself.
        Assert.That(Rows(harness), Is.EqualTo(new[] { ("0:00", "Intro", true), ("0:20", "Marker 3", false), ("0:30", "Fix this", true) }));

        ExportChaptersViewModel list = List(harness);
        list.Rows[2].IsChosen = false;
        list.Rows[1].IsChosen = true;
        harness.Panel.AddToQueue();
        var output = (OutputViewModel)harness.Panel.ActiveJobs.Single().Item.Context;
        Assert.That(output.ChapterMarkers.Value, Has.Count.EqualTo(2));

        // A panel that starts anew, as after Beutl was started again.
        using var next = new ExportPanelViewModel(harness.Editor);
        next.Toggle();
        next.Purposes.Single(item => item.Purpose == ExportPurpose.YouTube).Select();
        await next.Checking;
        var later = (ExportChaptersViewModel)next.Choices.Single(choice => choice.Name == ExportStrings.Chapters).Below!;
        Assert.That(later.Rows.Select(row => (row.Name, row.IsChosen)), Is.EqualTo(new[] { ("Intro", true), ("Marker 3", true), ("Fix this", false) }));
    }

    [AvaloniaTest]
    public async Task The_times_begin_with_the_range_and_a_missing_first_chapter_can_be_added()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("chapters-range", seconds: 100);
        foreach ((double at, string name) in new[] { (5d, "Before"), (30, "Two"), (50, "Three"), (58, "Four") })
            harness.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(at), name));
        await harness.SelectAsync(ExportPurpose.YouTube);
        await harness.ChooseAsync(ExportStrings.Chapters, ExportStrings.Chapters_Markers);
        harness.Panel.RangeStart.Value = 0.2;
        await harness.SettleAsync();
        Assert.That(Rows(harness).Select(row => (row.Time, row.Name)), Is.EqualTo(new[] { ("0:10", "Two"), ("0:30", "Three"), ("0:38", "Four") }));

        ExportNoticeViewModel notice = List(harness).Notice.Value!;
        Assert.That((notice.Text, notice.Action), Is.EqualTo((ExportStrings.Chapters_NoStart, ExportStrings.Chapters_AddStart)));
        notice.Act();
        Assert.That(harness.Scene.Markers[^1].Time.Value, Is.EqualTo(MediaTime.FromSeconds(20)));
        Assert.That(Rows(harness)[0], Is.EqualTo(("0:00", ExportStrings.Chapters_First, true)));
        // Eight seconds are less than what YouTube takes.
        Assert.That(List(harness).Notice.Value?.Text, Is.EqualTo(string.Format(ExportStrings.Chapters_TooShort, "Three", 10)));

        // Other players have no such rules.
        await harness.SelectAsync(ExportPurpose.Mp4);
        Assert.That((Rows(harness).Length, List(harness).Notice.Value), Is.EqualTo((4, (ExportNoticeViewModel?)null)));
    }

    [AvaloniaTest]
    public async Task An_export_whose_file_takes_no_chapters_is_done_and_says_so()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("chapters-missing");
        harness.Scene.Markers.Add(new SceneMarker(MediaTime.Zero, "Intro"));
        await harness.SelectAsync(ExportPurpose.Audio);
        await harness.ChooseAsync(ExportStrings.Format, "AAC");
        await harness.ChooseAsync(ExportStrings.Chapters, ExportStrings.Chapters_Markers);
        using var notices = new NotificationCapture(TestShell.Notifications);
        // What the encoder of the test writes is no such file.
        harness.Panel.Export();
        await harness.WaitUntilIdleAsync();

        await harness.OpenPanelAsync();
        ExportJobViewModel job = harness.Panel.LastJob.Value!;
        Assert.That((job.Item.Result?.End, job.HasChapters.Value), Is.EqualTo((OutputEnd.Finished, false)));
        Assert.That(notices.All.Select(notice => notice.Message), Does.Contain(ExportStrings.Chapters_NotAdded));
    }

    private static async Task ReopenAsync(ExportPanelHarness harness)
    {
        harness.Panel.Close();
        await harness.OpenPanelAsync();
    }

    private static string Chosen(ExportPanelHarness harness)
        => harness.Panel.Choices.Single(choice => choice.Name == ExportStrings.Chapters).Options.Single(option => option.IsSelected.Value).Text;

    private static ExportChaptersViewModel List(ExportPanelHarness harness)
        => (ExportChaptersViewModel)harness.Panel.Choices.Single(choice => choice.Name == ExportStrings.Chapters).Below!;

    private static (string Time, string Name, bool IsChosen)[] Rows(ExportPanelHarness harness)
        => [.. List(harness).Rows.Select(row => (row.Time, row.Name, row.IsChosen))];
}
