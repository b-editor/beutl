using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Editor.Html;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Tools;

/// <summary>
/// reload_from_disk puts the elements back to the files of the scene and then reads the HTML compositions into them again: what an
/// earlier call read from a composition is in the scene afterwards too, whether the scene was saved in between or not.
/// </summary>
[TestFixture]
public sealed class HtmlCompositionReloadTests
{
    private const string Title = """<h1 data-var-text="title">x</h1>""";

    private string _root = null!;
    private string _file = null!;
    private FileSessionSource _source = null!;
    private AgentSessionManager _manager = null!;
    private FileEditingSession _session = null!;

    [SetUp]
    public void SetUp()
    {
        _root = TestWorkspace.CreateDirectory();
        _file = Path.Combine(_root, "film.html");
        // The composition names them, and nothing opens them.
        File.WriteAllBytes(Path.Combine(_root, "a.mp3"), []);
        File.WriteAllBytes(Path.Combine(_root, "b.mp3"), []);
        _source = new FileSessionSource(TestFonts.Manager);
        _session = TestWorkspace.CreateFileSession(_source, new ProjectCreateOptions(
            Path.Combine(_root, "demo.bep"), 640, 360, new Rational(30), TimeSpan.FromSeconds(4)));
        _manager = new AgentSessionManager();
        _manager.UseSource(_source);
    }

    [TearDown]
    public void TearDown() => _source.Dispose();

    private static string Clip(string id, string start, int track, string duration = "1", int z = 0, string? content = null)
        => $"""<section id="{id}" class="clip" style="z-index:{z}" data-start="{start}" data-duration="{duration}" data-track-index="{track}">{content ?? id}</section>""";

    private static string[] SavedClips => [Clip("one", "0", 1, "2.5"), Clip("three", "0", 2, "2.5", content: Title), Clip("old", "3", 1)];

    private void WritePage(string title, string sound, string length, params string[] clips)
        => File.WriteAllText(_file, $$"""
            <!doctype html>
            <html data-composition-variables='[{"id":"title","type":"string","default":"{{title}}"}]'>
            <body>
            <div data-composition-id="film" data-width="640" data-height="360" data-duration="{{length}}">
              <audio id="music" src="{{sound}}" data-start="0" data-duration="4" data-track-index="9"></audio>
              {{string.Concat(clips)}}
            </div>
            <script>window.__hf = { duration: 4, seek: function (t) { } };</script>
            </body>
            </html>
            """);

    // Changes each thing that the first edit of the Issue's table changes: the default of a text, the file of a sound, the z-index of a
    // clip, which restacks two clips, the length of the composition, the start of a clip, a clip that is added and one that is taken out.
    private void WriteFirstEdit(params string[] more)
        => WritePage("Hi", "b.mp3", "6",
            [Clip("one", "1.5", 1, "2.5", z: 5), Clip("three", "0", 2, "2.5", content: Title), Clip("two", "2", 1), .. more]);

    // As an agent does: the composition is added with apply_edit, and the project is saved.
    private void PlaceAndSave()
    {
        WritePage("Hello", "a.mp3", "4", SavedClips);
        Add();
        _session.Save(skipConflictCheck: false);
    }

