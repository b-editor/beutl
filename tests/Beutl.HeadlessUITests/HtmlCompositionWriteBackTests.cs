using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Editor;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Html;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Bitmap = Beutl.Media.Bitmap;

namespace Beutl.HeadlessUITests;

/// <summary>What is done to the elements of an HTML composition is written to its file, and what is done to its file is read into them.</summary>
[TestFixture]
[NonParallelizable]
public sealed class HtmlCompositionWriteBackTests
{
    private const string Composition = """
        <!doctype html>
        <html data-composition-variables='[{"id":"title","type":"string","default":"Hello"}]'>
        <head>
        <style>
          #root { position: relative; width: 640px; height: 480px; background: #101820; }
          .clip { position: absolute; inset: 0; }
        </style>
        <script>window.__hf = { duration: 10, seek: function (t) { } };</script>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="640" data-height="480">
          <section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>
          <section id="scene-2" class="clip" data-start="intro + 0.5" data-duration="3.5" data-track-index="1">Scene 2</section>
          <section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>
        </div>
        </body>
        </html>
        """;

    private string _folder = null!;
    private string _file = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("html-writeback-").FullName;
        _file = Path.Combine(_folder, "film.html");
        File.WriteAllText(_file, Composition);
    }

    [TearDown]
    public async Task TearDown()
    {
        // The editors go first: they follow the file, and what they write or read must not meet the folder as it is deleted.
        await TestReset.ResetShellAsync();
        Directory.Delete(_folder, recursive: true);
    }

    private async Task<EditViewModel> OpenAsync(string name)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync(name);
        editor.Scene.Duration.Value = MediaTime.FromSeconds(10);
        editor.HistoryManager.Commit();
        await editor.GetRequiredService<SceneFileImporter>().AddAsync(editor.Scene, [_file], MediaTime.Zero, 0);
        HeadlessTestHelpers.Settle();
        // The first reading of a composition, which the editor does a moment after it is added, is not a change of the file.
        editor.HtmlCompositions!.ReconcileAll();
        editor.HistoryManager.Commit();
        return editor;
    }

    private static Element Named(EditViewModel editor, string name) => editor.Scene.Children.Single(e => e.Name.Value == name);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(30))
            {
                Assert.Fail("The condition was not met within 30 seconds.");
            }

            await Task.Delay(20);
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task What_is_done_on_the_timeline_is_written_to_the_html_and_undo_writes_it_back()
    {
        EditViewModel editor = await OpenAsync("html-writeback");
        HtmlCompositionSync sync = editor.HtmlCompositions!;
        int undoCount = editor.HistoryManager.UndoCount;

        // What a person does: trim one element, move another, put a third on a layer of its own, and change a variable.
        Named(editor, "intro").Length.Value = MediaTime.FromSeconds(2);
        editor.HistoryManager.Commit();
        Named(editor, "title").Start.Value = MediaTime.FromSeconds(1.5);
        editor.HistoryManager.Commit();
        Named(editor, "title").ZIndex.Value = Named(editor, "film").ZIndex.Value + 5;
        editor.HistoryManager.Commit();
        ((HtmlTextVariable)Named(editor, "film").Objects.OfType<HtmlClip>().Single().Variables.Single()).Value.Value = "Goodbye";
        editor.HistoryManager.Commit();
        int steps = editor.HistoryManager.UndoCount - undoCount;
        sync.Flush();

        string written = File.ReadAllText(_file);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(steps, Is.EqualTo(4));
            Assert.That(editor.HistoryManager.UndoCount - undoCount, Is.EqualTo(4), "what the sync does itself is no step of history");
            Assert.That(editor.HistoryManager.HasPendingOperations, Is.False, "and it leaves nothing pending for the next step");
            Assert.That(written, Does.Contain("""<section id="intro" class="clip" data-start="0" data-duration="2" data-track-index="1">Intro</section>"""));
            Assert.That(written, Does.Contain("""<section id="title" class="clip" data-start="1.5" data-duration="4" data-track-index="4">Title</section>"""));
            Assert.That(written, Does.Contain("\"default\":\"Goodbye\""));
            Assert.That(Named(editor, "scene-2").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)), "it follows the end of the clip that was trimmed");
            Assert.That(written, Does.Contain("data-start=\"intro + 0.5\" data-duration=\"3.5\""));
        }

        // Undoing every step brings the file back as it was, to the byte.
        for (int i = 0; i < steps; i++)
        {
            editor.HistoryManager.Undo();
        }

        sync.Flush();
        Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition));
        Assert.That(Named(editor, "scene-2").Start.Value, Is.EqualTo(MediaTime.FromSeconds(3.5)));
    }

    // #6761: both scenes were tied to one page.
    [AvaloniaTest]
    public async Task A_scene_duplicated_in_another_shape_has_a_page_of_its_own()
    {
        string logo = Path.Combine("images", "logo.svg"), library = Path.Combine("node_modules", "gsap", "gsap.min.js");
        foreach (string name in (string[])[logo, library])
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_folder, name))!);
            File.WriteAllText(Path.Combine(_folder, name), "");
        }

        File.WriteAllText(_file, Composition.Replace("Intro</section>", "Intro<script src=\"node_modules/gsap/gsap.min.js\"></script></section>", StringComparison.Ordinal));
        EditViewModel editor = await OpenAsync("html-duplicate");
        Named(editor, "intro").Length.Value = MediaTime.FromSeconds(2);
        editor.HistoryManager.Commit();

        await new SceneShapeCopier(TestShell.Editor).CopyAsync(editor.Scene, new Beutl.Media.PixelSize(1080, 1920), "9:16");
        HeadlessTestHelpers.Settle();
        var copy = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        string page = HtmlCompositionElements.FindPaths(copy.Scene).Single(), before = File.ReadAllText(_file);
        Assert.That(copy, Is.Not.SameAs(editor));
        Assert.That(page, Is.EqualTo(Path.Combine(
            Path.GetDirectoryName(copy.Scene.Uri!.LocalPath)!, "pages", Path.GetFileName(_folder), Path.GetFileName(_file))));
        Assert.That(File.ReadAllText(page), Is.EqualTo(before).And.Contain("id=\"intro\" class=\"clip\" data-start=\"0\" data-duration=\"2\""));
        Assert.That(new[] { logo, library }.Select(name => Path.Combine(Path.GetDirectoryName(page)!, name)), Is.All.Exist, "The page needs what is around it.");

        copy.HtmlCompositions!.ReconcileAll();
        Assert.That(Clips(copy), Is.EqualTo(Clips(editor)), "The copy knows its elements again.");
        Named(copy, "title").Start.Value = MediaTime.FromSeconds(1.5);
        copy.HistoryManager.Commit();
        copy.HtmlCompositions.Flush();
        editor.HtmlCompositions!.ReconcileAll();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(page), Does.Contain("id=\"title\" class=\"clip\" data-start=\"1.5\""));
            Assert.That(File.ReadAllText(_file), Is.EqualTo(before));
            Assert.That(Named(editor, "title").Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        }

        static (string, MediaTime, MediaTime)[] Clips(EditViewModel editor)
            => [.. editor.Scene.Children.Select(element => (element.Name.Value, element.Start.Value, element.Length.Value)).Order()];
    }

    [AvaloniaTest]
    [Platform(Exclude = "Win", Reason = "A file is made unreadable by its mode.")]
    public async Task A_duplicate_whose_page_cannot_be_copied_leaves_nothing_behind()
    {
        if (Environment.IsPrivilegedProcess) Assert.Ignore("Every file can be read.");
        string image = Path.Combine(_folder, "logo.svg");
        File.WriteAllText(image, "");
        EditViewModel editor = await OpenAsync("html-duplicate-fails");
        string folder = Path.GetDirectoryName(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!)!;
        string[] before = Directory.GetDirectories(folder);
        File.SetUnixFileMode(image, UnixFileMode.None);

        await new SceneShapeCopier(TestShell.Editor).CopyAsync(editor.Scene, new Beutl.Media.PixelSize(1080, 1920), "9:16");

        Assert.That(TestShell.Editor.SelectedTabItem.Value!.Context.Value, Is.SameAs(editor));
        Assert.That(Directory.GetDirectories(folder), Is.EquivalentTo(before));
    }

    // The page lies in the folder of the project, beside other things. Its video is an element of Beutl's own.
    [AvaloniaTest]
    public async Task A_page_beside_a_project_is_copied_with_the_files_that_it_names()
    {
        File.WriteAllText(_file, Composition.Replace("Intro</section>", """
            <img src="black &amp; white.svg"></section>
              <video id="sea" class="clip" src="sea.mp4" data-start="5" data-duration="2" data-track-index="3" muted></video>
            """, StringComparison.Ordinal));
        foreach (string name in (string[])["black & white.svg", "sea.mp4", "other.svg", "trip.bep"]) File.WriteAllText(Path.Combine(_folder, name), "");
        EditViewModel editor = await OpenAsync("html-beside-a-project");

        await new SceneShapeCopier(TestShell.Editor).CopyAsync(editor.Scene, new Beutl.Media.PixelSize(1080, 1920), "9:16");
        HeadlessTestHelpers.Settle();

        var copy = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        string page = HtmlCompositionElements.FindPaths(copy.Scene).Single();
        Assert.That(page, Is.Not.EqualTo(_file));
        Assert.That(Directory.GetFiles(Path.GetDirectoryName(page)!).Select(Path.GetFileName), Is.EquivalentTo(new[] { "film.html", "black & white.svg", "sea.mp4" }));
        int count = copy.Scene.Children.Count;
        copy.HtmlCompositions!.ReconcileAll();
        Assert.That(copy.Scene.Children, Has.Count.EqualTo(count).And.Count.EqualTo(editor.Scene.Children.Count));
        Assert.That(Video(copy), Is.EqualTo(Path.Combine(Path.GetDirectoryName(page)!, "sea.mp4")));
        Assert.That(Video(editor), Is.EqualTo(Path.Combine(_folder, "sea.mp4")));

        static string Video(EditViewModel editor)
            => editor.Scene.Children.SelectMany(element => element.Objects).OfType<SourceVideo>().Single().Source.Value!.Uri.LocalPath;
    }

    [AvaloniaTest]
    public async Task Going_back_over_several_steps_at_once_brings_the_html_back_as_it_was_and_saves_once()
    {
        EditViewModel editor = await OpenAsync("html-jump");
        int start = editor.HistoryManager.UndoCount;
        // "scene-2" moves with the end of "intro", and is moved by hand after that.
        Named(editor, "intro").Length.Value = MediaTime.FromSeconds(2);
        editor.HistoryManager.Commit();
        Named(editor, "scene-2").Start.Value = MediaTime.FromSeconds(5);
        editor.HistoryManager.Commit();
        await TestShell.WaitForAutoSavesAsync(editor);

        await editor.JumpToHistoryAsync(start);
        int saves = editor.Workspace.Activity.CountOf(SessionActivityKind.AutoSave);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(saves, Is.EqualTo(1));
            Assert.That(Named(editor, "scene-2").Start.Value, Is.EqualTo(MediaTime.FromSeconds(3.5)));
            Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition));
        }
    }

    [AvaloniaTest]
    public async Task What_follows_from_an_edit_is_there_and_saved_with_it_as_soon_as_the_edit_is_committed()
    {
        EditViewModel editor = await OpenAsync("html-commit");
        await TestShell.WaitForAutoSavesAsync(editor);

        Named(editor, "intro").Length.Value = MediaTime.FromSeconds(2);
        editor.HistoryManager.Commit();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Workspace.Activity.CountOf(SessionActivityKind.AutoSave), Is.EqualTo(1));
            Assert.That(Named(editor, "scene-2").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
            Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition.Replace(
                "id=\"intro\" class=\"clip\" data-start=\"0\" data-duration=\"3\"", "id=\"intro\" class=\"clip\" data-start=\"0\" data-duration=\"2\"")));
        }

        await TestShell.WaitForAutoSavesAsync(editor);
        Assert.That(Saved(Named(editor, "scene-2")).Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
    }

    [AvaloniaTest]
    public async Task A_drag_that_is_going_on_is_not_written_because_another_edit_is_committed()
    {
        EditViewModel editor = await OpenAsync("html-open-gesture");
        using EditSession drag = editor.HistoryManager.BeginEdit("drag");
        using (drag.Enter())
        {
            Named(editor, "intro").Length.Value = MediaTime.FromSeconds(2);
        }

        Named(editor, "title").Start.Value = MediaTime.FromSeconds(2);
        editor.HistoryManager.Commit();
        Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition));

        drag.Complete();
        Assert.That(Named(editor, "scene-2").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
    }

    [AvaloniaTest]
    public async Task An_edit_that_is_left_alone_is_written_by_itself_after_a_moment()
    {
        EditViewModel editor = await OpenAsync("html-writeback-timer");

        Named(editor, "title").Length.Value = MediaTime.FromSeconds(2.5);

        await WaitUntilAsync(() => File.ReadAllText(_file).Contains("data-duration=\"2.5\"", StringComparison.Ordinal));
    }

    // The element as its own file has it.
    private static Element Saved(Element element) => CoreSerializer.RestoreFromUri<Element>(element.Uri!);

    [AvaloniaTest]
    public async Task A_clip_that_moves_with_a_trimmed_one_is_saved_and_its_old_frames_are_dropped()
    {
        EditViewModel editor = await OpenAsync("html-follower");
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        bool enabled = cache.IsEnabled;
        cache.IsEnabled = true;
        try
        {
            // "scene-2" is drawn here until it moves half a second behind the new end of "intro".
            int frame = (int)MediaTime.FromSeconds(6.5).ToFrame(editor.Player.GetFrameRate(), MidpointRounding.AwayFromZero);
            using (Ref<Bitmap> drawn = Ref<Bitmap>.Create(new Bitmap(16, 16)))
            {
                cache.Add(frame, drawn);
            }

            Named(editor, "intro").Length.Value = MediaTime.FromSeconds(2);
            editor.HistoryManager.Commit();

            bool isCached = cache.TryGet(frame, out Ref<Bitmap>? cached);
            cached?.Dispose();
            Assert.That(isCached, Is.False);
        }
        finally
        {
            cache.Clear();
            cache.IsEnabled = enabled;
        }

        await TestShell.WaitForAutoSavesAsync(editor);
        Assert.That(Saved(Named(editor, "scene-2")).Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
    }

    // The picture takes its file at once, and its place when the browser has said where that is, which can be after the next edit.
    [AvaloniaTest]
    public async Task The_place_that_a_picture_takes_a_moment_after_its_file_is_saved()
    {
        void WritePicture(string name, int scale)
        {
            using var bitmap = new SKBitmap(
                HtmlCompositionTimelineTests.InPlaceBrowser.PictureWidth * scale, HtmlCompositionTimelineTests.InPlaceBrowser.PictureHeight * scale);
            using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(Path.Combine(_folder, name), data.ToArray());
        }

        static string Describe(Element element)
        {
            SourceImage image = element.Objects.OfType<SourceImage>().Single();
            float scale = ((TransformGroup)image.Transform.Value!).Children.OfType<ScaleTransform>().SingleOrDefault()?.ScaleX.Value ?? 100;
            return FormattableString.Invariant($"{Path.GetFileName(image.Source.Value!.Uri.LocalPath)} at {scale:0.##} %");
        }

        WritePicture("photo.png", 1);
        WritePicture("large.png", 2);
        File.WriteAllText(_file, Composition
            .Replace("\"default\":\"Hello\"}", "\"default\":\"Hello\"},{\"id\":\"picture\",\"type\":\"image\",\"default\":\"photo.png\"}")
            .Replace("</div>", """<img id="photo" data-var-src="picture" data-start="0" data-duration="8" data-track-index="3"></div>"""));
        IHtmlPageProvider? previous = TestShell.Decoders.HtmlPages;
        TestShell.Decoders.HtmlPages = new HtmlCompositionTimelineTests.InPlaceBrowser();
        try
        {
            EditViewModel editor = await OpenAsync("html-late-place");
            HtmlClip page = Named(editor, "film").Objects.OfType<HtmlClip>().Single();
            ((HtmlTextVariable)page.Variables.Single(v => v.Name.Value == "picture")).Value.Value = "large.png";
            editor.HistoryManager.Commit();
            Named(editor, "title").Start.Value = MediaTime.FromSeconds(2);
            editor.HistoryManager.Commit();
            Assert.That(Describe(Named(editor, "photo")), Is.EqualTo("large.png at 100 %"), "the browser has not been asked yet");

            await WaitUntilAsync(() => Describe(Named(editor, "photo")) == "large.png at 50 %");
            await TestShell.WaitForAutoSavesAsync(editor);

            Assert.That(Describe(Saved(Named(editor, "photo"))), Is.EqualTo("large.png at 50 %"));
        }
        finally
        {
            TestShell.Decoders.HtmlPages = previous;
        }
    }

    [AvaloniaTest]
    public async Task An_edit_that_is_going_on_is_not_saved_by_what_a_composition_changes_meanwhile()
    {
        EditViewModel editor = await OpenAsync("html-gesture");
        await TestShell.WaitForAutoSavesAsync(editor);
        // As in a drag that is held still for a moment: it is written, what follows from it is there, and it is not over.
        Named(editor, "intro").Length.Value = MediaTime.FromSeconds(2);
        editor.HtmlCompositions!.Flush();
        Assert.That(Named(editor, "scene-2").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
        await TestShell.WaitForAutoSavesAsync(editor);
        Assert.That(Saved(Named(editor, "intro")).Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));

        editor.HistoryManager.Commit();
        await TestShell.WaitForAutoSavesAsync(editor);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Saved(Named(editor, "intro")).Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(Saved(Named(editor, "scene-2")).Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
        }
    }

    [AvaloniaTest]
    public async Task A_copy_of_a_clip_is_left_alone_by_a_reload_and_the_person_is_told_once()
    {
        EditViewModel editor = await OpenAsync("html-copy");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        // What duplicating or pasting the element of a clip makes: another element tied to the same clip.
        HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(_file, File.ReadAllText(_file));
        Element copy = HtmlCompositionElements.Create(plan, plan.Elements.Single(e => e.ClipId == "intro" && e.Role == HtmlElementRole.Clip));
        copy.Name.Value = "intro copy";
        editor.Scene.Children.Add(copy);
        editor.HistoryManager.Commit();

        File.WriteAllText(_file, Composition.Replace("</div>", """<section id="outro" class="clip" data-start="6" data-duration="2" data-track-index="1">Outro</section></div>"""));
        await WaitUntilAsync(() => editor.Scene.Children.Any(e => e.Name.Value == "outro"));
        File.WriteAllText(_file, File.ReadAllText(_file).Replace("data-duration=\"2\" data-track-index=\"1\">Outro", "data-duration=\"3\" data-track-index=\"1\">Outro"));
        await WaitUntilAsync(() => editor.Scene.Children.Single(e => e.Name.Value == "outro").Length.Value == MediaTime.FromSeconds(3));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Does.Contain(copy), "the copy is not taken away with what was added to it");
            Notification told = notifications.All.Single(n => n.Title == "film.html");
            Assert.That(told.Message, Does.Contain("intro"), "and the person is told once that it does not follow the file");
        }
    }

    [AvaloniaTest]
    public async Task Undo_goes_back_through_what_an_agent_wrote_while_an_edit_waited_to_be_written()
    {
        EditViewModel editor = await OpenAsync("html-undo-meanwhile");
        string[] Described() =>
        [
            .. editor.Scene.Children.Select(e =>
                $"{e.Name.Value}: {e.Start.Value}, {((HtmlTextVariable)e.Objects.OfType<HtmlClip>().Single().Variables.Single()).Value.Value}").Order(),
        ];
        void Write(string before, string after) => File.WriteAllText(_file, File.ReadAllText(_file).Replace(before, after, StringComparison.Ordinal));
        string[] start = Described();
        int undoCount = editor.HistoryManager.UndoCount;
        Write("\"Hello\"", "\"Hi\"");
        await WaitUntilAsync(() => Described().All(e => e.EndsWith("Hi", StringComparison.Ordinal)));
        // An edit that was not committed waits.
        Named(editor, "title").Start.Value = MediaTime.FromSeconds(1.5);

        Write("\"Hi\"", "\"Hey\"");
        editor.HtmlCompositions!.Flush();
        await WaitUntilAsync(() => Described().All(e => e.EndsWith("Hey", StringComparison.Ordinal)));
        Assert.That(editor.HistoryManager.UndoCount - undoCount, Is.EqualTo(3), "each change of the file is a step, and so is the move");
        while (editor.HistoryManager.UndoCount > undoCount)
        {
            editor.HistoryManager.Undo();
        }

        Assert.That(Described(), Is.EqualTo(start));
    }

    [AvaloniaTest]
    public async Task What_was_done_a_moment_before_the_scene_is_saved_is_written_to_the_html_by_the_save()
    {
        EditViewModel editor = await OpenAsync("html-save");

        Named(editor, "intro").Start.Value = MediaTime.FromSeconds(1.5);
        // Saved before the edit is committed, and before the moment that the sync waits to write has passed.
        Assert.That(await editor.SaveAsync(), Is.True);

        Assert.That(File.ReadAllText(_file), Does.Contain("""<section id="intro" class="clip" data-start="1.5" data-duration="3" data-track-index="1">"""));
    }

    [AvaloniaTest]
    public async Task A_saved_project_opens_with_its_clips_on_their_layers_after_the_page_element_was_moved()
    {
        EditViewModel editor = await OpenAsync("html-reopen");
        Dictionary<string, int> Layers(EditViewModel of) => of.Scene.Children.ToDictionary(e => e.Name.Value, e => e.ZIndex.Value);
        // A move of the page element writes nothing to the file, so the lanes of the clips are the ones from before it.
        Named(editor, "film").ZIndex.Value++;
        editor.HistoryManager.Commit();
        Dictionary<string, int> saved = Layers(editor);
        Assert.That(await editor.SaveAsync(), Is.True);

        EditViewModel reopened = await TestShell.ReopenAsync(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath);
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Layers(reopened), Is.EqualTo(saved));
            Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition));
        }
    }

    [AvaloniaTest]
    public async Task A_clip_deleted_on_the_timeline_stays_deleted_when_the_project_is_opened_again_and_undo_brings_it_back()
    {
        EditViewModel editor = await OpenAsync("html-delete");
        string project = TestShell.Project.CurrentProject.Value!.Uri!.LocalPath;
        string[] Names() => [.. editor.Scene.Children.Select(e => e.Name.Value)];

        editor.Scene.RemoveChild(Named(editor, "title"));
        editor.HistoryManager.Commit();
        Assert.That(await editor.SaveAsync(), Is.True);
        editor.HistoryManager.Undo();
        Assert.That(await editor.SaveAsync(), Is.True);
        editor = await TestShell.ReopenAsync(project);
        HeadlessTestHelpers.Settle();
        Assert.That(Names(), Is.EquivalentTo(new[] { "film", "intro", "scene-2", "title" }), "undo after a save brings it back");

        editor.Scene.RemoveChild(Named(editor, "title"));
        editor.HistoryManager.Commit();
        Assert.That(await editor.SaveAsync(), Is.True);
        editor = await TestShell.ReopenAsync(project);
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Names(), Is.EquivalentTo(new[] { "film", "intro", "scene-2" }));
            Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition));
        }
    }

    [AvaloniaTest]
    public async Task A_default_changed_while_the_project_was_closed_is_taken_when_it_opens_and_each_time_after()
    {
        EditViewModel editor = await OpenAsync("html-closed-default");
        Assert.That(await editor.SaveAsync(), Is.True);
        string project = TestShell.Project.CurrentProject.Value!.Uri!.LocalPath;
        string[] Titles(EditViewModel of) =>
        [
            .. of.Scene.Children.Select(
                e => ((HtmlTextVariable)e.Objects.OfType<HtmlClip>().Single().Variables.Single()).Value.Value),
        ];
        await TestReset.ResetShellAsync();
        File.WriteAllText(_file, Composition.Replace("\"default\":\"Hello\"", "\"default\":\"Hi\"", StringComparison.Ordinal));

        editor = await TestShell.ReopenAsync(project);
        HeadlessTestHelpers.Settle();
        Assert.That(Titles(editor), Is.All.EqualTo("Hi"), "when the project opens");

        File.WriteAllText(_file, Composition.Replace("\"default\":\"Hello\"", "\"default\":\"Hey\"", StringComparison.Ordinal));
        await WaitUntilAsync(() => Titles(editor).All(title => title == "Hey"));
    }

    [AvaloniaTest]
    public async Task A_composition_that_is_added_and_left_alone_takes_what_its_file_becomes_while_the_project_is_closed()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("html-added-and-closed");
        await editor.GetRequiredService<SceneFileImporter>().AddAsync(editor.Scene, [_file], MediaTime.Zero, 0);
        await TestShell.WaitForAutoSavesAsync(editor);
        int lane = Named(editor, "title").ZIndex.Value;
        string project = TestShell.Project.CurrentProject.Value!.Uri!.LocalPath;
        await TestShell.Project.CloseProjectAsync();
        File.WriteAllText(_file, Composition
            .Replace("\"default\":\"Hello\"", "\"default\":\"Hi\"", StringComparison.Ordinal)
            .Replace("data-track-index=\"2\"", "data-track-index=\"5\"", StringComparison.Ordinal));

        editor = await TestShell.ReopenAsync(project);
        HeadlessTestHelpers.Settle();

        Element title = Named(editor, "title");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((HtmlTextVariable)title.Objects.OfType<HtmlClip>().Single().Variables.Single()).Value.Value, Is.EqualTo("Hi"));
            Assert.That(title.ZIndex.Value, Is.EqualTo(lane + 3));
        }
    }

    // An agent goes on writing the file while a person adds it, and the editor goes away before anything else is saved.
    [AvaloniaTest]
    public async Task A_clip_that_the_file_gains_while_its_composition_is_added_is_saved_with_it()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("html-gained-while-added");
        ((ElementAdderImpl)editor.GetRequiredService<IElementAdder>()).BeforeHistoryTransaction = () => File.WriteAllText(_file, Composition.Replace(
            "</div>",
            """<section id="outro" class="clip" data-start="6" data-duration="2" data-track-index="1">Outro</section></div>""",
            StringComparison.Ordinal));
        await editor.GetRequiredService<SceneFileImporter>().AddAsync(editor.Scene, [_file], MediaTime.Zero, 0);
        await TestShell.WaitForAutoSavesAsync(editor);

        // Lets the open editor go without saving it.
        editor = await TestShell.ReopenAsync(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath);
        HeadlessTestHelpers.Settle();

        Assert.That(
            editor.Scene.Children.Select(e => e.Name.Value),
            Is.EquivalentTo(new[] { "film", "intro", "scene-2", "title", "outro" }));
    }

    // The elements go back to what the files hold, and the sync reads the composition again by itself.
    [AvaloniaTest]
    public async Task Read_again_from_disk_reads_the_compositions_again()
    {
        EditViewModel editor = await OpenAsync("html-read-again");
        Assert.That(await editor.SaveAsync(), Is.True);
        bool suppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        EditViewModel.IsAutoSaveSuppressedForTesting = true;
        try
        {
            File.WriteAllText(_file, Composition
                .Replace("\"default\":\"Hello\"", "\"default\":\"Hi\"", StringComparison.Ordinal)
                .Replace("</div>", """<section id="outro" class="clip" data-start="6" data-duration="2" data-track-index="1">Outro</section></div>""", StringComparison.Ordinal));
            bool Read() => editor.Scene.Children.Any(e => e.Name.Value == "outro")
                && ((HtmlTextVariable)Named(editor, "title").Objects.OfType<HtmlClip>().Single().Variables.Single()).Value.Value == "Hi";
            await WaitUntilAsync(Read);

            Assert.That(editor.ReadAgainFromDisk(byUser: true), Is.GreaterThan(0));
            Assert.That(Read(), Is.False, "the files of the scene hold the elements as they were saved");

            await WaitUntilAsync(Read);
        }
        finally
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = suppressed;
        }
    }

    [AvaloniaTest]
    public async Task What_was_done_a_moment_before_the_editor_is_closed_is_written_to_the_html()
    {
        EditViewModel editor = await OpenAsync("html-close");

        Named(editor, "intro").Start.Value = MediaTime.FromSeconds(1.5);
        // The editors are closed, as the application does when a project is.
        await TestReset.ResetShellAsync();

        Assert.That(File.ReadAllText(_file), Does.Contain("""<section id="intro" class="clip" data-start="1.5" data-duration="3" data-track-index="1">"""));
    }

    [AvaloniaTest]
    public async Task A_change_an_agent_makes_to_the_file_reaches_the_timeline_and_what_was_lost_is_said_and_one_undo_takes_it_back()
    {
        EditViewModel editor = await OpenAsync("html-reload");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        // Something of Beutl's own on a clip that the agent is about to take out of the file.
        HtmlClip title = Named(editor, "title").Objects.OfType<HtmlClip>().Single();
        ((FilterEffectGroup)title.FilterEffect.Value!).Children.Add(new Blur());
        editor.HistoryManager.Commit();
        int undoCount = editor.HistoryManager.UndoCount;

        File.WriteAllText(_file, Composition
            .Replace("""<section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>""", string.Empty)
            .Replace("</div>", """<section id="outro" class="clip" data-start="6" data-duration="2" data-track-index="1">Outro</section></div>""")
            .Replace("data-duration=\"3.5\"", "data-duration=\"1.5\""));

        // The watcher of the folder sees the file change, a moment after, and the timeline follows it.
        await WaitUntilAsync(() => editor.Scene.Children.Any(e => e.Name.Value == "outro"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children.Select(e => e.Name.Value), Is.EquivalentTo(new[] { "film", "intro", "scene-2", "outro" }));
            Assert.That(Named(editor, "outro").Start.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
            Assert.That(Named(editor, "scene-2").Length.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1), "the whole reload is one step");

            Notification lost = notifications.All.Single(n => n.Title == "film.html");
            Assert.That(lost.Message, Does.Contain("title").And.Contain("FilterEffect"));
        }
    }

    [AvaloniaTest]
    public async Task A_clip_an_agent_adds_goes_under_a_logo_on_the_timeline_and_one_undo_puts_everything_back()
    {
        EditViewModel editor = await OpenAsync("html-room");
        int row = Named(editor, "title").ZIndex.Value + 1;
        var logo = new Element { Name = { Value = "logo" }, Length = { Value = MediaTime.FromSeconds(10) }, ZIndex = { Value = row } };
        logo.AddObject(new Beutl.Graphics.Shapes.EllipseShape());
        logo.Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "logo.belm"));
        editor.Scene.AddChild(logo, ElementOverlapHandling.Allow, autoAdjustDuration: false);
        editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = row }, Name = { Value = "Logo" }, Color = { Value = Beutl.Media.Colors.Teal } });
        editor.HistoryManager.Commit();
        int undoCount = editor.HistoryManager.UndoCount;
        TimelineTabViewModel model = editor.FindToolTab<TimelineTabViewModel>()!;
        model.Options.Value = model.Options.Value with { Scale = 0.6f, Offset = System.Numerics.Vector2.Zero };
        var view = new TimelineTabView { DataContext = model };
        var window = new Window { Content = view, Width = 1180, Height = 330 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(6);
            HeadlessCapture.SaveIfRequested(window, "html-composition", "room-before");

            File.WriteAllText(_file, Composition
                .Replace("</div>", """<section id="caption" class="clip" data-start="1.5" data-duration="4" data-track-index="3">Caption</section></div>"""));
            await WaitUntilAsync(() => editor.Scene.Children.Any(e => e.Name.Value == "caption"));
            HeadlessTestHelpers.Render(6);
            HeadlessCapture.SaveIfRequested(window, "html-composition", "room-after");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Named(editor, "caption").ZIndex.Value, Is.EqualTo(row));
                Assert.That(logo.ZIndex.Value, Is.EqualTo(row + 1));
                Assert.That(model.LayerHeaders[row].Name.Value, Is.EqualTo($"{row}"));
                Assert.That(model.LayerHeaders[row + 1].Name.Value, Is.EqualTo("Logo"), "the name of the layer goes with what is on it");
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1), "the whole reload is one step");
            }

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Render(6);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(editor.Scene.Children.Select(e => e.Name.Value), Does.Not.Contain("caption"));
                Assert.That(logo.ZIndex.Value, Is.EqualTo(row));
                Assert.That(model.LayerHeaders[row].Name.Value, Is.EqualTo("Logo"));
            }
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task A_clip_an_agent_adds_goes_past_the_locked_layer_of_a_narration_on_the_timeline()
    {
        EditViewModel editor = await OpenAsync("html-locked-lane");
        int row = Named(editor, "title").ZIndex.Value + 1;
        var narration = new Element { Name = { Value = "narration" }, Length = { Value = MediaTime.FromSeconds(10) }, ZIndex = { Value = row } };
        narration.AddObject(new Beutl.Audio.SourceSound());
        narration.Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "narration.belm"));
        editor.Scene.AddChild(narration, ElementOverlapHandling.Allow, autoAdjustDuration: false);
        editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = row }, Name = { Value = "Voice" }, IsLocked = { Value = true } });
        editor.HistoryManager.Commit();
        TimelineTabViewModel model = editor.FindToolTab<TimelineTabViewModel>()!;
        model.Options.Value = model.Options.Value with { Scale = 0.6f, Offset = System.Numerics.Vector2.Zero };
        var view = new TimelineTabView { DataContext = model };
        var window = new Window { Content = view, Width = 1180, Height = 330 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(6);
            HeadlessCapture.SaveIfRequested(window, "html-composition", "locked-lane-before");

            File.WriteAllText(_file, Composition
                .Replace("</div>", """<section id="caption" class="clip" data-start="1.5" data-duration="4" data-track-index="3">Caption</section></div>"""));
            await WaitUntilAsync(() => editor.Scene.Children.Any(e => e.Name.Value == "caption"));
            HeadlessTestHelpers.Render(6);
            HeadlessCapture.SaveIfRequested(window, "html-composition", "locked-lane-after");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Named(editor, "caption").ZIndex.Value, Is.EqualTo(row + 1), "its lane is that of the narration");
                Assert.That(narration.ZIndex.Value, Is.EqualTo(row));
                Assert.That(model.LayerHeaders[row].Name.Value, Is.EqualTo("Voice"));
            }
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task A_clip_that_is_put_under_another_on_the_timeline_is_the_only_one_that_moves_and_one_undo_puts_it_back()
    {
        // The badge is over the title, and plays on after the caption, which is over the title too, has ended.
        File.WriteAllText(_file, """
            <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="640" data-height="480">
              <section id="background" class="clip" data-start="0" data-duration="10" data-track-index="0">Background</section>
              <section id="title" class="clip" data-start="0" data-duration="6" data-track-index="2">Title</section>
              <section id="badge" class="clip" data-start="4" data-duration="6" data-track-index="3">Badge</section>
              <section id="caption" class="clip" data-start="0" data-duration="3" data-track-index="4">Caption</section>
            </div>
            """);
        EditViewModel editor = await OpenAsync("html-put-under");
        (int Title, int Badge, int Caption) Layers()
            => (Named(editor, "title").ZIndex.Value, Named(editor, "badge").ZIndex.Value, Named(editor, "caption").ZIndex.Value);
        Assert.That(Layers(), Is.EqualTo((3, 4, 5)));
        TimelineTabViewModel model = editor.FindToolTab<TimelineTabViewModel>()!;
        model.Options.Value = model.Options.Value with { Scale = 0.6f, Offset = System.Numerics.Vector2.Zero };
        var view = new TimelineTabView { DataContext = model };
        var window = new Window { Content = view, Width = 1180, Height = 330 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(6);
            HeadlessCapture.SaveIfRequested(window, "html-composition", "put-under-before");

            // The file is written as the move is committed, and read again at once.
            Named(editor, "caption").ZIndex.Value = 2;
            editor.HistoryManager.Commit();
            await WaitUntilAsync(() => File.ReadAllText(_file).Contains("data-duration=\"3\" data-track-index=\"1\""));
            HeadlessTestHelpers.Render(6);
            HeadlessCapture.SaveIfRequested(window, "html-composition", "put-under-after");
            Assert.That(Layers(), Is.EqualTo((3, 4, 2)));

            editor.HistoryManager.Undo();
            await WaitUntilAsync(() => File.ReadAllText(_file).Contains("data-duration=\"3\" data-track-index=\"4\""));
            Assert.That(Layers(), Is.EqualTo((3, 4, 5)));
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task A_clip_that_is_trimmed_into_another_on_the_timeline_does_not_jump_over_it_when_an_agent_changes_the_file()
    {
        // The title ends before the photo starts. The page would paint it over the photo, which is on the next layer.
        File.WriteAllText(_file, """
            <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="640" data-height="480">
              <section id="title" class="clip" style="z-index: 1" data-start="0" data-duration="3" data-track-index="2">Title</section>
              <section id="photo" class="clip" data-start="4" data-duration="4" data-track-index="3">Photo</section>
            </div>
            """);
        EditViewModel editor = await OpenAsync("html-trim-into");
        (int Title, int Photo) Layers() => (Named(editor, "title").ZIndex.Value, Named(editor, "photo").ZIndex.Value);
        Assert.That(Layers(), Is.EqualTo((3, 4)));
        TimelineTabViewModel model = editor.FindToolTab<TimelineTabViewModel>()!;
        model.Options.Value = model.Options.Value with { Scale = 0.6f, Offset = System.Numerics.Vector2.Zero };
        var view = new TimelineTabView { DataContext = model };
        var window = new Window { Content = view, Width = 1180, Height = 330 };
        try
        {
            window.Show();
            Named(editor, "title").Length.Value = MediaTime.FromSeconds(6);
            editor.HistoryManager.Commit();
            await WaitUntilAsync(() => File.ReadAllText(_file).Contains("data-duration=\"6\""));
            HeadlessTestHelpers.Render(6);
            HeadlessCapture.SaveIfRequested(window, "html-composition", "trim-into");
            Assert.That(Layers(), Is.EqualTo((3, 4)));

            File.WriteAllText(_file, File.ReadAllText(_file).Replace("data-duration=\"4\"", "data-duration=\"5\""));
            await WaitUntilAsync(() => Named(editor, "photo").Length.Value == MediaTime.FromSeconds(5));
            HeadlessTestHelpers.Render(6);
            HeadlessCapture.SaveIfRequested(window, "html-composition", "trim-into-later");
            Assert.That(Layers(), Is.EqualTo((3, 4)));
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_timeline_shows_the_elements_of_a_composition_before_and_after_an_agent_changed_its_file()
    {
        EditViewModel editor = await OpenAsync("html-reload-timeline");
        TimelineTabViewModel model = editor.FindToolTab<TimelineTabViewModel>()!;
        model.Options.Value = model.Options.Value with { Scale = 0.6f, Offset = System.Numerics.Vector2.Zero };
        var view = new TimelineTabView { DataContext = model };
        var window = new Window { Content = view, Width = 1180, Height = 300 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(6);
            HeadlessCapture.SaveIfRequested(window, "html-composition", "writeback-before");

            // An agent edits the file: a clip is added, one is given a later start, and one is taken out.
            File.WriteAllText(_file, Composition
                .Replace("""<section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>""", string.Empty)
                .Replace("data-start=\"0\" data-duration=\"3\" data-track-index=\"1\">Intro", "data-start=\"1\" data-duration=\"3\" data-track-index=\"1\">Intro")
                .Replace("</div>", """<section id="outro" class="clip" data-start="6.5" data-duration="2.5" data-track-index="2">Outro</section></div>"""));
            await WaitUntilAsync(() => editor.Scene.Children.Any(e => e.Name.Value == "outro"));
            HeadlessTestHelpers.Render(6);
            HeadlessCapture.SaveIfRequested(window, "html-composition", "writeback-after");

            string?[] shown = [.. view.GetVisualDescendants().OfType<ElementView>().Select(v => (v.DataContext as ElementViewModel)?.Model.Name.Value)];
            Assert.That(shown, Is.SupersetOf(new[] { "film", "intro", "scene-2", "outro" }));
            Assert.That(shown, Does.Not.Contain("title"));
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }
}
