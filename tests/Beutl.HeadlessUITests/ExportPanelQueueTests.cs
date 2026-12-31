using System.Reactive.Disposables;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.OutputTab;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.Threading;
using Beutl.ViewModels;
using Beutl.ViewModels.Export;
using Beutl.ViewModels.Tools;
using Reactive.Bindings;
using AvaBitmap = Avalonia.Media.Imaging.Bitmap;

namespace Beutl.HeadlessUITests;

// The exports of a scene in the panel (#6191): the queue, what comes of each, and the button in the title bar.
[TestFixture, NonParallelizable]
[SetUICulture("en-US")]
public sealed class ExportPanelQueueTests
{
    [AvaloniaTest]
    public async Task An_export_closes_the_panel_and_the_button_tells_how_far_it_is_and_what_came_of_it()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-export");
        ExportPanelViewModel panel = harness.Panel;
        TaskCompletionSource release = harness.Hold();
        await harness.NameSoundAsync("song.mp3");
        Assert.That((panel.ButtonState.Value, panel.ButtonText.Value), Is.EqualTo((ExportButtonState.Idle, ExportStrings.Title)));

        panel.Export();
        await harness.WaitUntilHalfWayAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(panel.IsOpen.Value, Is.False);
            Assert.That(panel.ButtonState.Value, Is.EqualTo(ExportButtonState.Running));
            Assert.That(panel.ButtonText.Value, Does.StartWith(ExportFormat.Percent(0.5)));
        }

        // The queue is what there is to see meanwhile.
        panel.Toggle();
        Assert.That((panel.Page.Value, panel.ActiveJobs.Single().Title.Value), Is.EqualTo((ExportPage.Queue, "song.mp3")));
        panel.Close();

        release.SetResult();
        await harness.WaitUntilIdleAsync();
        Assert.That((panel.ButtonState.Value, panel.ButtonText.Value), Is.EqualTo((ExportButtonState.Completed, ExportStrings.Completed)));

        await harness.OpenPanelAsync();
        ExportJobViewModel job = panel.LastJob.Value!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(panel.Page.Value, Is.EqualTo(ExportPage.Result));
            Assert.That((job.IsCompleted.Value, job.HasFile.Value, job.HasPicture.Value), Is.EqualTo((true, true, false)));
            Assert.That(job.Facts.Value, Is.EqualTo($"1 KB · {ExportFormat.Time(job.Item.Result!.Took)} · {Path.GetFileName(harness.Folder)}"));
            Assert.That(job.Item.Result?.File, Is.EqualTo(harness.PathOf("song.mp3")));
            Assert.That(File.Exists(harness.PathOf("song.mp3")), Is.True);
        }

        // The user has seen it.
        panel.Close();
        Assert.That(panel.ButtonState.Value, Is.EqualTo(ExportButtonState.Idle));
        await harness.OpenPanelAsync();
        Assert.That(panel.Page.Value, Is.EqualTo(ExportPage.Export));

        harness.Hold();
        panel.Export();
        Assert.That((panel.ButtonState.Value, panel.ButtonRatio.Value), Is.EqualTo((ExportButtonState.Running, 0d)));
    }

    [AvaloniaTest]
    public async Task Exports_wait_in_the_queue_until_all_are_exported()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-all");
        ExportPanelViewModel panel = harness.Panel;
        await harness.AddSoundAsync("a.mp3");
        await harness.AddSoundAsync("b.wav");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(panel.Page.Value, Is.EqualTo(ExportPage.Queue));
            Assert.That(Titles(panel.ActiveJobs), Is.EqualTo(new[] { "a.mp3", "b.wav" }));
            Assert.That(panel.ActiveJobs.Select(job => job.Status.Value), Is.All.EqualTo(ExportStrings.Waiting));
            Assert.That(harness.Encoder.Encoded, Is.Empty);
            Assert.That(panel.ExportAllText.Value, Is.EqualTo(ExportStrings.ExportAll));
        }

        panel.ExportAll();
        await harness.WaitUntilIdleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Encoder.Encoded.Select(file => file.File), Is.EqualTo(new[] { "a.mp3", "b.wav" }));
            // The last one is what the user wants to see.
            Assert.That(Titles(panel.PastJobs), Is.EqualTo(new[] { "b.wav", "a.mp3" }));
            Assert.That(panel.HasActiveJobs.Value, Is.False);
            // They ended before the user's eyes.
            Assert.That(panel.ButtonState.Value, Is.EqualTo(ExportButtonState.Idle));
            Assert.That(panel.ExportAllText.Value, Is.EqualTo(ExportStrings.ExportAllAgain));
        }

        // Those that are done stay out of it while there are new ones.
        await harness.AddSoundAsync("c.mp3");
        panel.ExportAll();
        await harness.WaitUntilIdleAsync();
        Assert.That(harness.Encoder.Encoded.Select(file => file.File), Is.EqualTo(new[] { "a.mp3", "b.wav", "c.mp3" }));
        panel.ExportAll();
        await harness.WaitUntilIdleAsync();
        Assert.That(harness.Encoder.Encoded, Has.Count.EqualTo(6));
    }

    [AvaloniaTest]
    public async Task An_export_to_the_same_file_takes_the_place_of_the_one_before()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-same");
        await harness.AddSoundAsync("a.mp3");
        await harness.AddSoundAsync("b.mp3");
        OutputProfileItem before = harness.Panel.ActiveJobs[0].Item;

        await harness.AddSoundAsync("a.mp3");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Titles(harness.Panel.ActiveJobs), Is.EqualTo(new[] { "a.mp3", "b.mp3" }));
            Assert.That(harness.Panel.ActiveJobs[0].Item, Is.Not.SameAs(before));
        }
    }

    // As on a disk that is full. The files may go to another one.
    [AvaloniaTest]
    public async Task A_queue_that_cannot_be_saved_goes_on()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-unsaved");
        using var notes = new NotificationCapture(TestShell.Notifications);
        Directory.CreateDirectory(Path.Combine(TestShell.ProjectRoot(harness.Editor), Beutl.Editor.EditorConstants.BeutlFolder, "output-profile.json"));
        await harness.AddSoundAsync("a.mp3");
        await harness.AddSoundAsync("b.mp3");

        harness.Panel.ExportAll();
        await harness.WaitUntilIdleAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Encoder.Encoded.Select(file => file.File), Is.EqualTo(new[] { "a.mp3", "b.mp3" }));
            Assert.That(harness.Panel.PastJobs.Select(job => job.IsCompleted.Value), Is.EqualTo(new[] { true, true }));
            Assert.That(notes.All.Select(note => note.Title), Does.Contain(ExportStrings.Title));
        }
    }

    [AvaloniaTest]
    public async Task Exports_that_wait_get_names_of_their_own()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-names");
        ExportPanelViewModel panel = harness.Panel;
        await harness.SelectAsync(ExportPurpose.Audio);
        panel.AddToQueue();
        panel.ShowExport();
        await harness.ChooseAsync(ExportStrings.Format, "AAC");
        Assert.That(panel.FileName.Value, Is.EqualTo("queue-names.m4a"));
        await harness.ChooseAsync(ExportStrings.Format, "MP3");
        panel.RangeEnd.Value = 0.5;
        await harness.SettleAsync();
        Assert.That(panel.Notices, Is.Empty);
        panel.AddToQueue();
        Assert.That(Titles(panel.ActiveJobs), Is.EqualTo(new[] { "queue-names.mp3", "queue-names 2.mp3" }));

        panel.ExportAll();
        await harness.WaitUntilIdleAsync();
        panel.Close();
        await harness.OpenPanelAsync();

        // Nothing waits any more, and the user may want to replace what was exported.
        Assert.That((panel.FileName.Value, harness.Notices.Single()), Is.EqualTo(("queue-names.mp3", ExportStrings.SameName)));
    }

    [AvaloniaTest]
    public async Task The_settings_of_an_entry_come_back_and_the_next_export_takes_its_place()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-edit");
        ExportPanelViewModel panel = harness.Panel;
        await harness.SelectAsync(ExportPurpose.Vertical);
        await harness.ChooseAsync(ExportStrings.AspectRatio, "4:5");
        await harness.ChooseAsync(ExportStrings.SizeAdjustment, ExportStrings.ShowAll);
        harness.Audio.Channels.Value = 1;
        panel.RangeStart.Value = 0.5;
        panel.FileName.Value = "first.mp4";
        await harness.SettleAsync();
        panel.AddToQueue();
        await harness.AddSoundAsync("second.mp3");
        panel.ResetRange();

        panel.ActiveJobs.Single(job => job.Title.Value == "first.mp4").Edit();
        await harness.SettleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((panel.Page.Value, panel.Purpose.Value, panel.FileName.Value), Is.EqualTo((ExportPage.Export, ExportPurpose.Vertical, "first.mp4")));
            Assert.That(harness.Video.DestinationSize.Value, Is.EqualTo(new PixelSize(1080, 1350)));
            Assert.That(panel.Choices.Select(choice => choice.Options.SingleOrDefault(option => option.IsSelected.Value)?.Text),
                Is.EqualTo(new[] { "4:5", ExportStrings.ShowAll, ExportStrings.Standard, ExportStrings.Loudness_Unchanged }));
            Assert.That(harness.Audio.Channels.Value, Is.EqualTo(1), "What was set in the details comes back too.");
            Assert.That((panel.RangeStart.Value, panel.RangeEnd.Value), Is.EqualTo((0.5, 1d)));
        }

        panel.FileName.Value = "renamed.mp4";
        await harness.SettleAsync();
        panel.AddToQueue();
        Assert.That(Titles(panel.ActiveJobs), Is.EqualTo(new[] { "renamed.mp4", "second.mp3" }));

        // Closing the panel is how to leave the entry as it is.
        panel.ActiveJobs[1].Edit();
        panel.Close();
        await harness.OpenPanelAsync();
        await harness.AddSoundAsync("third.mp3");
        Assert.That(Titles(panel.ActiveJobs), Is.EqualTo(new[] { "renamed.mp4", "second.mp3", "third.mp3" }));
    }

    [AvaloniaTest]
    public async Task An_entry_that_is_changed_while_it_waits_keeps_its_turn()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-edit-waiting");
        TaskCompletionSource release = harness.Hold();
        foreach (string file in new[] { "a.mp3", "b.mp3", "c.mp3" }) await harness.AddSoundAsync(file);
        harness.Panel.ExportAll();
        await harness.WaitUntilHalfWayAsync();

        harness.Panel.ActiveJobs[1].Edit();
        harness.Panel.FileName.Value = "changed.mp3";
        await harness.SettleAsync();
        harness.Panel.AddToQueue();
        Assert.That(harness.Panel.ActiveJobs.Select(job => (job.Title.Value, job.State)), Is.EqualTo(new[]
        {
            ("a.mp3", ExportJobState.Running), ("changed.mp3", ExportJobState.Waiting), ("c.mp3", ExportJobState.Waiting),
        }));

        release.SetResult();
        await harness.WaitUntilIdleAsync();
        Assert.That(harness.Encoder.Encoded.Select(file => file.File), Is.EqualTo(new[] { "a.mp3", "changed.mp3", "c.mp3" }));
    }

    [AvaloniaTest]
    public async Task An_entry_whose_preset_is_gone_fits_its_picture_as_before()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-preset-gone");
        await harness.SelectAsync(ExportPurpose.Vertical);
        await harness.ChooseAsync(ExportStrings.AspectRatio, "4:5");
        await harness.ChooseAsync(ExportStrings.SizeAdjustment, ExportStrings.ShowAll);
        harness.Panel.SavePreset("Tall");
        await harness.SettleAsync();
        harness.Panel.AddToQueue();
        harness.Panel.DeletePreset();

        harness.Panel.ActiveJobs.Single().Edit();
        await harness.SettleAsync();

        Assert.That((harness.Panel.Purpose.Value, harness.Panel.Draft.Value.FrameFit.Value, harness.Video.DestinationSize.Value),
            Is.EqualTo((ExportPurpose.Vertical, FrameFitMode.BlurredBackground, new PixelSize(1080, 1350))));
    }

    // An option can be gone in another version, or the file edited by hand.
    [AvaloniaTest]
    public async Task An_entry_with_options_that_there_are_not_opens_with_the_usual_ones()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-options");
        await harness.AddSoundAsync("a.mp3");
        var output = (OutputViewModel)harness.Panel.ActiveJobs.Single().Item.Context;
        output.PanelState!["Options"] = new JsonObject { ["Type"] = 9, ["Quality"] = -1, ["Size"] = "large" };

        harness.Panel.ActiveJobs.Single().Edit();
        await harness.SettleAsync();

        Assert.That(harness.Panel.Choices.Select(choice => choice.Options.SingleOrDefault(option => option.IsSelected.Value)?.Text),
            Is.EqualTo(new[] { "MP3", ExportStrings.Standard, ExportStrings.Loudness_Unchanged, ExportStrings.Chapters_None }));
    }

    [AvaloniaTest]
    public async Task An_entry_that_waits_can_be_taken_out_and_one_that_runs_stopped()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-stop");
        ExportPanelViewModel panel = harness.Panel;
        harness.Hold();
        foreach (string file in new[] { "a.mp3", "b.mp3", "c.mp3" }) await harness.AddSoundAsync(file);
        panel.ExportAll();
        await harness.WaitUntilHalfWayAsync();
        Assert.That(panel.ActiveJobs.Select(job => job.State), Is.EqualTo(new[] { ExportJobState.Running, ExportJobState.Waiting, ExportJobState.Waiting }));

        panel.ActiveJobs[1].Stop();
        Assert.That(Titles(panel.ActiveJobs), Is.EqualTo(new[] { "a.mp3", "c.mp3" }));
        panel.Close();
        panel.StopAll();
        await harness.WaitUntilIdleAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((Titles(panel.ActiveJobs), Titles(panel.PastJobs)), Is.EqualTo((new[] { "c.mp3" }, new[] { "a.mp3" })));
            Assert.That((panel.PastJobs[0].Status.Value, panel.PastJobs[0].CanRetry.Value), Is.EqualTo((ExportStrings.Stopped, true)));
            Assert.That(panel.ButtonState.Value, Is.EqualTo(ExportButtonState.Idle), "The user stopped it, so there is nothing to tell.");
            Assert.That(harness.Encoder.Encoded, Is.Empty);
        }

        panel.PastJobs[0].Remove();
        panel.ActiveJobs[0].Remove();
        Assert.That((panel.HasActiveJobs.Value, panel.HasPastJobs.Value, panel.IsQueueEmpty.Value), Is.EqualTo((false, false, true)));
    }

    [AvaloniaTest]
    public async Task An_export_that_fails_says_why_and_can_be_tried_again()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-fail");
        ExportPanelViewModel panel = harness.Panel;
        harness.Encoder.Failure = new InvalidOperationException("The encoder broke.");
        await harness.NameSoundAsync("a.mp3");
        panel.Export();
        await harness.WaitUntilIdleAsync();
        Assert.That((panel.ButtonState.Value, panel.ButtonText.Value), Is.EqualTo((ExportButtonState.Failed, ExportStrings.Failed)));

        await harness.OpenPanelAsync();
        ExportJobViewModel job = panel.LastJob.Value!;
        Assert.That((panel.Page.Value, job.IsFailed.Value, job.IsFolderAtFault.Value, job.Status.Value, job.Detail.Value),
            Is.EqualTo((ExportPage.Result, true, false, "The encoder broke.", (string?)null)));

        harness.Encoder.Failure = null;
        job.Export();
        await harness.WaitUntilIdleAsync();
        Assert.That((panel.IsOpen.Value, panel.ButtonState.Value, panel.PastJobs.Single().IsCompleted.Value), Is.EqualTo((false, ExportButtonState.Completed, true)));
    }

    // A folder that cannot be written is told in words, with what the system said below them, and another folder helps.
    [AvaloniaTest]
    public async Task An_export_that_fails_over_its_folder_goes_on_in_another_one()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-folder");
        ExportPanelViewModel panel = harness.Panel;
        harness.Encoder.Failure = new UnauthorizedAccessException("Access to the path is denied.");
        await harness.NameSoundAsync("a.mp3");
        panel.Export();
        await harness.WaitUntilIdleAsync();
        ExportJobViewModel job = panel.PastJobs.Single();
        Assert.That((job.IsFolderAtFault.Value, job.Status.Value, job.Detail.Value), Is.EqualTo((true, ExportStrings.Failure_Denied, "Access to the path is denied.")));

        harness.Encoder.Failure = null;
        string other = Directory.CreateDirectory(harness.PathOf("other")).FullName;
        panel.ExportTo(job.Item, other);
        await harness.WaitUntilIdleAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(other, "a.mp3")), Is.True);
            Assert.That(panel.PastJobs.Single().IsCompleted.Value, Is.True);
            Assert.That(panel.Folder.Value, Is.EqualTo(other), "The next export goes there too.");
        }
    }

    [AvaloniaTest]
    public async Task Several_results_show_in_the_queue()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-several");
        ExportPanelViewModel panel = harness.Panel;
        await harness.AddSoundAsync("a.mp3");
        await harness.AddSoundAsync("b.mp3");
        panel.ExportAll();
        panel.Close();
        await harness.WaitUntilIdleAsync();
        Assert.That(panel.ButtonState.Value, Is.EqualTo(ExportButtonState.Completed));

        await harness.OpenPanelAsync();

        Assert.That((panel.Page.Value, panel.PastJobs.Count), Is.EqualTo((ExportPage.Queue, 2)));
    }

    // The estimate of the bit rate can be too low for what the scene shows.
    [AvaloniaTest]
    public async Task A_file_above_the_limit_is_encoded_again_with_a_lower_bit_rate()
    {
        TestGpu.RequireAnyDevice();
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-limit", 160, 90, seconds: 10);
        await harness.SelectAsync(ExportPurpose.Discord);
        await harness.ChooseAsync(ExportStrings.SizeLimit, "20 MB");
        // A quarter more than the bit rate says.
        harness.Encoder.Length = video => (int)(video.Bitrate.Value / 8d * 10 * 1.25);
        harness.Panel.FileName.Value = "clip.mp4";
        await harness.SettleAsync();

        harness.Panel.Export();
        await harness.WaitUntilIdleAsync();

        long bytes = new FileInfo(harness.PathOf("clip.mp4")).Length;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bytes, Is.LessThanOrEqualTo(20 * 1024 * 1024).And.GreaterThan(15 * 1024 * 1024));
            Assert.That(harness.Encoder.Encoded.Count, Is.InRange(2, 4));
            Assert.That(harness.Encoder.Encoded.Select(file => file.Bitrate), Is.Ordered.Descending);
            Assert.That(harness.Panel.PastJobs.Single().IsCompleted.Value, Is.True);
        }
    }

    [AvaloniaTest]
    public async Task A_file_that_never_fits_fails_and_leaves_the_one_before_alone()
    {
        TestGpu.RequireAnyDevice();
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-never", 160, 90, seconds: 1);
        await harness.SelectAsync(ExportPurpose.Discord);
        await harness.ChooseAsync(ExportStrings.SizeLimit, "20 MB");
        File.WriteAllText(harness.PathOf("clip.mp4"), "before");
        harness.Encoder.Length = _ => 21 * 1024 * 1024;
        harness.Panel.FileName.Value = "clip.mp4";
        await harness.SettleAsync();

        harness.Panel.Export();
        await harness.WaitUntilIdleAsync();

        ExportJobViewModel job = harness.Panel.PastJobs.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((job.IsFailed.Value, job.Status.Value), Is.EqualTo((true, string.Format(ExportStrings.Failure_AboveLimit, "20 MB"))));
            Assert.That(File.ReadAllText(harness.PathOf("clip.mp4")), Is.EqualTo("before"));
        }
    }

    [AvaloniaTest]
    public async Task The_queue_is_there_again_when_the_scene_is_opened_again()
    {
        using (ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-reopen"))
        {
            await harness.AddSoundAsync("done.mp3");
            harness.Panel.ExportAll();
            await harness.WaitUntilIdleAsync();
            await harness.AddSoundAsync("added.wav");
            await harness.Editor.SaveAsync();

            EditViewModel editor = await TestShell.ReopenAsync(FindProject(harness));
            ExportPanelViewModel panel = editor.ExportPanel;
            panel.Toggle();
            await panel.Checking;

            using (Assert.EnterMultipleScope())
            {
                Assert.That((Titles(panel.ActiveJobs), Titles(panel.PastJobs)), Is.EqualTo((new[] { "added.wav" }, new[] { "done.mp3" })));
                Assert.That(panel.PastJobs[0].Item.Result?.File, Does.EndWith("done.mp3"));
                Assert.That(panel.Page.Value, Is.EqualTo(ExportPage.Export));
            }
        }
    }

    // The pictures of the entries that were read from the file are drawn one after another.
    [AvaloniaTest]
    public async Task No_picture_of_the_queue_is_drawn_once_its_scene_has_closed()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-drawing");
        foreach (string file in new[] { "a.mp4", "b.mp4" })
        {
            harness.Panel.ShowExport();
            harness.Panel.FileName.Value = file;
            await harness.SettleAsync();
            harness.Panel.AddToQueue();
        }

        await harness.Editor.SaveAsync();
        EditViewModel editor = await TestShell.ReopenAsync(FindProject(harness));
        ExportPanelViewModel panel = editor.ExportPanel;
        panel.Toggle();
        panel.ShowQueue();
        ExportJobViewModel[] jobs = [.. panel.ActiveJobs];
        Assert.That(jobs.Select(job => job.IsDrawn), Is.EqualTo(new[] { true, false }));

        panel.Dispose();
        await RenderThread.Dispatcher.InvokeAsync(() => { });
        HeadlessTestHelpers.Settle();

        Assert.That(jobs.Select(job => job.IsDrawn), Is.EqualTo(new[] { true, false }));
    }

    // The picture is drawn anew after a change, and an entry that was added meanwhile kept the one from before (#6345).
    [AvaloniaTest]
    public async Task An_entry_added_while_the_picture_is_drawn_gets_the_new_one()
    {
        TestGpu.RequireAnyDevice();
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-picture", 160, 90);
        ExportPanelViewModel panel = harness.Panel;
        await HeadlessTestHelpers.WaitUntilAsync(() => panel.Thumbnail.Image.Value is not null, TestLimits.Hang, "No picture shows.");
        var shown = (AvaBitmap)panel.Thumbnail.Image.Value!;

        panel.AddToQueue();
        ExportJobViewModel first = panel.ActiveJobs.Single();
        Assert.That(first.Image.Value, Is.SameAs(shown), "One that is up to date is there at once.");

        panel.ShowExport();
        ExportJobViewModel second;
        using (HoldRenderThread())
        {
            TypeSize(panel, "90 × 160");
            Assert.That(panel.Thumbnail.Take(), Is.Null, "While it is drawn.");
            TypeSize(panel, "100 × 100");
            Assert.That(panel.Thumbnail.Take(), Is.Null, "While it waits.");
            panel.AddToQueue();
            second = panel.ActiveJobs[^1];
            Assert.That(second.Image.Value, Is.Null);
        }

        await HeadlessTestHelpers.WaitUntilAsync(
            () => second.Image.Value is { Size: { Width: 100, Height: 100 } }, TestLimits.Hang, "The entry has no picture of its shape.");
        // The first entry keeps its own.
        Assert.That((first.Image.Value, shown.PixelSize), Is.EqualTo((shown, new Avalonia.PixelSize(160, 90))));
    }

    // For sound alone the panel shows no picture and asks for none, also where the name makes the file a video (#6345).
    [AvaloniaTest]
    public async Task A_hidden_picture_is_never_given_to_a_video_entry([Values("add", "export", "replace")] string action)
    {
        TestGpu.RequireAnyDevice();
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("hidden-picture", 160, 90, filled: 5);
        ExportPanelViewModel panel = harness.Panel;
        // Taken, so that it is still whole when it is compared with.
        await HeadlessTestHelpers.WaitUntilAsync(() => panel.Thumbnail.Take() is not null, TestLimits.Hang);
        var before = panel.Thumbnail.Image.Value!;
        if (action == "replace")
        {
            panel.FileName.Value = "movie.mp4";
            panel.AddToQueue();
            panel.ShowExport();
        }

        await harness.SelectAsync(ExportPurpose.Audio);
        panel.FileName.Value = "movie.mp4";
        panel.RangeStart.Value = 0.75;
        await harness.SettleAsync();
        Assert.That(panel.ShowsPicture.Value, Is.False);
        if (action == "export")
        {
            panel.Export();
            await harness.WaitUntilIdleAsync();
            await harness.OpenPanelAsync();
            panel.ShowQueue();
        }
        else panel.AddToQueue();

        ExportJobViewModel job = panel.ActiveJobs.Concat(panel.PastJobs).Single();
        Assert.That(job.HasPicture.Value, Is.True);
        await HeadlessTestHelpers.WaitUntilAsync(() => job.Image.Value is not null, TestLimits.Hang);
        Assert.That(Pixels(job.Image.Value!), Is.Not.EqualTo(Pixels(before)));
    }

    // Whatever was changed just before, an entry has the picture of what it exports, added to the queue or exported at once.
    [AvaloniaTest]
    public async Task An_entry_has_the_picture_of_what_it_exports()
    {
        TestGpu.RequireAnyDevice();
        // The rectangle fills the first half, so that a part that starts in the second shows nothing of it.
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-pictures", 160, 90, filled: 5);
        ExportPanelViewModel panel = harness.Panel;
        await HeadlessTestHelpers.WaitUntilAsync(() => panel.Thumbnail.Image.Value is not null, TestLimits.Hang, "No picture shows.");
        byte[] whole = Pixels(panel.Thumbnail.Image.Value!);
        (string Name, Action Change)[] changes =
        [
            ("another shape", () => TypeSize(panel, "100 × 100")),
            ("a later part", () => panel.RangeStart.Value = 0.75),
            ("another shape and part", () =>
            {
                TypeSize(panel, "90 × 160");
                panel.RangeStart.Value = 0.6;
            }),
            ("cropped", () => ChooseVertical(panel, "9:16", ExportStrings.Crop)),
            ("over a blurred background", () => ChooseVertical(panel, "4:5", ExportStrings.ShowAll)),
            ("square", () => ChooseVertical(panel, "1:1", ExportStrings.Crop)),
        ];

        foreach ((string name, Action change) in changes)
            foreach (bool exportsAtOnce in new[] { false, true })
            {
                string which = $"{name}, {(exportsAtOnce ? "exported" : "added")}";
                // Back to the whole scene in its own shape.
                panel.ShowExport();
                await harness.SelectAsync(ExportPurpose.Mp4);
                TypeSize(panel, "160 × 90");
                panel.ResetRange();
                await WaitForLastPictureAsync(picture => picture.SequenceEqual(whole), which);
                await harness.SettleAsync();

                using (HoldRenderThread())
                {
                    change();
                    panel.FileName.Value = "clip.mp4";
                    if (exportsAtOnce) panel.Export();
                    else panel.AddToQueue();
                }

                // The panel closes on an export, and the entry shows when it opens again.
                if (exportsAtOnce)
                {
                    await harness.WaitUntilIdleAsync();
                    await harness.OpenPanelAsync();
                }

                // It takes the place of the one before, and has what the panel shows for those settings.
                ExportJobViewModel job = panel.ActiveJobs.Concat(panel.PastJobs).Single();
                byte[] shown = await WaitForLastPictureAsync(picture => !picture.SequenceEqual(whole), which);
                await HeadlessTestHelpers.WaitUntilAsync(() => job.Image.Value is not null, TestLimits.Hang, which);
                Assert.That(Pixels(job.Image.Value!), Is.EqualTo(shown), which);
            }

        // Until the picture that shows is the one that was asked for last, and is such a one.
        async Task<byte[]> WaitForLastPictureAsync(Func<byte[], bool> isSuch, string which)
        {
            byte[] last = [];
            await HeadlessTestHelpers.WaitUntilAsync(
                () => panel.Thumbnail.Take() is { } picture && isSuch(last = Pixels(picture)), TestLimits.Hang, which);
            return last;
        }
    }

    // An export goes on when its scene closes.
    [AvaloniaTest]
    public async Task What_came_of_an_export_is_saved_after_its_scene_has_closed()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-closed");
        TaskCompletionSource release = harness.Hold();
        string queue = Path.Combine(TestShell.ProjectRoot(harness.Editor), ".beutl", "output-profile.json");
        await harness.AddSoundAsync("a.mp3");
        await harness.AddSoundAsync("b.mp3");
        harness.Panel.ExportAll();
        await harness.WaitUntilHalfWayAsync();
        Assert.That(TestShell.MainViewModel.Status.HasRunningOutputs.Value, Is.False, "The panel shows it.");

        await TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!, saveChanges: true);
        Assert.That(TestShell.MainViewModel.Status.HasRunningOutputs.Value, Is.True, "It can still be stopped.");
        release.SetResult();
        await HeadlessTestHelpers.WaitUntilAsync(() => ReadEnds(queue)[0] is not null, TestLimits.Hang);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadEnds(queue), Is.EqualTo(new[] { "Finished", null }));
            Assert.That(harness.Encoder.Encoded.Select(file => file.File), Is.EqualTo(new[] { "a.mp3" }), "The one behind it waits for the user.");
        }
    }

    // The profiles of the Output tab became entries that have not been exported.
    [AvaloniaTest]
    public async Task The_profiles_of_an_earlier_version_are_entries_of_the_queue()
    {
        (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("queue-profiles", duration: MediaTime.FromSeconds(1));
        using ExportPanelHarness harness = ExportPanelHarness.Attach(editor);
        string folder = Directory.CreateDirectory(Path.Combine(TestShell.ProjectRoot(editor), ".beutl")).FullName;
        string extension = OutputProfileItem.ToJson(new OutputProfileItem(new OutputViewModel(editor), editor, editor.Workspace))["Extension"]!.GetValue<string>();
        var context = new JsonObject
        {
            ["Name"] = "Upload",
            ["DestinationFile"] = harness.PathOf("old.mp3"),
            ["SelectedEncoder"] = TypeFormat.ToString(typeof(PanelEncoder)),
            ["AudioSettings"] = new JsonObject { ["SampleRate"] = 22050 },
            ["SupersampleFactor"] = 2,
        };
        File.WriteAllText(Path.Combine(folder, "output-profile.json"), new JsonArray(
            new JsonObject { ["Extension"] = extension, ["ObjectId"] = scene.Id.Value, ["Context"] = context, ["IsChecked"] = true }).ToJsonString());

        await harness.OpenPanelAsync();
        harness.Panel.ShowQueue();
        ExportJobViewModel job = harness.Panel.ActiveJobs.Single();
        var output = (OutputViewModel)job.Item.Context;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((job.Title.Value, job.State), Is.EqualTo(("old.mp3", ExportJobState.Added)));
            Assert.That((output.Controller.Value!.AudioSettings.SampleRate.Value, output.SupersampleFactor.Value), Is.EqualTo((22050, 2)));
            Assert.That(harness.Panel.ButtonState.Value, Is.EqualTo(ExportButtonState.Idle));
        }

        harness.Panel.ExportAll();
        await harness.WaitUntilIdleAsync();
        Assert.That(File.Exists(harness.PathOf("old.mp3")), Is.True);

        // Its file tells what it is for, and all that it was set to comes with it.
        harness.Panel.PastJobs.Single().Edit();
        await harness.SettleAsync();
        Assert.That((harness.Panel.Purpose.Value, harness.Panel.FileName.Value, harness.Audio.SampleRate.Value, harness.Panel.Draft.Value.SupersampleFactor.Value),
            Is.EqualTo((ExportPurpose.Audio, "old.mp3", 22050, 2)));
    }

    // The purposes have no ending for it, and FFmpeg writes it.
    [AvaloniaTest]
    public async Task A_file_with_another_ending_keeps_it_when_its_settings_open()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-ending");
        harness.Panel.FileName.Value = "clip.mkv";
        await harness.SettleAsync();
        Assert.That(harness.Panel.CanExport.Value, Is.True);
        harness.Panel.AddToQueue();
        await harness.SelectAsync(ExportPurpose.Gif);

        harness.Panel.ActiveJobs.Single().Edit();
        await harness.SettleAsync();

        Assert.That((harness.Panel.FileName.Value, Path.GetFileName(harness.Panel.Draft.Value.DestinationFile.Value), harness.Panel.Purpose.Value),
            Is.EqualTo(("clip.mkv", "clip.mkv", ExportPurpose.Mp4)));
    }

    [AvaloniaTest]
    public async Task Exports_of_other_scenes_and_of_agents_show_beside_the_queue()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-others");
        ExportPanelViewModel panel = harness.Panel;
        var first = new OtherRun("next.scene - trailer.mp4", 0.4);
        var second = new OtherRun("clip.mp4", 0.8);
        using IDisposable one = harness.Editor.Workspace.TrackRunningOutput(first);
        using IDisposable two = harness.Editor.Workspace.TrackRunningOutput(second);
        HeadlessTestHelpers.Settle();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(panel.Others.Select(other => other.Title), Is.EqualTo(new[] { "next.scene - trailer.mp4", "clip.mp4" }));
            Assert.That((panel.ButtonState.Value, panel.ButtonText.Value), Is.EqualTo((ExportButtonState.Running, ExportFormat.Percent(0.6))));
            Assert.That(panel.IsQueueEmpty.Value, Is.False);
            Assert.That(panel.ActiveJobs, Is.Empty);
        }

        panel.Others[1].Stop();
        Assert.That((first.Stops, second.Stops), Is.EqualTo((0, 1)));
        one.Dispose();
        two.Dispose();
        HeadlessTestHelpers.Settle();
        Assert.That((panel.Others.Count, panel.ButtonState.Value), Is.EqualTo((0, ExportButtonState.Idle)));
    }

    // The first export of a scene tells how long the next ones take.
    [AvaloniaTest]
    public async Task The_time_of_an_export_is_known_from_the_one_before()
    {
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("queue-time");
        TaskCompletionSource release = harness.Hold();
        await harness.NameSoundAsync("a.mp3");
        Assert.That(harness.Panel.TimeText.Value, Is.Empty);
        harness.Panel.Export();
        await Task.Delay(1200);
        release.SetResult();
        await harness.WaitUntilIdleAsync();

        await harness.OpenPanelAsync();
        harness.Panel.ShowExport();
        await harness.SelectAsync(ExportPurpose.Audio);
        TimeSpan whole = harness.Panel.Estimate(harness.Panel.Draft.Value)!.Value;
        TimeSpan took = harness.Panel.PastJobs.Single().Item.Result!.Took;
        harness.Panel.RangeEnd.Value = 0.5;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(whole, Is.EqualTo(took).Within(TimeSpan.FromMilliseconds(50)));
            Assert.That(harness.Panel.Estimate(harness.Panel.Draft.Value)!.Value, Is.EqualTo(whole / 2).Within(TimeSpan.FromMilliseconds(50)));
            Assert.That(harness.Panel.TimeText.Value, Does.StartWith("Estimated time  about "));
        }
    }

    private static string FindProject(ExportPanelHarness harness)
        => Directory.GetFiles(Path.GetDirectoryName(TestShell.ProjectRoot(harness.Editor))!, "*.bep", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(TestShell.ProjectRoot(harness.Editor), "*.bep")).First();

    private static string[] Titles(IEnumerable<ExportJobViewModel> jobs) => [.. jobs.Select(job => job.Title.Value)];

    // Keeps the render thread from drawing until the result is disposed.
    private static IDisposable HoldRenderThread()
    {
        var held = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        RenderThread.Dispatcher.Dispatch(
            () =>
            {
                held.Set();
                // Let go in the end also where the test waits for this thread by mistake.
                release.Wait(TestLimits.Hang);
            },
            DispatchPriority.High);
        Assert.That(held.Wait(TestLimits.Hang), Is.True, "The render thread did not stop.");
        return Disposable.Create(release.Set);
    }

    // In the field under the row of the size, whose option a scene of this size starts with.
    private static void TypeSize(ExportPanelViewModel panel, string size)
        => ((ExportTextFieldViewModel)panel.Choices.Single(choice => choice.Name == ExportStrings.FrameSize).Custom!).Text.Value = size;

    private static void ChooseVertical(ExportPanelViewModel panel, string aspect, string fit)
    {
        panel.Purposes.Single(purpose => purpose.Purpose == ExportPurpose.Vertical).Select();
        panel.Choices.Single(choice => choice.Name == ExportStrings.AspectRatio).Options.Single(option => option.Text == aspect).Select();
        panel.Choices.Single(choice => choice.Name == ExportStrings.SizeAdjustment).Options.Single(option => option.Text == fit).Select();
    }

    private static byte[] Pixels(Avalonia.Media.IImage picture)
    {
        using var stream = new MemoryStream();
        ((AvaBitmap)picture).Save(stream, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        return stream.ToArray();
    }

    private static string?[] ReadEnds(string file)
        => [.. JsonNode.Parse(File.ReadAllText(file))!.AsArray().Select(entry => entry!["Result"]?["End"]?.GetValue<string>())];

    private sealed class OtherRun(string title, double ratio) : IRunningOutput
    {
        public int Stops { get; private set; }

        public string Name => title;

        public string Title => title;

        public string? DestinationFile => null;

        public bool IsByAgent => true;

        public Guid? AgentThreadId => null;

        public IReadOnlyReactiveProperty<OutputProgress> Progress { get; } = new ReactivePropertySlim<OutputProgress>(new(OutputStage.Running, ratio));

        public void Stop() => Stops++;

        public void StopWithItsQueue() => Stops++;
    }
}