    private void Add()
    {
        var clip = new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(HtmlClip)),
            [nameof(HtmlClip.Source)] = _file,
        };
        var element = new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
            ["Name"] = "film",
            [nameof(Element.Start)] = 0,
            [nameof(Element.Length)] = 4,
            [nameof(Element.Objects)] = new JsonArray(clip),
        };
        ApplyEdit(element);
    }

    private void ApplyEdit(JsonObject element)
    {
        ToolResult<ApplyEditResponse> result = new EditTools(_manager).ApplyEdit(
            patch: new JsonObject { ["Elements"] = new JsonArray(element) }, schemaVersion: SchemaVersion.Current);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
    }

    private ReloadFromDiskResponse Reload()
    {
        ToolResult<ReloadFromDiskResponse> result = new EditTools(_manager).ReloadFromDisk();
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        return result.Value!;
    }

    private void Reopen() => _session = _source.OpenProject(_session.Project.Uri!.LocalPath);

    private Element Named(string name) => _session.Scene.Children.Single(e => e.Name.Value == name);

    private bool Holds(string name) => _session.Scene.Children.Any(e => e.Name.Value == name);

    private HtmlClip PageOf(string name) => Named(name).Objects.OfType<HtmlClip>().Single(c => c.IsEnabled.Value);

    private string TitleOf(string name) => PageOf(name).Variables.OfType<HtmlTextVariable>().Single().Value.Value;

    private static string? SoundOf(Element element)
        => element.Objects.OfType<SourceSound>().SingleOrDefault()?.Source.Value is { } source ? Path.GetFileName(source.Uri.LocalPath) : null;

    // Each element of the scene with what the composition gives it.
    private string[] Described()
        =>
        [
            .. _session.Scene.Children
                .Select(e => string.Join(
                    " ",
                    e.Id.Value,
                    e.Name.Value,
                    e.Start.Value,
                    e.Length.Value,
                    e.ZIndex.Value,
                    SoundOf(e),
                    string.Join(",", e.Objects.OfType<HtmlClip>().SelectMany(c => c.Variables.OfType<HtmlTextVariable>()).Select(v => v.Value.Value))))
                .Order(StringComparer.Ordinal),
        ];

    private void AssertFirstEditIsThere(string when)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TitleOf("three"), Is.EqualTo("Hi"), $"the default of the text variable, {when}");
            Assert.That(SoundOf(Named("music")), Is.EqualTo("b.mp3"), $"the file of the sound, {when}");
            Assert.That(Named("one").ZIndex.Value, Is.GreaterThan(Named("three").ZIndex.Value), $"the order of the two clips, {when}");
            Assert.That(Named("film").Length.Value, Is.EqualTo(MediaTime.FromSeconds(6)), $"the length of the composition, {when}");
            Assert.That(Named("one").Start.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)), $"the start of the clip, {when}");
            Assert.That(Holds("two"), Is.True, $"the clip that was added, {when}");
            Assert.That(Holds("old"), Is.False, $"the clip that was taken out, {when}");
        }
    }

    [Test]
    public void What_the_first_edit_changed_is_still_there_after_the_next_call_and_the_one_after_it()
    {
        PlaceAndSave();
        WriteFirstEdit();
        Reload();
        AssertFirstEditIsThere("after the 1st call");

        // The second edit only adds a clip.
        WriteFirstEdit(Clip("four", "3", 7));
        Reload();
        AssertFirstEditIsThere("after the 2nd call");
        Assert.That(Holds("four"), Is.True, "after the 2nd call");

        // The file as it is.
        Reload();
        AssertFirstEditIsThere("after the 3rd call");
        Assert.That(Holds("four"), Is.True, "after the 3rd call");
    }

    [Test]
    public void A_project_that_opens_as_it_was_saved_keeps_what_reload_from_disk_reads_through_the_next_call()
    {
        PlaceAndSave();
        Reopen();
        WriteFirstEdit();

        Reload();
        Reload();

        AssertFirstEditIsThere("after the 2nd call");
    }

    [Test]
    public void A_scene_that_an_earlier_version_saved_keeps_what_the_first_call_read_through_the_next_one()
    {
        PlaceAndSave();
        // The scene file of an earlier version does not say what was read of the composition.
        string path = _session.Scene.Uri!.LocalPath;
        JsonObject scene = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.That(scene.Remove("SourceReadings"), Is.True);
        File.WriteAllText(path, scene.ToJsonString());
        Reopen();
        WriteFirstEdit();

        Reload();
        AssertFirstEditIsThere("after the 1st call");
        Reload();

        AssertFirstEditIsThere("after the 2nd call");
    }

    [Test]
    public void An_element_that_was_locked_since_it_was_saved_follows_the_file_after_the_user_reads_the_scene_again()
    {
        PlaceAndSave();
        WritePage("Hi", "a.mp3", "4", SavedClips);
        Reload();
        _session.Invoke(() => Named("three").IsLocked.Value = true);
        WritePage("Hey", "a.mp3", "4", SavedClips);
        HtmlCompositionSync sync = HtmlCompositionSync.For(_session.Scene)!;
        _session.Invoke(() => sync.ReconcileAll());
        Assert.That(TitleOf("three"), Is.EqualTo("Hi"), "a locked element is left as it is");

        // The user's own Read again puts it back as it was saved, which is not locked and with the first text.
        SceneReload.FromDisk(_session, _session.Scene.Uri!, honorLocks: false);
        _session.Invoke(() => sync.ReconcileAll());

        Assert.That(TitleOf("three"), Is.EqualTo("Hey"));
    }

    [Test]
    public void A_clip_that_the_file_gained_while_the_project_was_closed_stays_through_reload_from_disk()
    {
        PlaceAndSave();
        WritePage("Hello", "a.mp3", "4", [.. SavedClips, Clip("two", "2", 1)]);
        Reopen();
        Assert.That(Holds("two"), Is.True, "it has its Element when the project opens");

        Reload();
        Assert.That(Holds("two"), Is.True, "after the 1st call");
        Reload();
        Assert.That(Holds("two"), Is.True, "after the 2nd call");
    }

    [Test]
    public void A_variable_that_was_declared_while_the_project_was_closed_stays_through_reload_from_disk()
    {
        PlaceAndSave();
        // Reading the file as the project opens gives the Elements the variable, which no list of changes says.
        File.WriteAllText(_file, File.ReadAllText(_file).Replace(
            """[{"id":"title","type":"string","default":"Hello"}]""",
            """[{"id":"title","type":"string","default":"Hello"},{"id":"size","type":"number","default":48}]"""));
        Reopen();
        string[] Variables() => [.. PageOf("three").Variables.Select(v => v.Name.Value)];
        Assert.That(Variables(), Is.EqualTo(new[] { "title", "size" }));

        Reload();

        Assert.That(Variables(), Is.EqualTo(new[] { "title", "size" }));
    }

    [Test]
    public void A_move_by_apply_edit_that_was_written_to_the_composition_is_kept_though_the_scene_was_not_saved()
    {
        PlaceAndSave();
        ApplyEdit(new JsonObject { ["Id"] = Named("one").Id.Value.ToString(), [nameof(Element.Start)] = 1 });
        string written = File.ReadAllText(_file);
        Assert.That(written, Does.Contain("data-start=\"1\" data-duration=\"2.5\""), "Beutl wrote the move to the file");

        Reload();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Named("one").Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(File.ReadAllText(_file), Is.EqualTo(written), "reading the files writes nothing");
        }
    }

    private void WriteFilm(string[] clips)
        => File.WriteAllText(_file, $"""
            <!doctype html>
            <html><body>
            <div data-composition-id="film" data-width="640" data-height="360" data-duration="4">
              {string.Concat(clips)}
            </div>
            </body></html>
            """);

    [Test]
    public void Undo_of_an_unread_reload_keeps_the_deletion_before_the_scene_was_emptied()
    {
        WriteFilm(SavedClips[..2]);
        Add();
        _session.Save(skipConflictCheck: false);
        WriteFilm(SavedClips);
        Reopen();

        HtmlCompositionSync sync = HtmlCompositionSync.For(_session.Scene)!;
        _session.Invoke(() =>
        {
            _session.Scene.RemoveChild(Named("old"));
            _session.History.Commit();
            foreach (Element element in _session.Scene.Children.ToArray())
            {
                _session.Scene.RemoveChild(element);
            }

            _session.History.Commit();
        });

        SceneReload.FromDisk(_session, _session.Scene.Uri!, honorLocks: false);
        _session.Invoke(() =>
        {
            Assert.That(_session.History.Undo(), Is.True);
            Assert.That(_session.Scene.Children, Is.Empty);
            Assert.That(_session.History.Undo(), Is.True);
            sync.ReconcileAll();
        });

        Assert.That(_session.Scene.Children.Select(e => e.Name.Value), Is.EquivalentTo(new[] { "film", "one", "three" }));
    }

    [Test]
    public void Reload_without_saved_parts_forgets_the_unsaved_deletion_of_a_new_clip()
    {
        WriteFilm(SavedClips[..2]);
        Add();
        _session.Save(skipConflictCheck: false);
        string path = _session.Scene.Uri!.LocalPath;
        JsonObject scene = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.That(scene.Remove("SourceParts"), Is.True);
        File.WriteAllText(path, scene.ToJsonString());
        WriteFilm(SavedClips);
        Reopen();
        Assert.That(Holds("old"), Is.True);

        _session.Invoke(() =>
        {
            _session.Scene.RemoveChild(Named("old"));
            foreach (Element element in _session.Scene.Children.ToArray())
            {
                _session.Scene.RemoveChild(element);
            }
        });

        Reload();

        Assert.That(_session.Scene.Children.Select(e => e.Name.Value), Is.EquivalentTo(new[] { "film", "one", "three", "old" }));
    }

    [Test]
    public void A_clip_that_was_deleted_and_saved_stays_deleted_through_reload_from_disk()
    {
        PlaceAndSave();
        _session.Invoke(() => _session.Scene.RemoveChild(Named("old")));
        _session.Save(skipConflictCheck: false);
        // The file still has the clip, with another default for the text.
        WritePage("Hi", "a.mp3", "4", SavedClips);

        Reload();
        Reload();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Holds("old"), Is.False);
            Assert.That(TitleOf("three"), Is.EqualTo("Hi"));
        }
    }

    [Test]
    public void With_a_save_in_between_the_next_call_changes_nothing_and_says_nothing_again()
    {
        PlaceAndSave();
        // A start that names a clip the file does not have is said each time the file is read.
        WriteFirstEdit(Clip("late", "nothing + 1", 4));
        Assert.That(Reload().Compositions!.Single().Notes, Has.Some.Contains("late"));
        _session.Save(skipConflictCheck: false);
        string[] saved = Described();

        ReloadFromDiskResponse again = Reload();

        using (Assert.EnterMultipleScope())
        {
            // Reading the files of the scene again can list the elements in another order, and nothing else differs.
            Assert.That(again.Operations.Keys, Is.All.EqualTo("move-child"));
            Assert.That(again.Compositions, Is.Null, "the file is not read again");
            Assert.That(Described(), Is.EqualTo(saved));
        }
    }

    [Test]
    public async Task Undo_takes_back_what_the_call_did()
    {
        PlaceAndSave();
        WriteFirstEdit();
        Reload();
        WriteFirstEdit(Clip("four", "3", 7));
        string[] before = Described();
        int undoCount = _session.History.UndoCount;

        Reload();
        AssertFirstEditIsThere("after the 2nd call");
        Assert.That(Holds("four"), Is.True);
        await new HistoryTools(_manager).Undo(_session.History.UndoCount - undoCount);

        Assert.That(Described(), Is.EqualTo(before));
    }

    [Test]
    public async Task Undo_of_several_steps_in_one_call_takes_back_what_followed_from_each()
    {
        WritePage("Hello", "a.mp3", "4", Clip("one", "0", 1, "2.5"), Clip("two", "one + 0.5", 1));
        Add();
        string[] before = Described();
        string html = File.ReadAllText(_file);

        // "two" moves with the end of "one", and is moved itself after that.
        Edit("one", new JsonObject { [nameof(Element.Length)] = 1 });
        Assert.That(Named("two").Start.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
        Edit("two", new JsonObject { [nameof(Element.Start)] = 3 });
        await new HistoryTools(_manager).Undo(2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Described(), Is.EqualTo(before));
            Assert.That(File.ReadAllText(_file), Is.EqualTo(html));
        }
    }

    private void Edit(string name, JsonObject change)
    {
        change["Id"] = Named(name).Id.Value.ToString();
        ApplyEdit(change);
    }
}
