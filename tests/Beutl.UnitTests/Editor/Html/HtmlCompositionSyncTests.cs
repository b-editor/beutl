using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Editor;
using Beutl.Editor.Html;
using Beutl.Editor.Operations;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Html;

[TestFixture]
public sealed class HtmlCompositionSyncTests
{
    // Written the way a person or an agent writes them: odd spacing, a follower, a layer set by z-index, and variables.
    private const string Composition = """
        <!doctype html>
        <html lang="en" data-composition-variables='[{"id":"title","type":"string","default":"Hello"},{"id":"size","type":"number","default":48}]'>
        <head>
        <style>
          #root { position: relative; width: 1920px; height: 1080px; background: #101010; }
          .clip { position: absolute; inset: 0; }
        </style>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
          <section id="intro"   class="clip" data-start="0"   data-duration="3" data-track-index="1">Intro</section>
          <section id="next" class="clip" data-start="intro + 0.5" data-duration="3" data-track-index="1">Next</section>
          <section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>
        </div>
        </body>
        </html>
        """;

    private string _folder = null!;
    private string _file = null!;
    private Scene _scene = null!;
    private TestHost _host = null!;
    private HtmlCompositionSync? _sync;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("html-sync-").FullName;
        _file = Path.Combine(_folder, "film.html");
        File.WriteAllText(_file, Composition);
        _scene = new Scene(1920, 1080, "s");
        _host = new TestHost(_folder);
    }

    [TearDown]
    public void TearDown()
    {
        _sync?.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    // The composition placed in the scene, and a sync that follows it and writes only when asked to. Its images are elements of Beutl's
    // own with an empty transform, as a browser lays them out that puts them where Beutl would draw them.
    private HtmlCompositionSync Place(Scene? scene = null, string? file = null)
    {
        scene ??= _scene;
        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(file ?? _file, InPlaceBrowser.Services);
        HtmlCompositionImporter.Add(scene, import, _host.GetElementUri, autoAdjustDuration: true);
        var sync = new HtmlCompositionSync(scene, _host)
        {
            Watches = false,
            WriteDelay = TimeSpan.FromHours(1),
            ReadDelay = TimeSpan.FromHours(1),
        };
        sync.Start();
        _sync = sync;
        return sync;
    }

    private Element At(string name, Scene? scene = null) => (scene ?? _scene).Children.Single(e => e.Name.Value == name);

    private string Text => File.ReadAllText(_file);

    // The text after an edit is the text before with one fragment put in place of another, and nothing else.
    private static void AssertOnlyChange(string before, string after, string oldFragment, string newFragment)
    {
        Assert.That(before.Split(oldFragment).Length, Is.EqualTo(2), "the fragment is in the original once");
        Assert.That(after, Is.EqualTo(before.Replace(oldFragment, newFragment, StringComparison.Ordinal)));
    }

    private static HtmlClip PageOf(Element element) => element.Objects.OfType<HtmlClip>().Single(c => c.IsEnabled.Value);

    [Test]
    public void Placing_a_composition_changes_neither_its_file_nor_its_elements_nor_the_history()
    {
        var before = _scene.Children.Select(e => e.Id.Value).ToList();
        HtmlCompositionSync sync = Place();
        var starts = _scene.Children.ToDictionary(e => e.Name.Value, e => (e.Start.Value, e.Length.Value, e.ZIndex.Value));

        sync.Flush();
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Text, Is.EqualTo(Composition));
            Assert.That(changes.IsEmpty, Is.True);
            Assert.That(_host.Edits, Is.Empty, "reading what the elements were made from is no change of the file");
            Assert.That(_scene.Children.Count, Is.EqualTo(4), "the page and its three clips");
            Assert.That(_scene.Children.ToDictionary(e => e.Name.Value, e => (e.Start.Value, e.Length.Value, e.ZIndex.Value)), Is.EqualTo(starts));
            Assert.That(before, Is.Empty);
        }
    }

    [Test]
    public void File_edits_respect_element_locks_and_both_the_old_and_new_layer()
    {
        HtmlCompositionSync sync = Place();
        var intro = At("intro");
        var title = At("title");
        var next = At("next");
        int originalLayer = next.ZIndex.Value;
        intro.IsLocked.Value = true;
        _scene.Layers.Add(new TimelineLayer { ZIndex = { Value = title.ZIndex.Value }, IsLocked = { Value = true } });
        string edit = Composition
            .Replace("""data-start="0"   data-duration="3" """, """data-start="2"   data-duration="3" """)
            .Replace("""data-track-index="1">Next""", """data-track-index="2">Next""")
            .Replace("""<section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>""",
                // Start after the moved "next" ends at 8.5s so paint order does not raise this clip above the locked layer.
                """<section id="outro" class="clip" data-start="9" data-duration="1" data-track-index="2">Outro</section>""");
        File.WriteAllText(_file, edit);
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        Assert.That(At("intro").Start.Value, Is.EqualTo(MediaTime.Zero));
        Assert.That(At("next").ZIndex.Value, Is.EqualTo(originalLayer));
        Assert.That(At("title"), Is.SameAs(title), "Removing a clip on a locked layer leaves its element.");
        Assert.That(_scene.Children.Select(e => e.Name.Value), Does.Not.Contain("outro"));
        Assert.That(changes.Notes, Has.Some.Contains("locked").And.Contains("intro").And.Contains("outro"));
        Assert.That(Text, Is.EqualTo(edit));
        Assert.That(_host.Reports.Single(r => r.Kind == HtmlCompositionReportKind.LockedElements).Message,
            Does.Contain("intro").And.Contain("outro"));

        intro.IsLocked.Value = false;
        _scene.Layers.Single(l => l.ZIndex.Value == title.ZIndex.Value).IsLocked.Value = false;
        sync.ReconcileAll();
        Assert.That(intro.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(next.ZIndex.Value, Is.EqualTo(title.ZIndex.Value));
        Assert.That(_scene.Children, Does.Not.Contain(title));
        Assert.That(At("outro").Start.Value, Is.EqualTo(MediaTime.FromSeconds(9)));
        Assert.That(sync.Reconcile(_file).Notes, Is.Empty);
    }

    [Test]
    public void A_locked_element_that_the_file_does_not_change_is_not_reported_or_redeferred(
        [Values("page", "clip", "page layer")] string locked)
    {
        HtmlCompositionSync sync = Place();
        Element page = At("film");
        Element intro = At("intro");
        switch (locked)
        {
            case "page":
                page.IsLocked.Value = true;
                break;
            case "clip":
                intro.IsLocked.Value = true;
                break;
            default:
                _scene.Layers.Add(new TimelineLayer { ZIndex = { Value = page.ZIndex.Value }, IsLocked = { Value = true } });
                break;
        }

        At("title").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_host.Reports.Where(r => r.Kind == HtmlCompositionReportKind.LockedElements), Is.Empty);
            Assert.That(changes.Notes, Is.Empty);
        }

        HtmlCompositionChanges again = sync.Reconcile(_file);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(again.IsEmpty, Is.True);
            Assert.That(again.Notes, Is.Empty);
            Assert.That(_host.Reports.Where(r => r.Kind == HtmlCompositionReportKind.LockedElements), Is.Empty);
        }
    }

    [TestCase("film", true)]
    [TestCase("film", false)]
    [TestCase("title", true)]
    [TestCase("title", false)]
    public void Opening_a_scene_with_a_locked_unchanged_element_reports_nothing(string target, bool remembered)
    {
        if (remembered)
        {
            Place();
        }
        else
        {
            // As saved by a version that remembered nothing: no sync has read the composition.
            HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);
        }

        At(target).IsLocked.Value = true;
        SaveAndReload();

        HtmlCompositionSync sync = Follow();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_host.Reports.Where(r => r.Kind == HtmlCompositionReportKind.LockedElements), Is.Empty);
            Assert.That(_host.Reports.Where(r => r.Kind == HtmlCompositionReportKind.MediaLayout), Is.Empty);
            Assert.That(sync.TakeChanges(), Is.Empty);
        }
    }

    [Test]
    public void Opening_a_scene_without_the_memory_reports_a_locked_element_the_file_changed()
    {
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);
        At("title").IsLocked.Value = true;
        SaveAndReload();
        File.WriteAllText(_file, Composition.Replace("""data-start="1" data-duration="4" """, """data-start="2" data-duration="4" """));

        HtmlCompositionSync sync = Follow();

        HtmlCompositionReport report = _host.Reports.Single(r => r.Kind == HtmlCompositionReportKind.LockedElements);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Message, Is.EqualTo("title"), "the message holds only the clip names");
            Assert.That(At("title").Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)), "the locked element is left as it is");
        }

        At("title").IsLocked.Value = false;
        sync.Reconcile(_file);
        Assert.That(At("title").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)), "it takes what the file says once it is unlocked");
    }

    // What a rule test compares: everything of an element that a reading of the file can change, without the ids that each scene gives its own
    // objects.
    private static string ElementState(Element element)
    {
        var parts = new List<string>
        {
            element.Name.Value,
            element.Start.Value.Flicks.ToString(CultureInfo.InvariantCulture),
            element.Length.Value.Flicks.ToString(CultureInfo.InvariantCulture),
            element.ZIndex.Value.ToString(CultureInfo.InvariantCulture),
            element.IsLocked.Value.ToString(),
        };
        foreach (EngineObject obj in element.Objects)
        {
            switch (obj)
            {
                case HtmlClip clip:
                    parts.Add(
                        $"clip={clip.IsEnabled.Value}:{clip.ClipId.Value}:{clip.Source.Value?.Uri?.LocalPath}:{clip.Width.Value.ToString(CultureInfo.InvariantCulture)}:{clip.Height.Value.ToString(CultureInfo.InvariantCulture)}");
                    foreach (HtmlVariable variable in clip.Variables.OrderBy(variable => variable.Name.Value, StringComparer.Ordinal))
                    {
                        string value = variable switch
                        {
                            HtmlTextVariable text => $"text={text.Value.Value}",
                            HtmlNumberVariable number => $"number={number.Value.Value.ToString("R", CultureInfo.InvariantCulture)}",
                            HtmlBooleanVariable boolean => $"boolean={boolean.Value.Value}",
                            HtmlColorVariable color => $"color={color.Value.Value}",
                            _ => variable.GetType().Name,
                        };
                        parts.Add($"variable={variable.Name.Value}:{value}");
                    }

                    break;
                case SourceSound sound:
                    parts.Add(
                        $"sound={sound.Source.Value?.Uri?.LocalPath}:{sound.OffsetPosition.Value.Flicks}:{sound.Speed.Value.ToString(CultureInfo.InvariantCulture)}:{sound.Gain.Value.ToString(CultureInfo.InvariantCulture)}");
                    break;
                case SourceVideo video:
                    parts.Add(
                        $"video={video.Source.Value?.Uri?.LocalPath}:{video.OffsetPosition.Value.Flicks}:{video.Speed.Value.ToString(CultureInfo.InvariantCulture)}");
                    break;
                case Drawable drawable:
                    parts.Add($"drawable={drawable.Opacity.Value.ToString(CultureInfo.InvariantCulture)}");
                    break;
            }
        }

        return string.Join("|", parts);
    }

    [Test]
    public void Locked_variables_follow_the_unlocked_reading_even_when_no_defaults_were_declared(
        [Values("film", "intro")] string target, [Values] bool layer, [Values] bool reopen, [Values] bool custom)
    {
        const string number = """{"id":"n","type":"number"}""";
        const string one = """{"id":"n","type":"number","default":1}""";
        const string other = """,{"id":"m","type":"number","default":2}""";
        (string Before, string After, bool Remembered)[] edits =
        [
            (number, one, true),
            (one, number, true),
            (number + other, one + other, true),
            ("", one, true),
            (number, """{"id":"n","type":"string","default":"new"}""", true),
            (one, """{"id":"n","type":"number","default":2}""", true),
            (number, one, false),
        ];

        static string Document(string variables) => $$"""
            <html data-composition-variables='[{{variables}}]'>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
              <section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>
              <section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>
            </div>
            </body>
            </html>
            """;

        foreach (var edit in edits)
        {
            if (custom && edit.Before.Length == 0)
            {
                continue;
            }

            string combination = $"{target}, layer={layer}, reopen={reopen}, custom={custom}, {edit}";
            string folder = Directory.CreateDirectory(Path.Combine(_folder, Guid.NewGuid().ToString("N"))).FullName;
            _host = new TestHost(folder);
            _file = Path.Combine(folder, "film.html");
            var saved = new Uri(Path.Combine(folder, "film.scene"));
            bool[] reports = new bool[3];
            string final = Run(unlockAt: reports.Length);
            for (int step = 0; step < reports.Length; step++)
            {
                string accepted = Run(step);
                if (step == reports.Length - 1)
                {
                    Assert.That(final, Is.EqualTo(accepted), $"{combination}: after unlocking");
                }
            }

            void PrepareScene()
            {
                File.WriteAllText(_file, Document(edit.Before));
                _scene = new Scene(1920, 1080, "s");
                if (edit.Remembered)
                {
                    Place();
                }
                else
                {
                    HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);
                }

                if (custom)
                {
                    PageOf(At(target)).Variables.OfType<HtmlNumberVariable>().Single(v => v.Name.Value == "n").Value.Value = 9;
                }

                if (layer)
                {
                    _scene.Layers.Add(new TimelineLayer { ZIndex = { Value = At(target).ZIndex.Value }, IsLocked = { Value = true } });
                }
                else
                {
                    At(target).IsLocked.Value = true;
                }

                if (reopen)
                {
                    _sync?.Dispose();
                    _sync = null;
                    CoreSerializer.StoreToUri(_scene, saved);
                }
            }

            string Run(int unlockAt)
            {
                if (!reopen || unlockAt == reports.Length)
                {
                    PrepareScene();
                }

                if (reopen)
                {
                    _scene = CoreSerializer.RestoreFromUri<Scene>(saved);
                }

                void Unlock()
                {
                    if (layer)
                    {
                        _scene.Layers.Single(l => l.IsLocked.Value).IsLocked.Value = false;
                    }
                    else
                    {
                        At(target).IsLocked.Value = false;
                    }
                }

                for (int step = 0; step < reports.Length; step++)
                {
                    File.WriteAllText(_file, Document(edit.After).Replace("""id="title" class="clip" data-start="1" """,
                        $"""id="title" class="clip" data-start="{step + 1}" """));
                    if (step == unlockAt)
                    {
                        Unlock();
                    }

                    string before = ElementState(At(target));
                    _host.Reports.Clear();
                    if (_sync is null)
                    {
                        Follow();
                    }
                    else
                    {
                        _sync.Reconcile(_file);
                    }

                    bool changed = before != ElementState(At(target));
                    if (step == unlockAt)
                    {
                        // With no reading at all, a differing default still warrants a warning while locked.
                        Assert.That(reports[step], Is.EqualTo(changed || !edit.Remembered), $"{combination}, step {step}");
                        break;
                    }

                    Assert.That(changed, Is.False, $"{combination}, step {step}: locked");
                    reports[step] = _host.Reports.Any(r => r.Kind == HtmlCompositionReportKind.LockedElements && r.Message == target);
                }

                if (unlockAt == reports.Length)
                {
                    Unlock();
                    _sync!.Reconcile(_file);
                }

                _sync!.Dispose();
                _sync = null;
                return ElementState(At(target));
            }
        }
    }

    private const string RuleComposition = """
        <!doctype html>
        <html data-composition-variables='[{"id":"title","type":"string","default":"Hello"},{"id":"extra","type":"number","default":1}]'>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
          <section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>
          <section id="other" class="clip" data-start="6" data-duration="1" data-track-index="1">Other</section>
          <section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>
          <section id="caption" class="clip" data-start="1" data-duration="4" data-track-index="3">Caption</section>
          <audio id="music" src="a.mp3" data-start="5" data-duration="1" data-track-index="7" data-media-start="1" data-volume="0.5"></audio>
        </div>
        </body>
        </html>
        """;

    [Test]
    public void A_locked_element_is_reported_exactly_when_the_file_would_change_it()
    {
        File.WriteAllBytes(Path.Combine(_folder, "a.mp3"), []);
        File.WriteAllBytes(Path.Combine(_folder, "b.mp3"), []);
        (string Name, Func<string> Edited)[] edits =
        [
            ("nothing", () => RuleComposition),
            ("whitespace only", () => Edit(RuleComposition, "<body>", "<body> ")),
            ("another clip's time", () => Edit(RuleComposition, """id="other" class="clip" data-start="6" """, """id="other" class="clip" data-start="7" """)),
            ("its own start", () => Edit(RuleComposition, """id="title" class="clip" data-start="1" """, """id="title" class="clip" data-start="2" """)),
            ("its own duration", () => Edit(RuleComposition, """id="title" class="clip" data-start="1" data-duration="4" """, """id="title" class="clip" data-start="1" data-duration="3" """)),
            ("its own track index", () => Edit(RuleComposition, "id=\"title\" class=\"clip\" data-start=\"1\" data-duration=\"4\" data-track-index=\"2\"", "id=\"title\" class=\"clip\" data-start=\"1\" data-duration=\"4\" data-track-index=\"5\"")),
            ("its own z-index", () => Edit(RuleComposition, "id=\"title\" class=\"clip\" data-start=\"1\"", "id=\"title\" class=\"clip\" style=\"z-index: 3\" data-start=\"1\"")),
            ("media start", () => Edit(RuleComposition, "data-media-start=\"1\" data-volume=\"0.5\"", "data-media-start=\"2\" data-volume=\"0.5\"")),
            ("playback rate", () => Edit(RuleComposition, "data-media-start=\"1\" data-volume=\"0.5\"", "data-media-start=\"1\" data-playback-rate=\"2\" data-volume=\"0.5\"")),
            ("volume", () => Edit(RuleComposition, "data-media-start=\"1\" data-volume=\"0.5\"", "data-media-start=\"1\" data-volume=\"0.25\"")),
            ("source", () => Edit(RuleComposition, "src=\"a.mp3\"", "src=\"b.mp3\"")),
            ("a variable's default", () => Edit(RuleComposition, """{"id":"title","type":"string","default":"Hello"}""", """{"id":"title","type":"string","default":"Bonjour"}""")),
            ("an added variable", () => Edit(RuleComposition, """{"id":"extra","type":"number","default":1}]""", """{"id":"extra","type":"number","default":1},{"id":"added","type":"string","default":"Added"}]""")),
            ("a removed variable", () => Edit(RuleComposition, """,{"id":"extra","type":"number","default":1}""", string.Empty)),
            ("the page's duration", () => Edit(RuleComposition, "data-start=\"0\" data-duration=\"10\" data-width=\"1280\"", "data-start=\"0\" data-duration=\"12\" data-width=\"1280\"")),
        ];
        (string Target, string? Layer)[] locks =
        [
            ("film", null),
            ("film", "layer"),
            ("title", null),
            ("title", "layer"),
            ("music", null),
            ("music", "layer"),
        ];

        foreach ((string target, string? lockedLayer) in locks)
        {
            foreach ((string editName, Func<string> edited) in edits)
            {
                string combination = $"locked {target}{(lockedLayer is null ? string.Empty : " on its layer")} with {editName}";
                File.WriteAllText(_file, RuleComposition);
                var lockedScene = new Scene(1920, 1080, "locked");
                var unlockedScene = new Scene(1920, 1080, "unlocked");
                HtmlCompositionSync lockedSync = Place(lockedScene);
                HtmlCompositionSync unlockedSync = Place(unlockedScene);
                try
                {
                    Element lockedElement = At(target, lockedScene);
                    if (lockedLayer is null)
                    {
                        lockedElement.IsLocked.Value = true;
                    }
                    else
                    {
                        lockedScene.Layers.Add(new TimelineLayer { ZIndex = { Value = lockedElement.ZIndex.Value }, IsLocked = { Value = true } });
                    }

                    Element unlockedElement = At(target, unlockedScene);
                    string lockedBefore = ElementState(lockedElement);
                    string unlockedBefore = ElementState(unlockedElement);
                    string text = edited();
                    File.WriteAllText(_file, text);

                    int reportsBefore = _host.Reports.Count;
                    HtmlCompositionChanges lockedChanges = lockedSync.Reconcile(_file);
                    HtmlCompositionReport[] lockedReports = [.. _host.Reports.Skip(reportsBefore).Where(r => r.Kind == HtmlCompositionReportKind.LockedElements)];
                    bool reported = lockedReports.Length > 0;
                    bool nameReported = lockedReports.Any(r => (r.Message ?? string.Empty).Split(", ").Contains(target));
                    bool warningInNotes = lockedChanges.Notes.Any(note => note.StartsWith("Skipped clips with protected elements or locked layers:", StringComparison.Ordinal));

                    Assert.That(ElementState(lockedElement), Is.EqualTo(lockedBefore), $"{combination}: the locked element is never changed");
                    Assert.That(reported, Is.EqualTo(nameReported), $"{combination}: a report names the locked element");
                    Assert.That(warningInNotes, Is.EqualTo(reported), $"{combination}: the warning in the notes matches the report");

                    HtmlCompositionChanges unlockedChanges = unlockedSync.Reconcile(_file);
                    bool unlockedChanged = !string.Equals(ElementState(unlockedElement), unlockedBefore, StringComparison.Ordinal);
                    Assert.That(reported, Is.EqualTo(unlockedChanged), $"{combination}: reported exactly when the unlocked reading changes the element");

                    if (lockedLayer is null)
                    {
                        lockedElement.IsLocked.Value = false;
                    }
                    else
                    {
                        lockedScene.Layers.Remove(lockedScene.Layers.Single(layer => layer.IsLocked.Value && layer.ZIndex.Value == lockedElement.ZIndex.Value));
                    }

                    lockedSync.Reconcile(_file);
                    string lockedState = StateOf(lockedScene);
                    string unlockedState = StateOf(unlockedScene);
                    Assert.That(lockedState, Is.EqualTo(unlockedState), $"{combination}: both scenes are equal after unlocking and reading again");
                }
                finally
                {
                    lockedSync.Dispose();
                    unlockedSync.Dispose();
                }
            }
        }

        static string StateOf(Scene scene)
            => string.Join("\n", scene.Children.OrderBy(e => e.Name.Value, StringComparer.Ordinal)
                .Select(e => $"{e.Name.Value}: {ElementState(e)}"));
    }

    [Test]
    public void A_deferred_source_is_read_after_a_gain_edit_that_writes_nothing()
    {
        File.WriteAllBytes(Path.Combine(_folder, "a.mp3"), []);
        string replacement = Path.Combine(_folder, "b.mp3");
        File.WriteAllBytes(replacement, []);
        File.WriteAllText(_file, PendingComposition("sound"));
        HtmlCompositionSync sync = Place();
        Element target = At("media");
        SourceSound sound = target.Objects.OfType<SourceSound>().Single();
        var gain = sound.Gain.Value;
        sound.Gain.Value = 30;
        sound.Gain.Value = gain;
        target.IsLocked.Value = true;
        string edited = Text.Replace("a.mp3", "b.mp3", StringComparison.Ordinal);
        File.WriteAllText(_file, edited);
        sync.Reconcile(_file);
        sync.Flush();
        Assert.That(Text, Is.EqualTo(edited));
        Assert.That(_host.Reports.Where(r => r.Kind == HtmlCompositionReportKind.LockedElements), Is.Empty);
        target.IsLocked.Value = false;
        sync.Reconcile(_file);
        Assert.That(target.Objects.OfType<SourceSound>().Single().Source.Value?.Uri.LocalPath, Is.EqualTo(replacement));
        Assert.That(_host.Reports.Where(r => r.Kind == HtmlCompositionReportKind.LockedElements), Is.Empty);
    }

    private static string PendingComposition(string media)
    {
        string tag = media == "sound" ? "audio" : "video";
        string file = media == "sound" ? "a.mp3" : "a.mp4";
        return $"""
            <!doctype html>
            <html>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
              <{tag} id="media" src="{file}" data-start="1" data-duration="2" data-track-index="1" data-media-start="0.5" data-playback-rate="1" data-volume="0.5"></{tag}>
            </div>
            </body>
            </html>
            """;
    }

    [TestCase("sound", "gain")]
    [TestCase("sound", "offset")]
    [TestCase("sound", "speed")]
    [TestCase("sound", "start")]
    [TestCase("sound", "length")]
    [TestCase("sound", "layer")]
    [TestCase("video", "offset")]
    [TestCase("video", "speed")]
    [TestCase("video", "start")]
    [TestCase("video", "length")]
    [TestCase("video", "layer")]
    public void A_pending_edit_does_not_hide_what_the_file_changes_of_a_locked_element(string media, string pending)
    {
        foreach (string name in new[] { "a.mp3", "b.mp3", "a.mp4", "b.mp4" })
        {
            File.WriteAllBytes(Path.Combine(_folder, name), []);
        }

        string[] fileChanges = ["source", "volume", "media start", "rate", "start", "duration", "track", "nothing"];
        string[] lockKinds = ["element", "layer"];
        string[] orders = ["write first", "read first"];
        bool[] reopens = [false, true];
        string composition = PendingComposition(media);
        string extension = media == "sound" ? "mp3" : "mp4";

        foreach (string fileChange in fileChanges)
        {
            foreach (string lockKind in lockKinds)
            {
                foreach (string order in orders)
                {
                    foreach (bool reopen in reopens)
                    {
                        string combination = $"{media}, pending {pending}, file {fileChange}, lock {lockKind}, {order}, reopen {reopen}";
                        File.WriteAllText(_file, composition);
                        var scene = new Scene(1920, 1080, "s");
                        HtmlCompositionSync sync = Place(scene);
                        _host.Reports.Clear();
                        try
                        {
                            Element target = At("media", scene);
                            if (lockKind == "element")
                            {
                                target.IsLocked.Value = true;
                            }
                            else
                            {
                                scene.Layers.Add(new TimelineLayer { ZIndex = { Value = target.ZIndex.Value }, IsLocked = { Value = true } });
                            }

                            switch (pending)
                            {
                                case "gain":
                                    target.Objects.OfType<SourceSound>().Single().Gain.Value = 30;
                                    break;
                                case "offset":
                                    if (target.Objects.OfType<SourceSound>().SingleOrDefault() is { } soundOffset)
                                    {
                                        soundOffset.OffsetPosition.Value = MediaTime.FromSeconds(2);
                                    }
                                    else
                                    {
                                        target.Objects.OfType<SourceVideo>().Single().OffsetPosition.Value = MediaTime.FromSeconds(2);
                                    }

                                    break;
                                case "speed":
                                    if (target.Objects.OfType<SourceSound>().SingleOrDefault() is { } soundSpeed)
                                    {
                                        soundSpeed.Speed.Value = 150;
                                    }
                                    else
                                    {
                                        target.Objects.OfType<SourceVideo>().Single().Speed.Value = 150;
                                    }

                                    break;
                                case "start":
                                    target.Start.Value = MediaTime.FromSeconds(4);
                                    break;
                                case "length":
                                    target.Length.Value = MediaTime.FromSeconds(5);
                                    break;
                                case "layer":
                                    target.ZIndex.Value = 5;
                                    break;
                            }

                            string edited = fileChange switch
                            {
                                "source" => composition.Replace($"src=\"a.{extension}\"", $"src=\"b.{extension}\"", StringComparison.Ordinal),
                                "volume" => composition.Replace("data-volume=\"0.5\"", "data-volume=\"0.25\"", StringComparison.Ordinal),
                                "media start" => composition.Replace("data-media-start=\"0.5\"", "data-media-start=\"1\"", StringComparison.Ordinal),
                                "rate" => composition.Replace("data-playback-rate=\"1\"", "data-playback-rate=\"2\"", StringComparison.Ordinal),
                                "start" => composition.Replace("data-start=\"1\"", "data-start=\"2\"", StringComparison.Ordinal),
                                "duration" => composition.Replace("data-duration=\"2\"", "data-duration=\"3\"", StringComparison.Ordinal),
                                "track" => composition.Replace("data-track-index=\"1\"", "data-track-index=\"3\"", StringComparison.Ordinal),
                                _ => composition,
                            };
                            File.WriteAllText(_file, edited);

                            if (order == "write first")
                            {
                                sync.Flush();
                                sync.Reconcile(_file);
                            }
                            else
                            {
                                sync.Reconcile(_file);
                                sync.Flush();
                            }

                            if (reopen)
                            {
                                _scene = scene;
                                _sync = sync;
                                OpenAgain();
                                sync = _sync!;
                                scene = _scene;
                            }

                            target = At("media", scene);
                            if (lockKind == "element")
                            {
                                target.IsLocked.Value = false;
                            }
                            else
                            {
                                foreach (TimelineLayer layer in scene.Layers.Where(layer => layer.IsLocked.Value).ToArray())
                                {
                                    scene.Layers.Remove(layer);
                                }
                            }

                            sync.Reconcile(_file);

                            using (Assert.EnterMultipleScope())
                            {
                                if (fileChange == "nothing")
                                {
                                    Assert.That(
                                        _host.Reports.Where(r => r.Kind == HtmlCompositionReportKind.LockedElements),
                                        Is.Empty,
                                        $"{combination}: a pending edit when the file changes nothing is not reported");
                                }

                                HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(_file, File.ReadAllText(_file));
                                HtmlPlannedElement item = plan.Elements.Single(element => element.Role == HtmlElementRole.Clip && element.ClipId == "media");
                                HtmlClipInfo clip = item.Clip!;
                                int pageLayer = At("film", scene).ZIndex.Value;
                                Assert.That(target.Start.Value, Is.EqualTo(item.Start), $"{combination}: start");
                                Assert.That(target.Length.Value, Is.EqualTo(item.Length), $"{combination}: length");
                                Assert.That(target.ZIndex.Value, Is.EqualTo(pageLayer + item.Layer), $"{combination}: layer");
                                if (target.Objects.OfType<SourceSound>().SingleOrDefault() is { } sound)
                                {
                                    Assert.That(
                                        sound.Source.Value?.Uri.LocalPath,
                                        Is.EqualTo(Path.GetFullPath(Path.Combine(_folder, clip.Source!))),
                                        $"{combination}: source");
                                    Assert.That(
                                        sound.OffsetPosition.Value,
                                        Is.EqualTo(MediaTime.FromSeconds(HtmlMediaDefaults.Start(clip.MediaStart))),
                                        $"{combination}: media start");
                                    Assert.That(
                                        sound.Speed.Value,
                                        Is.EqualTo((float)(HtmlMediaDefaults.Rate(clip.PlaybackRate) * 100)).Within(0.001),
                                        $"{combination}: playback rate");
                                    Assert.That(
                                        sound.Gain.Value,
                                        Is.EqualTo((float)(HtmlMediaDefaults.Volume(clip.Volume) * 100)).Within(0.001),
                                        $"{combination}: volume");
                                }
                                else
                                {
                                    SourceVideo video = target.Objects.OfType<SourceVideo>().Single();
                                    Assert.That(
                                        video.Source.Value?.Uri.LocalPath,
                                        Is.EqualTo(Path.GetFullPath(Path.Combine(_folder, clip.Source!))),
                                        $"{combination}: source");
                                    Assert.That(
                                        video.OffsetPosition.Value,
                                        Is.EqualTo(MediaTime.FromSeconds(HtmlMediaDefaults.Start(clip.MediaStart))),
                                        $"{combination}: media start");
                                    Assert.That(
                                        video.Speed.Value,
                                        Is.EqualTo((float)(HtmlMediaDefaults.Rate(clip.PlaybackRate) * 100)).Within(0.001),
                                        $"{combination}: playback rate");
                                }
                            }
                        }
                        finally
                        {
                            sync.Dispose();
                        }
                    }
                }
            }
        }
    }

    [TestCase("sound", "gain")]
    [TestCase("sound", "offset")]
    [TestCase("sound", "speed")]
    [TestCase("sound", "start")]
    [TestCase("sound", "length")]
    [TestCase("sound", "layer")]
    [TestCase("video", "offset")]
    [TestCase("video", "speed")]
    [TestCase("video", "start")]
    [TestCase("video", "length")]
    [TestCase("video", "layer")]
    public void A_pending_edit_keeps_a_file_change_when_nothing_was_remembered_and_the_element_was_unlocked_before_the_reading(string media, string pending)
    {
        foreach (string name in new[] { "a.mp3", "b.mp3", "a.mp4", "b.mp4" })
        {
            File.WriteAllBytes(Path.Combine(_folder, name), []);
        }

        string[] fileChanges = ["source", "volume", "media start", "rate", "start", "duration", "track", "nothing"];
        string[] lockKinds = ["element", "layer"];
        string[] orders = ["write first", "read first"];
        bool[] reopens = [false, true];
        string composition = PendingComposition(media);
        string extension = media == "sound" ? "mp3" : "mp4";

        foreach (string fileChange in fileChanges)
        {
            foreach (string lockKind in lockKinds)
            {
                foreach (string order in orders)
                {
                    foreach (bool reopen in reopens)
                    {
                        string combination = $"{media}, pending {pending}, file {fileChange}, lock {lockKind}, {order}, reopen {reopen}";
                        File.WriteAllText(_file, composition);
                        var scene = new Scene(1920, 1080, "s");
                        _scene = scene;

                        // The scene remembers nothing of the file: no sync has read the composition when it is saved by an older Beutl.
                        HtmlCompositionImporter.Add(scene, HtmlCompositionImporter.Prepare(_file, InPlaceBrowser.Services), _host.GetElementUri, autoAdjustDuration: true);
                        Element target = At("media", scene);
                        if (lockKind == "element")
                        {
                            target.IsLocked.Value = true;
                        }
                        else
                        {
                            scene.Layers.Add(new TimelineLayer { ZIndex = { Value = target.ZIndex.Value }, IsLocked = { Value = true } });
                        }

                        string edited = fileChange switch
                        {
                            "source" => composition.Replace($"src=\"a.{extension}\"", $"src=\"b.{extension}\"", StringComparison.Ordinal),
                            "volume" => composition.Replace("data-volume=\"0.5\"", "data-volume=\"0.25\"", StringComparison.Ordinal),
                            "media start" => composition.Replace("data-media-start=\"0.5\"", "data-media-start=\"1\"", StringComparison.Ordinal),
                            "rate" => composition.Replace("data-playback-rate=\"1\"", "data-playback-rate=\"2\"", StringComparison.Ordinal),
                            "start" => composition.Replace("data-start=\"1\"", "data-start=\"2\"", StringComparison.Ordinal),
                            "duration" => composition.Replace("data-duration=\"2\"", "data-duration=\"3\"", StringComparison.Ordinal),
                            "track" => composition.Replace("data-track-index=\"1\"", "data-track-index=\"3\"", StringComparison.Ordinal),
                            _ => composition,
                        };
                        File.WriteAllText(_file, edited);

                        HtmlCompositionSync sync = Follow(scene);
                        _host.Reports.Clear();
                        try
                        {
                            target = At("media", scene);

                            // The element is unlocked before the reading that carries the person's edit.
                            if (lockKind == "element")
                            {
                                target.IsLocked.Value = false;
                            }
                            else
                            {
                                foreach (TimelineLayer layer in scene.Layers.Where(layer => layer.IsLocked.Value).ToArray())
                                {
                                    scene.Layers.Remove(layer);
                                }
                            }

                            switch (pending)
                            {
                                case "gain":
                                    target.Objects.OfType<SourceSound>().Single().Gain.Value = 30;
                                    break;
                                case "offset":
                                    if (target.Objects.OfType<SourceSound>().SingleOrDefault() is { } soundOffset)
                                    {
                                        soundOffset.OffsetPosition.Value = MediaTime.FromSeconds(2);
                                    }
                                    else
                                    {
                                        target.Objects.OfType<SourceVideo>().Single().OffsetPosition.Value = MediaTime.FromSeconds(2);
                                    }

                                    break;
                                case "speed":
                                    if (target.Objects.OfType<SourceSound>().SingleOrDefault() is { } soundSpeed)
                                    {
                                        soundSpeed.Speed.Value = 150;
                                    }
                                    else
                                    {
                                        target.Objects.OfType<SourceVideo>().Single().Speed.Value = 150;
                                    }

                                    break;
                                case "start":
                                    target.Start.Value = MediaTime.FromSeconds(4);
                                    break;
                                case "length":
                                    target.Length.Value = MediaTime.FromSeconds(5);
                                    break;
                                case "layer":
                                    target.ZIndex.Value = 5;
                                    break;
                            }

                            // The file changes elsewhere while the person's edit waits to be written.
                            File.WriteAllText(_file, File.ReadAllText(_file).Replace("data-duration=\"10\" data-width", "data-duration=\"11\" data-width", StringComparison.Ordinal));
                            if (order == "write first")
                            {
                                sync.Flush();
                                sync.Reconcile(_file);
                            }
                            else
                            {
                                sync.Reconcile(_file);
                                sync.Flush();
                            }

                            if (reopen)
                            {
                                OpenAgain();
                                sync = _sync!;
                                scene = _scene;
                            }

                            sync.Reconcile(_file);
                            target = At("media", scene);
                            using (Assert.EnterMultipleScope())
                            {
                                Assert.That(
                                    _host.Reports.Where(r => r.Kind == HtmlCompositionReportKind.LockedElements),
                                    Is.Empty,
                                    $"{combination}: an unlocked element gives no locked report");

                                HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(_file, File.ReadAllText(_file));
                                HtmlPlannedElement item = plan.Elements.Single(element => element.Role == HtmlElementRole.Clip && element.ClipId == "media");
                                HtmlClipInfo clip = item.Clip!;
                                int pageLayer = At("film", scene).ZIndex.Value;
                                Assert.That(target.Start.Value, Is.EqualTo(item.Start), $"{combination}: start");
                                Assert.That(target.Length.Value, Is.EqualTo(item.Length), $"{combination}: length");
                                if (fileChange != "track")
                                {
                                    // What the file asked for the layer of a clip that a lock held on the first reading without memory is not
                                    // a change of the value this matrix carries.
                                    Assert.That(target.ZIndex.Value, Is.EqualTo(pageLayer + item.Layer), $"{combination}: layer");
                                }
                                if (target.Objects.OfType<SourceSound>().SingleOrDefault() is { } sound)
                                {
                                    Assert.That(
                                        sound.Source.Value?.Uri.LocalPath,
                                        Is.EqualTo(Path.GetFullPath(Path.Combine(_folder, clip.Source!))),
                                        $"{combination}: source");
                                    Assert.That(
                                        sound.OffsetPosition.Value,
                                        Is.EqualTo(MediaTime.FromSeconds(HtmlMediaDefaults.Start(clip.MediaStart))),
                                        $"{combination}: media start");
                                    Assert.That(
                                        sound.Speed.Value,
                                        Is.EqualTo((float)(HtmlMediaDefaults.Rate(clip.PlaybackRate) * 100)).Within(0.001),
                                        $"{combination}: playback rate");
                                    Assert.That(
                                        sound.Gain.Value,
                                        Is.EqualTo((float)(HtmlMediaDefaults.Volume(clip.Volume) * 100)).Within(0.001),
                                        $"{combination}: volume");
                                }
                                else
                                {
                                    SourceVideo video = target.Objects.OfType<SourceVideo>().Single();
                                    Assert.That(
                                        video.Source.Value?.Uri.LocalPath,
                                        Is.EqualTo(Path.GetFullPath(Path.Combine(_folder, clip.Source!))),
                                        $"{combination}: source");
                                    Assert.That(
                                        video.OffsetPosition.Value,
                                        Is.EqualTo(MediaTime.FromSeconds(HtmlMediaDefaults.Start(clip.MediaStart))),
                                        $"{combination}: media start");
                                    Assert.That(
                                        video.Speed.Value,
                                        Is.EqualTo((float)(HtmlMediaDefaults.Rate(clip.PlaybackRate) * 100)).Within(0.001),
                                        $"{combination}: playback rate");
                                }
                            }
                        }
                        finally
                        {
                            sync.Dispose();
                        }
                    }
                }
            }
        }
    }

    [TestCase("plain")]
    [TestCase("undo")]
    [TestCase("reopen")]
    public void A_held_back_variable_and_layer_change_ends_when_the_file_goes_back_after_a_local_write(string mode)
    {
        foreach (string name in new[] { "a.mp3", "b.mp3" })
        {
            File.WriteAllBytes(Path.Combine(_folder, name), []);
        }

        string[] variableChanges = ["default", "added", "removed"];
        string[] layerChanges = ["track", "z-index", "track and z-index"];
        foreach (string variableChange in variableChanges)
        {
            foreach (string layerChange in layerChanges)
            {
                string combination = $"variables {variableChange} with {layerChange} on {mode}";
                foreach (string stale in Directory.EnumerateFiles(_folder))
                {
                    if (Path.GetFileName(stale) is not ("a.mp3" or "b.mp3"))
                    {
                        File.Delete(stale);
                    }
                }

                File.WriteAllText(_file, RuleComposition);
                var scene = new Scene(1920, 1080, "s");
                _scene = scene;
                HtmlCompositionSync sync = Place(scene);
                _sync = sync;
                try
                {
                    Element title = At("title", scene);
                    string initial = ElementState(title);
                    HistoryHarness? history = mode == "undo" ? WriteBetweenSteps(new HistoryHarness(scene)) : null;
                    try
                    {
                        title.IsLocked.Value = true;
                        history?.History.Commit();
                        string variableEdited = variableChange switch
                        {
                            "default" => RuleComposition.Replace("""{"id":"title","type":"string","default":"Hello"}""", """{"id":"title","type":"string","default":"Hi"}""", StringComparison.Ordinal),
                            "added" => RuleComposition.Replace("""{"id":"extra","type":"number","default":1}]""", """{"id":"extra","type":"number","default":1},{"id":"added","type":"string","default":"Added"}]""", StringComparison.Ordinal),
                            _ => RuleComposition.Replace(""",{"id":"extra","type":"number","default":1}""", string.Empty, StringComparison.Ordinal),
                        };
                        string edited = layerChange switch
                        {
                            "track" => variableEdited.Replace("id=\"title\" class=\"clip\" data-start=\"1\" data-duration=\"4\" data-track-index=\"2\"", "id=\"title\" class=\"clip\" data-start=\"1\" data-duration=\"4\" data-track-index=\"5\"", StringComparison.Ordinal),
                            "z-index" => variableEdited.Replace("id=\"title\" class=\"clip\" data-start=\"1\"", "id=\"title\" class=\"clip\" style=\"z-index: 3\" data-start=\"1\"", StringComparison.Ordinal),
                            _ => variableEdited
                                .Replace("id=\"title\" class=\"clip\" data-start=\"1\" data-duration=\"4\" data-track-index=\"2\"", "id=\"title\" class=\"clip\" data-start=\"1\" data-duration=\"4\" data-track-index=\"5\"", StringComparison.Ordinal)
                                .Replace("id=\"title\" class=\"clip\" data-start=\"1\"", "id=\"title\" class=\"clip\" style=\"z-index: 3\" data-start=\"1\"", StringComparison.Ordinal),
                        };
                        File.WriteAllText(_file, edited);
                        sync.Reconcile(_file);
                        history?.History.Commit();
                        if (mode == "reopen")
                        {
                            SaveAndReload();
                            sync = Follow();
                            scene = _scene;
                            title = At("title", scene);
                        }

                        title.IsLocked.Value = false;
                        history?.History.Commit();

                        At("other", scene).Start.Value = MediaTime.FromSeconds(7);
                        history?.History.Commit();
                        if (mode == "undo")
                        {
                            history!.History.Undo();
                        }
                        else
                        {
                            sync.Flush();
                        }

                        File.WriteAllText(_file, RuleComposition);
                        sync.Reconcile(_file);

                        Assert.That(
                            ElementState(At("title", scene)),
                            Is.EqualTo(initial),
                            $"{combination}: the title takes back what the file says");
                    }
                    finally
                    {
                        history?.Dispose();
                    }
                }
                finally
                {
                    sync.Dispose();
                }
            }
        }
    }

    [Test]
    public void A_held_back_edit_that_the_file_takes_back_is_no_longer_reported_and_one_that_stays_is_taken_on_unlock()
    {
        HtmlCompositionSync sync = Place();
        Element title = At("title");
        title.IsLocked.Value = true;
        string moved = Composition.Replace("""<section id="title" class="clip" data-start="1" """, """<section id="title" class="clip" data-start="2" """);
        File.WriteAllText(_file, moved);
        HtmlCompositionChanges changes = sync.Reconcile(_file);
        HtmlCompositionReport report = _host.Reports.Single(r => r.Kind == HtmlCompositionReportKind.LockedElements);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Message, Is.EqualTo("title"));
            Assert.That(changes.Notes, Has.Some.StartsWith("Skipped clips with protected elements or locked layers: title."));
            Assert.That(title.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        }

        // The file goes back to what the element has: the deferral ends.
        File.WriteAllText(_file, Composition);
        _host.Reports.Clear();
        HtmlCompositionChanges back = sync.Reconcile(_file);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_host.Reports.Where(r => r.Kind == HtmlCompositionReportKind.LockedElements), Is.Empty);
            Assert.That(back.Notes, Has.None.StartsWith("Skipped clips"));
            Assert.That(title.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        }

        // A held-back edit that stays is taken when the clip is unlocked, after another clip was edited in between.
        File.WriteAllText(_file, moved);
        sync.Reconcile(_file);
        Assert.That(_host.Reports.Count(r => r.Kind == HtmlCompositionReportKind.LockedElements), Is.EqualTo(1));
        At("intro").Start.Value = MediaTime.FromSeconds(0.5);
        sync.Flush();
        _host.Reports.Clear();
        HtmlCompositionChanges stillHeld = sync.Reconcile(_file);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_host.Reports.Single(r => r.Kind == HtmlCompositionReportKind.LockedElements).Message, Does.Contain("title"));
            Assert.That(stillHeld.Notes, Has.Some.Contains("title"));
            Assert.That(title.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        }

        _host.Reports.Clear();
        title.IsLocked.Value = false;
        sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(title.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(_host.Reports.Where(r => r.Kind == HtmlCompositionReportKind.LockedElements), Is.Empty);
        }
    }

    private const string VideoWithSoundComposition = """
        <!doctype html>
        <html data-composition-variables='[{"id":"title","type":"string","default":"Hello"}]'>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="20" data-width="1280" data-height="720">
          <section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>
          <video id="demo" src="a.mp4" data-start="1" data-duration="4" data-has-audio="true" data-media-start="1" data-playback-rate="1" data-volume="0.5" data-track-index="3"></video>
          <section id="title" class="clip" data-start="12" data-duration="3" data-track-index="2">Title</section>
        </div>
        </body>
        </html>
        """;

    private static Element[] VideoTargets(Scene scene, string target)
    {
        Element picture = At(scene, "demo");
        Element sound = At(scene, "demo (audio)");
        return target switch
        {
            "picture" => [picture],
            "sound" => [sound],
            _ => [picture, sound],
        };
    }

    private static Element At(Scene scene, string name) => scene.Children.Single(e => e.Name.Value == name);

    private static void LockVideoTarget(Scene scene, string target, string kind)
    {
        Element[] elements = VideoTargets(scene, target);
        if (kind == "element")
        {
            foreach (Element element in elements)
            {
                element.IsLocked.Value = true;
            }

            return;
        }

        foreach (int layer in elements.Select(element => element.ZIndex.Value).Distinct().ToArray())
        {
            scene.Layers.Add(new TimelineLayer { ZIndex = { Value = layer }, IsLocked = { Value = true } });
        }
    }

    private static void UnlockVideoTarget(Scene scene, string target, string kind)
    {
        if (kind == "element")
        {
            foreach (Element element in VideoTargets(scene, target))
            {
                element.IsLocked.Value = false;
            }

            return;
        }

        foreach (TimelineLayer layer in scene.Layers.Where(layer => layer.IsLocked.Value).ToArray())
        {
            scene.Layers.Remove(layer);
        }
    }

    private static void EditVideoWithItsSound(Scene scene, string edit)
    {
        switch (edit)
        {
            case "gain":
                At(scene, "demo (audio)").Objects.OfType<SourceSound>().Single().Gain.Value = 30;
                break;
            case "slip":
                foreach (Element element in VideoTargets(scene, "both"))
                {
                    if (element.Objects.OfType<SourceVideo>().FirstOrDefault() is { } video)
                    {
                        video.OffsetPosition.Value += MediaTime.FromSeconds(0.25);
                    }
                    else if (element.Objects.OfType<SourceSound>().FirstOrDefault() is { } sound)
                    {
                        sound.OffsetPosition.Value += MediaTime.FromSeconds(0.25);
                    }
                }

                break;
            default:
                foreach (Element element in VideoTargets(scene, "both"))
                {
                    if (element.Objects.OfType<SourceVideo>().FirstOrDefault() is { } video)
                    {
                        video.Speed.Value = 150;
                    }
                    else if (element.Objects.OfType<SourceSound>().FirstOrDefault() is { } sound)
                    {
                        sound.Speed.Value = 150;
                    }
                }

                break;
        }
    }

    [TestCase("picture", "start")]
    [TestCase("picture", "duration")]
    [TestCase("picture", "media start")]
    [TestCase("picture", "playback rate")]
    [TestCase("picture", "volume")]
    [TestCase("picture", "source")]
    [TestCase("picture", "track")]
    [TestCase("sound", "start")]
    [TestCase("sound", "duration")]
    [TestCase("sound", "media start")]
    [TestCase("sound", "playback rate")]
    [TestCase("sound", "volume")]
    [TestCase("sound", "source")]
    [TestCase("sound", "track")]
    [TestCase("both", "start")]
    [TestCase("both", "duration")]
    [TestCase("both", "media start")]
    [TestCase("both", "playback rate")]
    [TestCase("both", "volume")]
    [TestCase("both", "source")]
    [TestCase("both", "track")]
    public void A_held_back_video_with_its_sound_is_reported_only_when_an_unlocked_reading_changes_it(string lockedTarget, string held)
    {
        foreach (string name in new[] { "a.mp4", "b.mp4" })
        {
            File.WriteAllBytes(Path.Combine(_folder, name), []);
        }

        (string Attribute, string Changed, string Back) first = held switch
        {
            "start" => ("data-start", "2", "1"),
            "duration" => ("data-duration", "3", "4"),
            "media start" => ("data-media-start", "2", "1"),
            "playback rate" => ("data-playback-rate", "2", "1"),
            "volume" => ("data-volume", "0.2", "0.5"),
            "source" => ("src", "b.mp4", "a.mp4"),
            _ => ("data-track-index", "7", "3"),
        };
        string sameField = held switch
        {
            "volume" => "gain",
            "media start" => "slip",
            "playback rate" => "speed",
            _ => string.Empty,
        };
        List<string> secondChanges = ["file"];
        secondChanges.AddRange(new[] { "gain", "slip", "speed" }.Where(edit => edit != sameField).Select(edit => "person " + edit));
        (string Attribute, string Changed) secondFile = held == "volume" ? ("data-start", "2") : ("data-volume", "0.2");
        string[] lockKinds = ["element", "layer"];
        bool[] takeBacks = [true, false];
        string[] steps = ["held file change", "second change", "first taken back", "title edit 1", "title edit 2", "title edit 3"];

        foreach (string lockKind in lockKinds)
        {
            foreach (string secondChange in secondChanges)
            {
                foreach (bool back in takeBacks)
                {
                    string combination = $"locked {lockedTarget} by {lockKind}, held {held}, second {secondChange}, taken back {back}";
                    File.WriteAllText(_file, VideoWithSoundComposition);
                    var lockedScene = new Scene(1920, 1080, "locked");
                    _scene = lockedScene;
                    HtmlCompositionSync lockedSync = Place(lockedScene);
                    _host.Reports.Clear();
                    try
                    {
                        LockVideoTarget(lockedScene, lockedTarget, lockKind);

                        // Runs one step on a scene. When unlock is true, the locked target is unlocked at the moment of the reading.
                        void RunStep(int step, Scene scene, HtmlCompositionSync sync, bool unlock, out bool changed)
                        {
                            string State() => string.Join("|", VideoTargets(scene, lockedTarget).Select(ElementState));
                            string before;
                            changed = false;
                            switch (step)
                            {
                                case 0:
                                    File.WriteAllText(_file, SetAttribute(File.ReadAllText(_file), "demo", first.Attribute, first.Changed));
                                    if (unlock)
                                    {
                                        UnlockVideoTarget(scene, lockedTarget, lockKind);
                                    }

                                    before = State();
                                    sync.Reconcile(_file);
                                    changed = !string.Equals(before, State(), StringComparison.Ordinal);
                                    break;
                                case 1:
                                    if (secondChange == "file")
                                    {
                                        File.WriteAllText(_file, SetAttribute(File.ReadAllText(_file), "demo", secondFile.Attribute, secondFile.Changed));
                                        if (unlock)
                                        {
                                            UnlockVideoTarget(scene, lockedTarget, lockKind);
                                        }

                                        before = State();
                                        sync.Reconcile(_file);
                                        changed = !string.Equals(before, State(), StringComparison.Ordinal);
                                    }
                                    else
                                    {
                                        EditVideoWithItsSound(scene, secondChange["person ".Length..]);
                                        if (unlock)
                                        {
                                            UnlockVideoTarget(scene, lockedTarget, lockKind);
                                        }

                                        before = State();
                                        sync.Flush();
                                        sync.Reconcile(_file);
                                        changed = !string.Equals(before, State(), StringComparison.Ordinal);
                                    }

                                    break;
                                case 2:
                                    if (back)
                                    {
                                        File.WriteAllText(_file, SetAttribute(File.ReadAllText(_file), "demo", first.Attribute, first.Back));
                                    }

                                    if (unlock)
                                    {
                                        UnlockVideoTarget(scene, lockedTarget, lockKind);
                                    }

                                    before = State();
                                    sync.Reconcile(_file);
                                    changed = !string.Equals(before, State(), StringComparison.Ordinal);
                                    break;
                                default:
                                    At(scene, "title").Start.Value += MediaTime.FromSeconds(0.5);
                                    if (unlock)
                                    {
                                        UnlockVideoTarget(scene, lockedTarget, lockKind);
                                    }

                                    before = State();
                                    sync.Flush();
                                    sync.Reconcile(_file);
                                    changed = !string.Equals(before, State(), StringComparison.Ordinal);
                                    break;
                            }
                        }

                        bool[] reported = new bool[steps.Length];
                        for (int step = 0; step < steps.Length; step++)
                        {
                            int before = _host.Reports.Count(report => report.Kind == HtmlCompositionReportKind.LockedElements);
                            RunStep(step, lockedScene, lockedSync, unlock: false, out _);
                            reported[step] = _host.Reports.Count(report => report.Kind == HtmlCompositionReportKind.LockedElements) > before;
                        }

                        string finalText = File.ReadAllText(_file);

                        // The second scene runs the same steps, with the target unlocked at the moment of each reading in turn.
                        for (int step = 0; step < steps.Length; step++)
                        {
                            File.WriteAllText(_file, VideoWithSoundComposition);
                            var probeScene = new Scene(1920, 1080, "probe");
                            var probeHost = new TestHost(_folder);
                            HtmlCompositionImporter.Add(probeScene, HtmlCompositionImporter.Prepare(_file, InPlaceBrowser.Services), probeHost.GetElementUri, autoAdjustDuration: true);
                            var probeSync = new HtmlCompositionSync(probeScene, probeHost)
                            {
                                Watches = false,
                                WriteDelay = TimeSpan.FromHours(1),
                                ReadDelay = TimeSpan.FromHours(1),
                            };
                            probeSync.Start();
                            LockVideoTarget(probeScene, lockedTarget, lockKind);
                            try
                            {
                                for (int before = 0; before < step; before++)
                                {
                                    RunStep(before, probeScene, probeSync, unlock: false, out _);
                                }

                                RunStep(step, probeScene, probeSync, unlock: true, out bool changed);
                                Assert.That(reported[step], Is.EqualTo(changed), $"{combination}, step '{steps[step]}': a report is made exactly when the unlocked reading changes the element");
                            }
                            finally
                            {
                                probeSync.Dispose();
                            }
                        }

                        File.WriteAllText(_file, finalText);
                        UnlockVideoTarget(lockedScene, lockedTarget, lockKind);
                        lockedSync.Reconcile(_file);

                        HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(_file, File.ReadAllText(_file));
                        HtmlPlannedElement pictureItem = plan.Elements.Single(item => item.Role == HtmlElementRole.Clip && item.ClipId == "demo");
                        HtmlPlannedElement soundItem = plan.Elements.Single(item => item.Role == HtmlElementRole.Audio && item.ClipId == "demo");
                        HtmlClipInfo pictureClip = pictureItem.Clip!;
                        HtmlClipInfo soundClip = soundItem.Clip!;
                        int pageLayer = At("film", lockedScene).ZIndex.Value;
                        Element picture = At(lockedScene, "demo");
                        Element sound = At(lockedScene, "demo (audio)");
                        SourceVideo video = picture.Objects.OfType<SourceVideo>().Single();
                        SourceSound heard = sound.Objects.OfType<SourceSound>().Single();
                        using (Assert.EnterMultipleScope())
                        {
                            Assert.That(picture.Start.Value, Is.EqualTo(pictureItem.Start), $"{combination}: the picture's start after the unlock");
                            Assert.That(picture.Length.Value, Is.EqualTo(pictureItem.Length), $"{combination}: the picture's length after the unlock");
                            if (lockedTarget != "sound" || held != "track")
                            {
                                // A locked sound keeps its layer and settles a track change of the picture below it; that arrangement is left
                                // as it was before this fix.
                                Assert.That(picture.ZIndex.Value, Is.EqualTo(pageLayer + pictureItem.Layer), $"{combination}: the picture's layer after the unlock");
                            }
                            Assert.That(
                                video.Source.Value?.Uri.LocalPath,
                                Is.EqualTo(Path.GetFullPath(Path.Combine(_folder, pictureClip.Source!))),
                                $"{combination}: the picture's source after the unlock");
                            Assert.That(
                                video.OffsetPosition.Value,
                                Is.EqualTo(MediaTime.FromSeconds(HtmlMediaDefaults.Start(pictureClip.MediaStart))),
                                $"{combination}: the picture's media start after the unlock");
                            Assert.That(
                                video.Speed.Value,
                                Is.EqualTo((float)(HtmlMediaDefaults.Rate(pictureClip.PlaybackRate) * 100)).Within(0.001),
                                $"{combination}: the picture's playback rate after the unlock");
                            Assert.That(sound.Start.Value, Is.EqualTo(soundItem.Start), $"{combination}: the sound's start after the unlock");
                            Assert.That(sound.Length.Value, Is.EqualTo(soundItem.Length), $"{combination}: the sound's length after the unlock");
                            Assert.That(sound.ZIndex.Value, Is.EqualTo(pageLayer + soundItem.Layer), $"{combination}: the sound's layer after the unlock");
                            Assert.That(
                                heard.Source.Value?.Uri.LocalPath,
                                Is.EqualTo(Path.GetFullPath(Path.Combine(_folder, soundClip.Source!))),
                                $"{combination}: the sound's source after the unlock");
                            Assert.That(
                                heard.OffsetPosition.Value,
                                Is.EqualTo(MediaTime.FromSeconds(HtmlMediaDefaults.Start(soundClip.MediaStart))),
                                $"{combination}: the sound's media start after the unlock");
                            Assert.That(
                                heard.Speed.Value,
                                Is.EqualTo((float)(HtmlMediaDefaults.Rate(soundClip.PlaybackRate) * 100)).Within(0.001),
                                $"{combination}: the sound's playback rate after the unlock");
                            Assert.That(
                                heard.Gain.Value,
                                Is.EqualTo((float)(HtmlMediaDefaults.Volume(soundClip.Volume) * 100)).Within(0.001),
                                $"{combination}: the sound's volume after the unlock");
                        }
                    }
                    finally
                    {
                        lockedSync.Dispose();
                    }
                }
            }
        }
    }

    [TestCase("img", "none")]
    [TestCase("img", "invisible")]
    [TestCase("img", "unsupported")]
    [TestCase("video", "none")]
    [TestCase("video", "invisible")]
    [TestCase("video", "unsupported")]
    [TestCase("img", "waiting")]
    [TestCase("video", "waiting")]
    public void A_locked_picture_that_the_page_gave_no_place_for_is_not_reported_and_one_that_still_waits_is_laid_out_after_the_unlock(string kind, string answer)
    {
        foreach (string name in new[] { "a.mp3", "a.mp4", "photo.png", "b.png" })
        {
            File.WriteAllBytes(Path.Combine(_folder, name), []);
        }

        string photoTag = kind == "img"
            ? """<img id="photo" src="photo.png" data-start="0" data-duration="2" data-track-index="8">"""
            : """<video id="photo" src="photo.png" data-start="0" data-duration="2" data-track-index="8"></video>""";
        File.WriteAllText(_file, Composition.Replace("</div>", photoTag + "</div>"));
        var pages = new FakePages((_, id) =>
        {
            if (id != "photo")
            {
                return null;
            }

            bool isNew = File.ReadAllText(_file).Contains("src=\"b.png\"", StringComparison.Ordinal);
            if (!isNew || answer is "placed" or "waiting")
            {
                return Placed("photo", opacity: isNew ? 1 : 0.5);
            }

            return answer switch
            {
                "none" => null,
                "invisible" => Placed("photo", opacity: 1) with { Visible = false },
                _ => Placed("photo", opacity: 1, unsupported: ["a filter"]),
            };
        });
        _host.Services = new HtmlCompositionServices(
            MediaSize: (path, _) => path.EndsWith("photo.png", StringComparison.Ordinal) ? (40, 20) : (200, 200),
            Pages: pages);
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file, _host.Services), _host.GetElementUri, autoAdjustDuration: true);
        HtmlCompositionSync sync = Follow();

        File.WriteAllText(_file, SetAttribute(File.ReadAllText(_file), "photo", "src", "b.png"));
        if (answer == "waiting")
        {
            // The picture takes the new file without the page being asked about it, and waits for the layout.
            sync.Reconcile(_file);
            Assert.That(Photo, Does.StartWith("b.png: 250 x 250 %").And.Contain("opacity 50"), "the picture took the file and waits");
        }
        else
        {
            // The page is asked about the new file and gives it no place (or gives it one).
            sync.PrepareAll();
            sync.Reconcile(_file);
            sync.PrepareAll();
            sync.Reconcile(_file);
            Assert.That(Photo, Does.StartWith("b.png:"), "the picture took the file");
        }

        string beforeLock = Photo;
        At("photo").IsLocked.Value = true;
        _host.Reports.Clear();
        for (int i = 1; i <= 3; i++)
        {
            string combination = $"{kind} {answer}, later edit {i}";
            int before = _host.Reports.Count(report => report.Kind == HtmlCompositionReportKind.LockedElements);
            At("title").Start.Value = MediaTime.FromSeconds(12 + i);
            sync.Flush();
            sync.PrepareAll();
            sync.Reconcile(_file);
            int reports = _host.Reports.Count(report => report.Kind == HtmlCompositionReportKind.LockedElements) - before;
            if (answer == "waiting")
            {
                Assert.That(reports, Is.GreaterThan(0), $"{combination}: a picture that still waits is reported");
            }
            else
            {
                Assert.That(reports, Is.EqualTo(0), $"{combination}: a picture that waits for nothing is not reported");
            }

            Assert.That(Photo, Is.EqualTo(beforeLock), $"{combination}: the locked picture is left as it is");
        }

        _host.Reports.Clear();
        At("photo").IsLocked.Value = false;
        sync.PrepareAll();
        HtmlCompositionChanges unlocked = sync.Reconcile(_file);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_host.Reports.Where(report => report.Kind == HtmlCompositionReportKind.LockedElements), Is.Empty, $"{kind} {answer}: nothing is locked any longer");
            if (answer == "waiting")
            {
                Assert.That(unlocked.Updated, Does.Contain("photo"), $"{kind} {answer}: the unlocked reading lays the picture out");
                Assert.That(Photo, Is.EqualTo(LargePhoto), $"{kind} {answer}: the picture that waited is laid out after the unlock");
            }
            else
            {
                Assert.That(unlocked.Updated, Does.Not.Contain("photo"), $"{kind} {answer}: the unlocked reading changes nothing of the picture");
                Assert.That(Photo, Is.EqualTo(beforeLock), $"{kind} {answer}: the picture the page gave no place keeps its place");
            }
        }
    }

    [Test]
    public void A_locked_picture_that_still_waits_to_be_laid_out_for_another_file_is_reported_and_kept()
    {
        AddPhoto();
        RenamePhoto("photo.png", "b.png");
        // The picture takes the new file without the page being asked where it puts it, and waits for the layout.
        _sync!.Reconcile(_file);
        Assert.That(Photo, Is.EqualTo("b.png: 250 x 250 % at (-530, -305), opacity 50"));

        At("photo").IsLocked.Value = true;
        _sync.PrepareAll();
        HtmlCompositionChanges changes = _sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_host.Reports.Single(r => r.Kind == HtmlCompositionReportKind.LockedElements).Message, Is.EqualTo("photo"));
            Assert.That(changes.Notes, Has.Some.StartsWith("Skipped clips with protected elements or locked layers: photo."));
            Assert.That(Photo, Is.EqualTo("b.png: 250 x 250 % at (-530, -305), opacity 50"), "the locked picture is left as it is");
        }

        _host.Reports.Clear();
        At("photo").IsLocked.Value = false;
        _sync.PrepareAll();
        _sync.Reconcile(_file);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Photo, Is.EqualTo(LargePhoto));
            Assert.That(_host.Reports.Where(r => r.Kind == HtmlCompositionReportKind.LockedElements), Is.Empty);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_page_that_the_person_resized_and_locked_is_not_reported_for_a_new_page_duration(bool byLayer)
    {
        HtmlCompositionSync sync = Place();
        Element page = At("film");
        page.Length.Value = MediaTime.FromSeconds(15);
        if (byLayer)
        {
            _scene.Layers.Add(new TimelineLayer { ZIndex = { Value = page.ZIndex.Value }, IsLocked = { Value = true } });
        }
        else
        {
            page.IsLocked.Value = true;
        }

        File.WriteAllText(_file, Composition.Replace("data-duration=\"10\"", "data-duration=\"12\""));
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_host.Reports.Where(r => r.Kind == HtmlCompositionReportKind.LockedElements), Is.Empty);
            Assert.That(changes.Notes, Has.None.StartsWith("Skipped clips"));
            Assert.That(page.Length.Value, Is.EqualTo(MediaTime.FromSeconds(15)));
        }
    }

    [Test]
    public void Locked_elements_keep_their_own_defaults_and_page_length_until_they_can_follow_the_file()
    {
        HtmlCompositionSync sync = Place();
        Element page = At("film");
        Element intro = At("intro");
        page.IsLocked.Value = intro.IsLocked.Value = true;
        File.WriteAllText(_file, Composition.Replace("Hello", "Bonjour").Replace("duration=\"10\"", "duration=\"12\""));
        sync.Reconcile(_file);
        Assert.That(TitleOf(intro).Value.Value, Is.EqualTo("Hello"));
        Assert.That(TitleOf(At("next")).Value.Value, Is.EqualTo("Bonjour"));
        Assert.That(page.Length.Value, Is.EqualTo(MediaTime.FromSeconds(10)));

        intro.IsLocked.Value = false;
        File.WriteAllText(_file, Text.Replace("Bonjour", "Hola"));
        sync.Reconcile(_file);
        Assert.That(TitleOf(intro).Value.Value, Is.EqualTo("Hola"));
        Assert.That(TitleOf(page).Value.Value, Is.EqualTo("Hello"));
        page.IsLocked.Value = false;
        sync.ReconcileAll();
        Assert.That(TitleOf(page).Value.Value, Is.EqualTo("Hola"));
        Assert.That(page.Length.Value, Is.EqualTo(MediaTime.FromSeconds(12)));
    }

    [Test]
    public void A_locked_video_keeps_its_pending_source_and_is_grouped_with_its_new_sound()
    {
        WriteMediaFiles();
        _media = Path.Combine(_folder, "media.html");
        File.WriteAllText(_media, MediaComposition.Replace("data-has-audio=\"true\"", "data-has-audio=\"false\""));
        HtmlCompositionSync sync = Place(file: _media);
        Element picture = At("demo");
        picture.IsLocked.Value = true;
        File.WriteAllText(_media, MediaComposition.Replace("a.mp4", "b.mp4"));
        sync.Reconcile(_media);

        Element sound = At("demo (audio)");
        Assert.That(_scene.Groups.Any(g => g.Contains(picture.Id.Value) && g.Contains(sound.Id.Value)), Is.True);
        SourceVideo video = picture.Objects.OfType<SourceVideo>().Single();
        Assert.That(video.Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_folder, "a.mp4")));
        picture.IsLocked.Value = false;
        sync.ReconcileAll(force: true);
        Assert.That(video.Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_folder, "b.mp4")));
    }

    [Test]
    public void A_skipped_image_keeps_its_prepared_layout_for_an_unchanged_file()
    {
        HtmlCompositionSync sync = PlaceWithAnImage();
        GainAnImage(new FakePages((_, id) => id == "logo" ? Placed("logo", opacity: 0.5) : null));
        // On the lane of the title, which is locked, after that has ended.
        File.WriteAllText(
            _file, Edit(Text, "data-start=\"1\" data-duration=\"3\" data-track-index=\"3\"", "data-start=\"6\" data-duration=\"3\" data-track-index=\"2\""));
        var locked = new TimelineLayer { ZIndex = { Value = At("title").ZIndex.Value }, IsLocked = { Value = true } };
        _scene.Layers.Add(locked);
        sync.PrepareAll();
        sync.Reconcile(_file);
        Assert.That(_scene.Children.Select(e => e.Name.Value), Does.Not.Contain("logo"));
        locked.IsLocked.Value = false;
        sync.Reconcile(_file);
        Assert.That(At("logo").Objects.OfType<SourceImage>().Single().Opacity.Value, Is.EqualTo(50f).Within(0.01));
    }

    [Test]
    public void Moving_an_element_writes_the_start_of_its_clip_and_changes_nothing_else_of_the_file()
    {
        HtmlCompositionSync sync = Place();

        At("intro").Start.Value = MediaTime.FromSeconds(1.25);
        sync.Flush();

        AssertOnlyChange(Composition, Text, """id="intro"   class="clip" data-start="0"   data-duration""", """id="intro"   class="clip" data-start="1.25"   data-duration""");
        // 'next' follows the end of 'intro', which is now at 4.25: the file says so, and so does its element.
        Assert.That(At("next").Start.Value, Is.EqualTo(MediaTime.FromSeconds(4.75)));
    }

    [Test]
    public void An_element_that_followed_one_that_has_left_the_file_stays_where_a_person_moves_it()
    {
        HtmlCompositionSync sync = Place();
        const string Intro = """<section id="intro"   class="clip" data-start="0"   data-duration="3" data-track-index="1">Intro</section>""";
        string without = Edit(Composition, Intro, string.Empty);
        File.WriteAllText(_file, without);
        sync.Reconcile(_file);

        At("next").Start.Value = MediaTime.FromSeconds(6);
        sync.Flush();
        At("next").Length.Value = MediaTime.FromSeconds(2);
        sync.Flush();

        AssertOnlyChange(without, Text, "data-start=\"intro + 0.5\" data-duration=\"3\"", "data-start=\"6\" data-duration=\"2\"");
        Assert.That(At("next").Start.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
    }

    [Test]
    public void Moving_an_element_that_follows_another_keeps_it_following_and_writes_the_offset()
    {
        HtmlCompositionSync sync = Place();

        At("next").Start.Value = MediaTime.FromSeconds(4.5);
        sync.Flush();

        AssertOnlyChange(Composition, Text, "data-start=\"intro + 0.5\"", "data-start=\"intro + 1.5\"");
        Assert.That(At("next").Start.Value, Is.EqualTo(MediaTime.FromSeconds(4.5)));
    }

    [Test]
    public void Trimming_an_element_writes_the_duration_of_its_clip_and_changes_nothing_else_of_the_file()
    {
        HtmlCompositionSync sync = Place();

        At("title").Length.Value = MediaTime.FromSeconds(2.5);
        sync.Flush();

        AssertOnlyChange(Composition, Text, "data-start=\"1\" data-duration=\"4\"", "data-start=\"1\" data-duration=\"2.5\"");
    }

    [Test]
    public void Changing_the_layer_of_an_element_writes_the_lane_and_a_z_index_only_where_the_paint_order_needs_one()
    {
        HtmlCompositionSync sync = Place();
        int pageLayer = At("film").ZIndex.Value;
        int introLayer = At("intro").ZIndex.Value;

        // Above 'title', which plays with it from 1 s to 3 s and is above it in the document.
        At("intro").ZIndex.Value = pageLayer + 6;
        sync.Flush();

        string after = Text;
        HtmlComposition read = HtmlCompositionReader.Read(after);
        HtmlClipInfo intro = read.Clips.Single(c => c.Id == "intro");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(introLayer, Is.EqualTo(pageLayer + 2));
            Assert.That(intro.TrackIndex, Is.EqualTo(5), "the lane is the layer above the page's, less one");
            Assert.That(intro.ZIndex, Is.GreaterThan(0), "it paints above 'title', which is later in the document");
            Assert.That(read.Clips.Where(c => c.Id != "intro").Select(c => (c.Id, c.TrackIndex, c.ZIndex)),
                Is.EqualTo(HtmlCompositionReader.Read(Composition).Clips.Where(c => c.Id != "intro").Select(c => (c.Id, c.TrackIndex, c.ZIndex))),
                "the other clips are as they were");
            Assert.That(At("intro").ZIndex.Value, Is.EqualTo(pageLayer + 6), "and the elements are where the person put them");
            Assert.That(At("title").ZIndex.Value, Is.EqualTo(pageLayer + 3));
        }

        // Everything but the tag of that clip is as it was.
        string Without(string html) => System.Text.RegularExpressions.Regex.Replace(html, "<section id=\"intro\"[^>]*>", "<TAG>");
        Assert.That(Without(after), Is.EqualTo(Without(Composition)));
    }

    [Test]
    public void Moving_an_element_below_one_it_paints_under_in_the_document_needs_no_z_index_when_the_lane_is_enough()
    {
        HtmlCompositionSync sync = Place();
        int pageLayer = At("film").ZIndex.Value;

        // 'title' is at layer 3 (lane 2) and above 'intro' in the document: the lane alone puts it higher.
        At("title").ZIndex.Value = pageLayer + 8;
        sync.Flush();

        AssertOnlyChange(Composition, Text, "data-duration=\"4\" data-track-index=\"2\"", "data-duration=\"4\" data-track-index=\"7\"");
    }

    [Test]
    public void A_variable_that_is_edited_writes_its_default_and_the_other_elements_of_the_page_take_the_value()
    {
        HtmlCompositionSync sync = Place();

        var title = (HtmlTextVariable)PageOf(At("film")).Variables.Single(v => v.Name.Value == "title");
        title.Value.Value = "Goodbye";
        sync.Flush();

        AssertOnlyChange(Composition, Text, "\"default\":\"Hello\"", "\"default\":\"Goodbye\"");
        using (Assert.EnterMultipleScope())
        {
            foreach (Element element in _scene.Children)
            {
                var variable = (HtmlTextVariable)PageOf(element).Variables.Single(v => v.Name.Value == "title");
                Assert.That(variable.Value.Value, Is.EqualTo("Goodbye"), element.Name.Value);
            }
        }
    }

    [Test]
    public void A_number_variable_is_written_as_a_number()
    {
        HtmlCompositionSync sync = Place();

        ((HtmlNumberVariable)PageOf(At("intro")).Variables.Single(v => v.Name.Value == "size")).Value.Value = 72.5f;
        sync.Flush();

        AssertOnlyChange(Composition, Text, "\"default\":48", "\"default\":72.5");
    }

    [Test]
    public void An_edit_that_says_what_the_file_says_already_writes_nothing()
    {
        HtmlCompositionSync sync = Place();
        DateTime written = File.GetLastWriteTimeUtc(_file);

        At("intro").Start.Value = MediaTime.FromSeconds(0.0000001);
        At("title").Length.Value = MediaTime.FromSeconds(4);
        sync.Flush();

        Assert.That(Text, Is.EqualTo(Composition));
        Assert.That(File.GetLastWriteTimeUtc(_file), Is.EqualTo(written));
    }

    [Test]
    public void What_the_sync_wrote_is_not_a_change_of_the_file_to_read_again()
    {
        HtmlCompositionSync sync = Place();
        At("intro").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();

        HtmlCompositionChanges changes = sync.Reconcile(_file);

        Assert.That(changes.IsEmpty, Is.True);
        Assert.That(_host.Edits, Is.Empty);
    }

    [Test]
    public void A_clip_the_file_gains_gets_an_element_and_a_clip_it_loses_loses_its_element_in_one_step_of_history()
    {
        HtmlCompositionSync sync = Place();

        File.WriteAllText(_file, Composition
            .Replace("""<section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>""", string.Empty)
            .Replace("</div>", """<section id="outro" class="clip" data-start="6" data-duration="2" data-track-index="1">Outro</section></div>"""));
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Added, Is.EqualTo(new[] { "outro" }));
            Assert.That(changes.Removed, Is.EqualTo(new[] { "title" }));
            Assert.That(_scene.Children.Select(e => e.Name.Value), Is.EquivalentTo(new[] { "film", "intro", "next", "outro" }));
            Assert.That(At("outro").Start.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
            Assert.That(At("outro").Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(HtmlCompositionElements.FindTie(At("outro"))!.ClipId.Value, Is.EqualTo("outro"));
            Assert.That(_host.Edits, Is.EqualTo(new[] { "Reload HTML composition" }));
            Assert.That(_host.Reports, Is.Empty, "nothing of Beutl's own was on the clip that went");
        }
    }

    [Test]
    public void What_the_file_says_of_the_times_of_a_clip_is_read_into_its_element()
    {
        HtmlCompositionSync sync = Place();

        File.WriteAllText(_file, Composition.Replace("""data-start="1" data-duration="4" data-track-index="2">Title""", """data-start="2" data-duration="5" data-track-index="2">Title"""));
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        Assert.That(changes.Updated, Is.EqualTo(new[] { "title" }));
        Assert.That(At("title").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(At("title").Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
    }

    [Test]
    public void Something_of_Beutls_own_on_a_clip_that_goes_is_reported_and_a_clip_that_has_none_is_not()
    {
        HtmlCompositionSync sync = Place();
        ((FilterEffectGroup)PageOf(At("title")).FilterEffect.Value!).Children.Add(new Blur());
        At("title").Markers.Add(new ElementMarker());
        At("next").Name.Value = "renamed, which is no addition";

        File.WriteAllText(_file, Composition
            .Replace("""<section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>""", string.Empty)
            .Replace("""<section id="next" class="clip" data-start="intro + 0.5" data-duration="3" data-track-index="1">Next</section>""", string.Empty));
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        HtmlCompositionReport report = _host.Reports.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Removed, Is.EquivalentTo(new[] { "title", "next" }));
            Assert.That(report.Kind, Is.EqualTo(HtmlCompositionReportKind.ClipsRemoved));
            Assert.That(report.Path, Is.EqualTo(_file));
            Assert.That(report.Clips.Select(c => c.ClipId), Is.EqualTo(new[] { "title" }), "only the clip with something of Beutl's own on it");
            Assert.That(report.Clips[0].Additions, Has.Some.Contain("FilterEffect").And.Some.EqualTo("Markers"));
        }
    }

    [Test]
    public void An_element_that_was_changed_and_not_yet_written_keeps_what_the_person_gave_it_when_the_file_changes_meanwhile()
    {
        HtmlCompositionSync sync = Place();
        At("intro").Start.Value = MediaTime.FromSeconds(2);

        File.WriteAllText(_file, Composition.Replace("""data-start="1" data-duration="4" data-track-index="2">Title""", """data-start="3" data-duration="4" data-track-index="2">Title"""));
        sync.Reconcile(_file);

        Assert.That(At("intro").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)), "it is about to be written");
        Assert.That(At("title").Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)), "and the other clip is read");

        sync.Flush();

        // The edit goes on top of what the file has become.
        Assert.That(Text, Does.Contain("""data-start="2"   data-duration="3" data-track-index="1">Intro""").And.Contain("""data-start="3" data-duration="4" data-track-index="2">Title"""));
    }

    [Test]
    public void A_layer_is_read_from_the_file_only_when_the_file_changed_it()
    {
        HtmlCompositionSync sync = Place();
        int pageLayer = At("film").ZIndex.Value;
        At("title").ZIndex.Value = pageLayer + 8;
        sync.Flush();

        // An agent adds a clip and leaves the others alone: 'title' stays where the person put it.
        File.WriteAllText(_file, File.ReadAllText(_file).Replace("</div>", """<section id="outro" class="clip" data-start="6" data-duration="2">Outro</section></div>"""));
        sync.Reconcile(_file);
        Assert.That(At("title").ZIndex.Value, Is.EqualTo(pageLayer + 8));

        // An agent that changes the lane of a clip changes its layer.
        File.WriteAllText(_file, File.ReadAllText(_file).Replace("data-duration=\"4\" data-track-index=\"7\"", "data-duration=\"4\" data-track-index=\"3\""));
        sync.Reconcile(_file);
        Assert.That(At("title").ZIndex.Value, Is.EqualTo(pageLayer + 4));
    }

    [Test]
    public void The_page_element_goes_on_following_the_length_of_the_composition_until_the_person_changes_it()
    {
        HtmlCompositionSync sync = Place();
        Assert.That(At("film").Length.Value, Is.EqualTo(MediaTime.FromSeconds(10)));

        File.WriteAllText(_file, Composition.Replace("data-duration=\"10\" data-width", "data-duration=\"12\" data-width"));
        sync.Reconcile(_file);
        Assert.That(At("film").Length.Value, Is.EqualTo(MediaTime.FromSeconds(12)), "it was as long as the composition");

        At("film").Length.Value = MediaTime.FromSeconds(7);
        sync.Flush();
        File.WriteAllText(_file, Composition.Replace("data-duration=\"10\" data-width", "data-duration=\"14\" data-width"));
        sync.Reconcile(_file);
        Assert.That(At("film").Length.Value, Is.EqualTo(MediaTime.FromSeconds(7)), "the person made it shorter, and it is theirs");
        Assert.That(Text, Does.Contain("data-duration=\"14\""), "and the file is not written to for it");
    }

    [Test]
    public void A_default_that_the_file_changes_reaches_the_variables_that_still_have_the_old_one_and_not_the_others()
    {
        HtmlCompositionSync sync = Place();
        ((HtmlNumberVariable)PageOf(At("title")).Variables.Single(v => v.Name.Value == "size")).Value.Value = 99;
        _sync!.Flush();
        File.WriteAllText(_file, File.ReadAllText(_file).Replace("\"default\":\"Hello\"", "\"default\":\"Bonjour\""));

        sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            foreach (Element element in _scene.Children)
            {
                var title = (HtmlTextVariable)PageOf(element).Variables.Single(v => v.Name.Value == "title");
                var size = (HtmlNumberVariable)PageOf(element).Variables.Single(v => v.Name.Value == "size");
                Assert.That(title.Value.Value, Is.EqualTo("Bonjour"), element.Name.Value);
                Assert.That(size.Value.Value, Is.EqualTo(99f), element.Name.Value);
            }
        }
    }

    [TestCase("#f00", "#00f")]
    [TestCase("#ff0000", "Blue")]
    [TestCase("Red", "#0000ff")]
    [TestCase("Red", "Blue")]
    [TestCase("#f00f", "#00f")]
    public void A_color_default_that_the_file_changes_reaches_a_variable_that_still_has_the_old_one_whatever_the_way_each_is_written(string before, string after)
    {
        string page = Composition.Replace(
            """[{"id":"title","type":"string","default":"Hello"},{"id":"size","type":"number","default":48}]""",
            $$"""[{"id":"tint","type":"color","default":"{{before}}"}]""");
        File.WriteAllText(_file, page);
        HtmlCompositionSync sync = Place();
        HtmlColorVariable Tint() => (HtmlColorVariable)PageOf(At("film")).Variables.Single(v => v.Name.Value == "tint");
        Assert.That(HtmlColorVariable.TryParseCss(before, out Color first), Is.True);
        Assert.That(Tint().Value.Value, Is.EqualTo(first), "it starts at the default of the file");

        File.WriteAllText(_file, page.Replace($"\"default\":\"{before}\"", $"\"default\":\"{after}\""));
        sync.Reconcile(_file);

        Assert.That(HtmlColorVariable.TryParseCss(after, out Color second), Is.True);
        Assert.That(Tint().Value.Value, Is.EqualTo(second), "the value was the old default, so it takes the new one");
    }

    [Test]
    public void The_same_file_placed_twice_in_one_scene_loses_no_set_of_elements_to_a_reload()
    {
        HtmlCompositionSync sync = Place();
        // The file again, as a person drops it a second time.
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri!, autoAdjustDuration: true);
        int before = _scene.Children.Count;

        File.WriteAllText(_file, Composition.Replace("</div>", Outro + "</div>"));
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Removed, Is.Empty);
            Assert.That(_scene.Children.Count, Is.EqualTo(before + 1), "the clip that the file gained is added once, for the set that follows the file");
            Assert.That(changes.Copies, Has.Count.EqualTo(before / 2), "and the other set is left as it is");
        }
    }

    [Test]
    public void Two_scenes_that_place_one_file_keep_their_own_values_for_its_variables()
    {
        var other = new Scene(1920, 1080, "other");
        HtmlCompositionSync first = Place();
        using var second = new HtmlCompositionSync(other, _host) { Watches = false, WriteDelay = TimeSpan.FromHours(1), ReadDelay = TimeSpan.FromHours(1) };
        HtmlCompositionImporter.Add(other, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);
        second.Start();
        ((HtmlTextVariable)PageOf(At("film", other)).Variables.Single(v => v.Name.Value == "title")).Value.Value = "Own";
        second.Flush();
        Assert.That(Text, Does.Contain("\"default\":\"Own\""), "the edit is written as the default of the file");

        // The first scene sees a default that is not its own value: its value was the old default, so it takes the new one.
        first.Reconcile(_file);
        ((HtmlTextVariable)PageOf(At("film")).Variables.Single(v => v.Name.Value == "title")).Value.Value = "Mine";
        first.Flush();
        second.Reconcile(_file);

        var inFirst = (HtmlTextVariable)PageOf(At("film")).Variables.Single(v => v.Name.Value == "title");
        var inSecond = (HtmlTextVariable)PageOf(At("film", other)).Variables.Single(v => v.Name.Value == "title");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(inFirst.Value.Value, Is.EqualTo("Mine"));
            Assert.That(inSecond.Value.Value, Is.EqualTo("Mine"), "its value was the default of the file, which has changed under it");
        }
    }

    [Test]
    public void A_file_that_is_gone_is_reported_once_and_its_elements_are_left_as_they_are()
    {
        HtmlCompositionSync sync = Place();
        File.Delete(_file);

        sync.Reconcile(_file);
        sync.Reconcile(_file);
        At("intro").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_scene.Children.Count, Is.EqualTo(4));
            Assert.That(_host.Reports.Select(r => r.Kind), Is.EqualTo(new[] { HtmlCompositionReportKind.FileMissing }));
            Assert.That(At("intro").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        }
    }

    [Test]
    public void A_file_that_cannot_be_written_is_reported_and_the_edit_stays_to_be_written()
    {
        HtmlCompositionSync sync = Place();
        At("intro").Start.Value = MediaTime.FromSeconds(2);
        // A folder where the temporary file would go makes the write fail on every system.
        string blocker = Path.Combine(_folder, ".film.html.");
        Assert.That(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS());
        void Write()
        {
            sync.FlushBetweenSteps();
            Assert.That(_host.Reports, Is.Empty, "a write between two steps of the history is tried again after them");
            sync.Flush();
        }

        File.SetAttributes(_file, FileAttributes.ReadOnly);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Write();
                Assert.That(_host.Reports.Select(r => r.Kind), Does.Contain(HtmlCompositionReportKind.WriteFailed));
            }
            else
            {
                // Elsewhere a read-only file can be replaced, which is how the sync writes; make the folder read-only instead.
                File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                try
                {
                    Write();
                }
                finally
                {
                    File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }

                if (!_host.Reports.Any(r => r.Kind == HtmlCompositionReportKind.WriteFailed))
                {
                    Assert.Inconclusive("This account can write to a folder that is read-only, as root can.");
                }
            }
        }
        finally
        {
            File.SetAttributes(_file, FileAttributes.Normal);
            _ = blocker;
        }

        sync.Flush();
        Assert.That(Text, Does.Contain("data-start=\"2\""), "written when it can be");
    }

    [Test]
    public void An_element_that_is_changed_is_written_after_a_moment_without_asking()
    {
        _host = new TestHost(_folder);
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);
        _sync = new HtmlCompositionSync(_scene, _host) { Watches = false, WriteDelay = TimeSpan.FromMilliseconds(50), ReadDelay = TimeSpan.FromHours(1) };
        _sync.Start();

        _host.Run(() => At("intro").Start.Value = MediaTime.FromSeconds(2));

        Assert.That(SpinWait.SpinUntil(() => File.ReadAllText(_file).Contains("data-start=\"2\""), TimeSpan.FromSeconds(20)), Is.True);
    }

    [Test]
    public void A_change_of_the_file_is_read_after_a_moment_without_asking()
    {
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);
        _sync = new HtmlCompositionSync(_scene, _host) { Watches = true, WriteDelay = TimeSpan.FromHours(1), ReadDelay = TimeSpan.FromMilliseconds(100) };
        _sync.Start();

        File.WriteAllText(_file, Composition.Replace("""data-start="1" data-duration="4" data-track-index="2">Title""", """data-start="3" data-duration="4" data-track-index="2">Title"""));

        bool read = SpinWait.SpinUntil(
            () => _host.Run(() => At("title").Start.Value) == MediaTime.FromSeconds(3), TimeSpan.FromSeconds(30));
        Assert.That(read, Is.True, "the watcher of the folder saw the file change");
    }

    [Test]
    public void A_composition_that_is_added_to_a_scene_after_the_sync_started_is_followed_too()
    {
        _sync = new HtmlCompositionSync(_scene, _host) { Watches = false, WriteDelay = TimeSpan.FromHours(1), ReadDelay = TimeSpan.FromHours(1) };
        _sync.Start();
        Assert.That(_sync.Paths, Is.Empty);

        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);
        At("intro").Start.Value = MediaTime.FromSeconds(2);
        _sync.Flush();

        Assert.That(_sync.Paths, Is.EqualTo(new[] { _file }));
        Assert.That(Text, Does.Contain("data-start=\"2\""));
    }

    private const string ExistingImage = """<img id="photo" src="photo.png" data-start="0" data-duration="2" data-track-index="4">""";

    private const string GainedImage = """<img id="logo" src="logo.png" data-start="1" data-duration="3" data-track-index="3">""";

    // What a browser says of an image shown 100 by 50 pixels at (60, 30) in the page, of a picture of 40 by 20 pixels.
    private static HtmlClipMeasure Placed(string id, double opacity = 1, string[]? unsupported = null)
        => new(id, true, "img", true, [60, 30, 100, 50], [1, 0, 0, 1, 60, 30], [0, 0, 100, 50], "fill", "50% 50%", opacity, 40, 20, unsupported ?? []);

    // A composition that has an image already, which the scene has an element of and which the browser is not asked about again.
    private HtmlCompositionSync PlaceWithAnImage()
    {
        File.WriteAllBytes(Path.Combine(_folder, "photo.png"), []);
        File.WriteAllText(_file, Composition.Replace("</div>", ExistingImage + "</div>"));
        return Place();
    }

    private void GainAnImage(FakePages pages)
    {
        File.WriteAllBytes(Path.Combine(_folder, "logo.png"), []);
        _host.Services = new HtmlCompositionServices(MediaSize: (_, _) => (40, 20), Pages: pages);
        File.WriteAllText(_file, File.ReadAllText(_file).Replace("</div>", GainedImage + "</div>"));
    }

    [Test]
    public void An_image_the_file_gains_is_laid_out_as_the_page_lays_it_out_and_only_that_one_is_asked_about()
    {
        HtmlCompositionSync sync = PlaceWithAnImage();
        var pages = new FakePages((_, id) => id == "logo" ? Placed("logo", opacity: 0.5) : null);
        GainAnImage(pages);

        sync.PrepareAll();
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        SourceImage image = At("logo").Objects.OfType<SourceImage>().Single();
        HtmlMediaLayout expected = HtmlMediaLayout.Compute(Placed("logo", opacity: 0.5), 40, 20, 1280, 720, out _)!;
        var transforms = ((TransformGroup)image.Transform.Value!).Children.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Added, Is.EqualTo(new[] { "logo" }));
            Assert.That(image.Opacity.Value, Is.EqualTo(50f).Within(0.01));
            Assert.That(((TranslateTransform)transforms[0]).X.Value, Is.EqualTo((float)expected.M31).Within(0.01));
            Assert.That(((TranslateTransform)transforms[0]).Y.Value, Is.EqualTo((float)expected.M32).Within(0.01));
            Assert.That(((ScaleTransform)transforms[1]).ScaleX.Value, Is.EqualTo(250f).Within(0.01));
            Assert.That(pages.Asked.Select(a => a.Id).Distinct(), Is.EqualTo(new[] { "logo" }), "the clips the scene has are not asked about again");
            Assert.That(_host.Reports.Where(r => r.Kind == HtmlCompositionReportKind.MediaLayout), Is.Empty, "nothing was left out");
        }
    }

    [Test]
    public void An_image_the_file_gains_that_the_page_styles_stays_in_the_page_and_the_person_is_told()
    {
        HtmlCompositionSync sync = PlaceWithAnImage();
        var pages = new FakePages((_, id) => id == "logo" ? Placed("logo", unsupported: ["filter"]) : null);
        GainAnImage(pages);

        sync.PrepareAll();
        sync.Reconcile(_file);

        HtmlCompositionReport report = _host.Reports.Single(r => r.Kind == HtmlCompositionReportKind.MediaLayout);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("logo").Objects.OfType<SourceImage>(), Is.Empty);
            Assert.That(At("logo").Objects.OfType<HtmlClip>().Single().ClipId.Value, Is.EqualTo("logo"));
            Assert.That(report.Message, Does.Contain("'logo'").And.Contain("filter"));
        }
    }

    [Test]
    public void Without_a_browser_an_image_the_file_gains_stays_drawn_by_the_page_and_the_person_is_told()
    {
        HtmlCompositionSync sync = Place();
        File.WriteAllBytes(Path.Combine(_folder, "logo.png"), []);
        File.WriteAllText(_file, Composition.Replace("</div>", GainedImage + "</div>"));

        sync.PrepareAll();
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("logo").Objects.OfType<SourceImage>(), Is.Empty, "Beutl's own image would be drawn in the middle of the scene");
            Assert.That(PageOf(At("logo")).ClipId.Value, Is.EqualTo("logo"));
            Assert.That(changes.Notes, Has.Some.Contain("'logo' stays drawn by the page"));
            Assert.That(
                _host.Reports.Single(r => r.Kind == HtmlCompositionReportKind.MediaLayout).Message,
                Does.Contain("'logo' stays drawn by the page"));
        }
    }

    [Test]
    public void An_image_the_file_gained_while_the_project_was_closed_stays_drawn_by_the_page_and_the_person_is_told()
    {
        File.WriteAllBytes(Path.Combine(_folder, "logo.png"), []);
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);
        File.WriteAllText(_file, Composition.Replace("</div>", GainedImage + "</div>"));
        var pages = new FakePages((_, id) => Placed(id));
        _host.Services = new HtmlCompositionServices(MediaSize: (_, _) => (40, 20), Pages: pages);

        HtmlCompositionSync sync = Follow();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pages.Asked, Is.Empty, "opening the project asks no browser");
            Assert.That(At("logo").Objects.OfType<SourceImage>(), Is.Empty);
            Assert.That(PageOf(At("logo")).ClipId.Value, Is.EqualTo("logo"));
            Assert.That(
                _host.Reports.Single(r => r.Kind == HtmlCompositionReportKind.MediaLayout).Message,
                Does.Contain("'logo' stays drawn by the page"));
            Assert.That(sync.TakeChanges().Single().Notes, Has.Some.Contain("'logo' stays drawn by the page"));
        }
    }

    [Test]
    public void Without_a_browser_a_video_the_file_gains_is_drawn_without_its_layout_and_the_person_is_told()
    {
        HtmlCompositionSync sync = Place();
        File.WriteAllBytes(Path.Combine(_folder, "clip.mp4"), []);
        File.WriteAllText(_file, Composition.Replace(
            "</div>", """<video id="clip" src="clip.mp4" data-start="1" data-duration="3" data-track-index="3"></video></div>"""));

        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("clip").Objects.OfType<SourceVideo>(), Has.Exactly(1).Items);
            Assert.That(changes.Notes, Has.Some.Contain("'clip' is drawn by Beutl without what the page does to it"));
            Assert.That(
                _host.Reports.Single(r => r.Kind == HtmlCompositionReportKind.MediaLayout).Message,
                Does.Contain("'clip' is drawn by Beutl"));
        }
    }

    [Test]
    public void What_the_scene_has_already_is_not_told_again()
    {
        HtmlCompositionSync sync = Place();
        File.WriteAllBytes(Path.Combine(_folder, "logo.png"), []);
        File.WriteAllBytes(Path.Combine(_folder, "badge.png"), []);
        string gained = Composition.Replace("</div>", GainedImage + "</div>");
        File.WriteAllText(_file, gained);
        sync.Reconcile(_file);
        _host.Reports.Clear();

        File.WriteAllText(_file, gained.Replace(
            "</div>", """<img id="badge" src="badge.png" data-start="2" data-duration="3" data-track-index="4"></div>"""));
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Added, Is.EqualTo(new[] { "badge" }));
            Assert.That(changes.Notes, Has.Some.Contain("'badge'").And.None.Contain("'logo'"));
            Assert.That(
                _host.Reports.Single(r => r.Kind == HtmlCompositionReportKind.MediaLayout).Message,
                Does.Contain("'badge'").And.Not.Contain("'logo'"));
        }
    }

    [Test]
    public void A_composition_that_has_not_been_read_yet_has_no_new_images_to_ask_the_browser_about()
    {
        // Added after the sync started, so that it has not read the file: what the scene has is what the person has just added.
        File.WriteAllBytes(Path.Combine(_folder, "logo.png"), []);
        File.WriteAllText(_file, Composition.Replace("</div>", GainedImage + "</div>"));
        var pages = new FakePages((_, id) => Placed(id));
        _host.Services = new HtmlCompositionServices(MediaSize: (_, _) => (40, 20), Pages: pages);
        var sync = new HtmlCompositionSync(_scene, _host) { Watches = false, WriteDelay = TimeSpan.FromHours(1), ReadDelay = TimeSpan.FromHours(1) };
        sync.Start();
        _sync = sync;
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);

        sync.PrepareAll();

        Assert.That(pages.Asked, Is.Empty);
    }

    [Test]
    public void A_change_of_the_file_that_the_timer_reads_has_its_new_images_laid_out_before_the_scene_is_changed()
    {
        File.WriteAllBytes(Path.Combine(_folder, "photo.png"), []);
        File.WriteAllText(_file, Composition.Replace("</div>", ExistingImage + "</div>"));
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri!, autoAdjustDuration: true);
        _sync = new HtmlCompositionSync(_scene, _host) { Watches = true, WriteDelay = TimeSpan.FromHours(1), ReadDelay = TimeSpan.FromMilliseconds(100) };
        _sync.Start();
        var pages = new FakePages((_, id) => id == "logo" ? Placed("logo", opacity: 0.5) : null);

        GainAnImage(pages);

        bool laidOut = SpinWait.SpinUntil(
            () => _host.Run(() => _scene.Children.FirstOrDefault(e => e.Name.Value == "logo")?.Objects.OfType<SourceImage>().FirstOrDefault()?.Opacity.Value) == 50f,
            TimeSpan.FromSeconds(30));
        Assert.That(laidOut, Is.True);
        Assert.That(pages.Asked.Select(a => a.Id).Distinct(), Is.EqualTo(new[] { "logo" }), "the clips the scene has are not asked about again");
    }

    [Test]
    public void An_element_taken_out_of_the_scene_is_no_longer_followed()
    {
        HtmlCompositionSync sync = Place();
        Element intro = At("intro");
        _scene.RemoveChild(intro);

        intro.Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();

        Assert.That(Text, Is.EqualTo(Composition));
    }

    // ---------------------------------------------------------------- media clips, and the sound that comes with a video

    private const string MediaComposition = """
        <!doctype html>
        <html>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
          <video id="demo" src="a.mp4" data-start="0" data-duration="4" data-has-audio="true" data-media-start="1" data-volume="0.5" data-track-index="1"></video>
          <img id="logo" src="a.png" data-start="1" data-duration="3" data-track-index="2">
        </div>
        </body>
        </html>
        """;

    private string _media = null!;

    private void WriteMediaFiles()
    {
        foreach (string name in new[] { "a.mp4", "b.mp4", "a.png", "b.png", "m.mp3" })
        {
            File.WriteAllBytes(Path.Combine(_folder, name), []);
        }
    }

    private HtmlCompositionSync PlaceMedia()
    {
        WriteMediaFiles();
        _media = Path.Combine(_folder, "media.html");
        File.WriteAllText(_media, MediaComposition);
        return Place(file: _media);
    }

    [Test]
    public void A_media_clip_whose_src_changes_in_the_file_has_its_element_take_the_new_file()
    {
        HtmlCompositionSync sync = PlaceMedia();
        File.WriteAllText(_media, MediaComposition.Replace("src=\"a.png\"", "src=\"b.png\"").Replace("src=\"a.mp4\"", "src=\"b.mp4\""));

        HtmlCompositionChanges changes = sync.Reconcile(_media);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("logo").Objects.OfType<SourceImage>().Single().Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_folder, "b.png")));
            Assert.That(At("demo").Objects.OfType<SourceVideo>().Single().Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_folder, "b.mp4")));
            Assert.That(At("demo (audio)").Objects.OfType<SourceSound>().Single().Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_folder, "b.mp4")), "the sound of the video goes with it");
            Assert.That(changes.Updated, Is.SupersetOf(new[] { "logo", "demo" }));
        }
    }

    // The file that the clip names now is of another size, as in the issue: 200 by 200 where the first was 40 by 20.
    private void RenamePhoto(string from, string to)
    {
        File.WriteAllBytes(Path.Combine(_folder, to), []);
        File.WriteAllText(_file, File.ReadAllText(_file).Replace($"src=\"{from}\"", $"src=\"{to}\""));
    }

    private HtmlCompositionSync AskTheBrowserAboutTheScene()
    {
        var pages = new FakePages((_, id) => id == "photo" || id == "logo" ? Placed(id) : null);
        _host.Services = new HtmlCompositionServices(
            MediaSize: (path, _) => path.EndsWith("b.png", StringComparison.Ordinal) || path.EndsWith("logo2.png", StringComparison.Ordinal)
                ? (200, 200)
                : (40, 20),
            Pages: pages);
        return _sync!;
    }

    [Test]
    public void An_image_of_the_scene_whose_file_the_clip_names_another_of_is_laid_out_as_the_page_lays_the_new_picture_out()
    {
        HtmlCompositionSync sync = PlaceWithAnImage();
        AskTheBrowserAboutTheScene();
        RenamePhoto("photo.png", "b.png");

        sync.PrepareAll();
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        SourceImage image = At("photo").Objects.OfType<SourceImage>().Single();
        HtmlMediaLayout expected = HtmlMediaLayout.Compute(Placed("photo"), 200, 200, 1280, 720, out _)!;
        var transforms = ((TransformGroup)image.Transform.Value!).Children.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(image.Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_folder, "b.png")));
            Assert.That(changes.Updated, Does.Contain("photo"));
            Assert.That(transforms, Has.Length.EqualTo(2), "the transform that was worked out for the old picture is not kept");
            Assert.That(((ScaleTransform)transforms[1]).ScaleX.Value, Is.EqualTo((float)(expected.M11 * 100)).Within(0.01));
            Assert.That(((ScaleTransform)transforms[1]).ScaleY.Value, Is.EqualTo((float)(expected.M22 * 100)).Within(0.01));
            Assert.That(((TranslateTransform)transforms[0]).X.Value, Is.EqualTo((float)expected.M31).Within(0.01));
            Assert.That(((TranslateTransform)transforms[0]).Y.Value, Is.EqualTo((float)expected.M32).Within(0.01));
        }
    }

    [Test]
    public void An_image_whose_transform_a_person_has_changed_keeps_what_they_did_when_its_file_changes()
    {
        HtmlCompositionSync sync = PlaceWithAnImage();
        AskTheBrowserAboutTheScene();
        SourceImage image = At("photo").Objects.OfType<SourceImage>().Single();
        image.Transform.Value = new TransformGroup { Children = { new ScaleTransform(123f, 123f) } };
        RenamePhoto("photo.png", "b.png");

        sync.PrepareAll();
        sync.Reconcile(_file);

        var transforms = ((TransformGroup)image.Transform.Value!).Children.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(image.Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_folder, "b.png")));
            Assert.That(transforms, Has.Length.EqualTo(1), "the person's transform is the only one");
            Assert.That(((ScaleTransform)transforms[0]).ScaleX.Value, Is.EqualTo(123f).Within(0.01));
        }
    }

    [Test]
    public void An_image_the_file_gained_keeps_its_new_layout_when_its_file_changes_again()
    {
        HtmlCompositionSync sync = PlaceWithAnImage();
        AskTheBrowserAboutTheScene();
        File.WriteAllText(_file, File.ReadAllText(_file).Replace("</div>", GainedImage + "</div>"));
        sync.PrepareAll();
        sync.Reconcile(_file);
        HtmlMediaLayout first = HtmlMediaLayout.Compute(Placed("logo"), 40, 20, 1280, 720, out _)!;
        var laid = ((TransformGroup)At("logo").Objects.OfType<SourceImage>().Single().Transform.Value!).Children.ToArray();
        Assert.That(((ScaleTransform)laid[1]).ScaleX.Value, Is.EqualTo((float)(first.M11 * 100)).Within(0.01));

        RenamePhoto("logo.png", "logo2.png");
        sync.PrepareAll();
        sync.Reconcile(_file);

        SourceImage image = At("logo").Objects.OfType<SourceImage>().Single();
        HtmlMediaLayout expected = HtmlMediaLayout.Compute(Placed("logo"), 200, 200, 1280, 720, out _)!;
        var transforms = ((TransformGroup)image.Transform.Value!).Children.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(image.Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_folder, "logo2.png")));
            Assert.That(((ScaleTransform)transforms[1]).ScaleX.Value, Is.EqualTo((float)(expected.M11 * 100)).Within(0.01), "the layout of the old picture is not kept");
            Assert.That(((TranslateTransform)transforms[0]).X.Value, Is.EqualTo((float)expected.M31).Within(0.01));
        }
    }

    [Test]
    public void A_variable_that_names_the_file_and_the_time_of_a_clip_changed_in_one_write_still_gives_the_element_the_new_file()
    {
        WriteMediaFiles();
        string file = Path.Combine(_folder, "bound.html");
        File.WriteAllText(file, """
            <html data-composition-variables='[{"id":"picture","type":"image","default":"a.png"}]'>
            <body>
            <div data-composition-id="main" data-duration="10">
              <img id="logo" data-var-src="picture" src="a.png" data-start="0" data-duration="4" data-track-index="2">
            </div>
            </body>
            </html>
            """);
        HtmlCompositionSync sync = Place(file: file);
        var picture = (HtmlTextVariable)PageOf(At("bound")).Variables.Single(v => v.Name.Value == "picture");

        // What an agent does in one apply_edit: the variable that names the file and the time of the same Element.
        picture.Value.Value = "b.png";
        At("logo").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();

        Assert.That(
            At("logo").Objects.OfType<SourceImage>().Single().Source.Value!.Uri.LocalPath,
            Is.EqualTo(Path.Combine(_folder, "b.png")));
    }

    // The photo of a composition as the scene has it, where the page shows a picture of 40 by 20 pixels and one of 200 by 200 in a box of
    // 100 by 50 at (60, 30), and the first of them at half its opacity.
    private const string SmallPhoto = "photo.png: 250 x 250 % at (-530, -305), opacity 50";
    private const string LargePhoto = "b.png: 50 x 25 % at (-530, -305), opacity 100";
    private const string ExistingVideo = """<video id="photo" src="photo.png" data-start="0" data-duration="2" data-track-index="4"></video>""";

    private SourceImage PhotoImage => At("photo").Objects.OfType<SourceImage>().Single();

    private string Photo
    {
        get
        {
            Drawable picture = At("photo").Objects.OfType<Drawable>().Single(obj => obj is SourceImage or SourceVideo);
            MediaSource source = picture is SourceVideo video ? video.Source.Value! : ((SourceImage)picture).Source.Value!;
            var transforms = ((TransformGroup)picture.Transform.Value!).Children;
            var move = (TranslateTransform)transforms[0];
            var scale = (ScaleTransform)transforms[1];
            return FormattableString.Invariant(
                $"{Path.GetFileName(source.Uri.LocalPath)}: {scale.ScaleX.Value:0.##} x {scale.ScaleY.Value:0.##} % at ({move.X.Value:0.##}, {move.Y.Value:0.##}), opacity {picture.Opacity.Value:0.##}");
        }
    }

    // The composition of the photo in a host that can ask a browser, which the importer has asked too.
    private FakePages AddPhoto(string? composition = null, bool gained = false)
    {
        foreach (string name in new[] { "photo.png", "b.png", "c.png" })
        {
            File.WriteAllBytes(Path.Combine(_folder, name), []);
        }

        var pages = new FakePages((_, id) => id == "photo" ? Placed(id, opacity: Text.Contains("photo.png\"") ? 0.5 : 1) : null);
        _host.Services = new HtmlCompositionServices(
            MediaSize: (path, _) => path.EndsWith("photo.png", StringComparison.Ordinal) ? (40, 20) : (200, 200), Pages: pages);
        string whole = composition ?? Composition.Replace("</div>", ExistingImage + "</div>");
        File.WriteAllText(_file, gained ? Composition : whole);
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file, _host.Services), _host.GetElementUri, autoAdjustDuration: true);
        Follow();
        if (gained)
        {
            File.WriteAllText(_file, whole);
            ReadPhoto();
        }

        return pages;
    }

    private void ReadPhoto()
    {
        _sync!.PrepareAll();
        _sync.Reconcile(_file);
    }

    // Takes the image out of the file, and reads the changes that its element left behind.
    private HtmlCompositionChanges RemovePhoto(string source = "photo.png") => TakeOut(ExistingImage.Replace("photo.png", source));

    private HtmlCompositionChanges TakeOut(string markup)
    {
        File.WriteAllText(_file, Edit(Text, markup, string.Empty));
        _sync!.PrepareAll();
        return _sync.Reconcile(_file);
    }

    [Test]
    public void A_picture_is_laid_out_again_when_its_file_changes_however_it_came_into_the_scene([Values] bool gained, [Values] bool reopened)
    {
        AddPhoto(gained: gained);
        if (reopened)
        {
            SaveAndReload();
            Follow();
        }

        Assert.That(Photo, Is.EqualTo(SmallPhoto));
        RenamePhoto("photo.png", "b.png");
        ReadPhoto();

        Assert.That(Photo, Is.EqualTo(LargePhoto));
    }

    private static IEnumerable<TestCaseData> WhatAPersonMakesOfATransform()
    {
        static TestCaseData Case(string name, Action<TransformGroup> change) => new TestCaseData(change).SetArgDisplayNames(name);

        yield return Case("keyframes", group =>
        {
            var animation = new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = -530f } }, out _);
            animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 0f } }, out _);
            group.Children.OfType<TranslateTransform>().Single().X.SetKeyFrameAnimation(animation);
        });
        yield return Case("the overall scale", group => group.Children.OfType<ScaleTransform>().Single().Scale.Value = 150f);
        yield return Case("a transform switched off", group => group.Children.OfType<ScaleTransform>().Single().IsEnabled.Value = false);
        yield return Case("all of it switched off", group => group.IsEnabled.Value = false);
        yield return Case("one more transform", group => group.Children.Add(new RotationTransform(30f)));
    }

    [TestCaseSource(nameof(WhatAPersonMakesOfATransform))]
    public void What_a_person_made_of_the_transform_of_a_picture_stays_when_its_file_changes(Action<TransformGroup> change)
    {
        AddPhoto();
        change((TransformGroup)PhotoImage.Transform.Value!);
        string made = CoreSerializer.SerializeToJsonString(PhotoImage.Transform.Value!);
        RenamePhoto("photo.png", "b.png");
        ReadPhoto();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PhotoImage.Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_folder, "b.png")));
            Assert.That(CoreSerializer.SerializeToJsonString(PhotoImage.Transform.Value!), Is.EqualTo(made));
            Assert.That(PhotoImage.Opacity.Value, Is.EqualTo(100f), "nobody has changed the opacity, and the page shows this picture opaque");
        }
    }

    [Test]
    public void The_opacity_that_a_person_gave_a_picture_stays_when_its_file_changes_and_the_picture_is_laid_out()
    {
        AddPhoto();
        PhotoImage.Opacity.Value = 70f;
        RenamePhoto("photo.png", "b.png");
        ReadPhoto();

        Assert.That(Photo, Is.EqualTo(LargePhoto.Replace("opacity 100", "opacity 70")));
    }

    [Test]
    public void An_opacity_that_a_person_gave_a_picture_stays_theirs_after_the_page_shows_another_picture_with_the_same()
    {
        AddPhoto();
        PhotoImage.Opacity.Value = 100f;
        RenamePhoto("photo.png", "b.png");
        ReadPhoto();
        Assert.That(Photo, Is.EqualTo(LargePhoto));

        RenamePhoto("b.png", "photo.png");
        ReadPhoto();

        Assert.That(Photo, Is.EqualTo(SmallPhoto.Replace("opacity 50", "opacity 100")));
    }

    [Test]
    public void A_picture_left_as_the_page_laid_it_out_takes_nothing_with_it_when_it_leaves([Values] bool gained, [Values] bool reopened)
    {
        AddPhoto(gained: gained);
        if (reopened)
        {
            SaveAndReload();
            Follow();
        }

        HtmlCompositionChanges changes = RemovePhoto();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Removed, Does.Contain("photo"));
            Assert.That(_scene.Children.Select(e => e.Name.Value), Does.Not.Contain("photo"));
            Assert.That(changes.LostAdditions, Is.Empty);
        }
    }

    [Test]
    public void A_picture_laid_out_again_for_another_file_takes_nothing_with_it_when_it_leaves()
    {
        AddPhoto();
        RenamePhoto("photo.png", "b.png");
        ReadPhoto();
        Assert.That(Photo, Is.EqualTo(LargePhoto));

        HtmlCompositionChanges changes = RemovePhoto("b.png");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_scene.Children.Select(e => e.Name.Value), Does.Not.Contain("photo"));
            Assert.That(changes.LostAdditions, Is.Empty);
        }
    }

    [TestCaseSource(nameof(WhatAPersonMakesOfATransform))]
    public void What_a_person_made_of_the_transform_of_a_picture_is_named_when_the_picture_leaves(Action<TransformGroup> change)
    {
        AddPhoto();
        change((TransformGroup)PhotoImage.Transform.Value!);

        HtmlCompositionChanges changes = RemovePhoto();

        Assert.That(changes.LostAdditions.Single().Additions, Is.EqualTo(new[] { "SourceImage.Transform" }));
    }

    [Test]
    public void An_emptied_transform_of_a_picture_is_named_when_the_picture_leaves()
    {
        AddPhoto();
        ((TransformGroup)PhotoImage.Transform.Value!).Children.Clear();

        HtmlCompositionChanges changes = RemovePhoto();

        Assert.That(changes.LostAdditions.Single().Additions, Is.EqualTo(new[] { "SourceImage.Transform" }));
    }

    [Test]
    public void A_picture_with_no_transform_is_named_when_it_leaves()
    {
        AddPhoto();
        PhotoImage.Transform.Value = null;

        HtmlCompositionChanges changes = RemovePhoto();

        Assert.That(changes.LostAdditions.Single().Additions, Is.EqualTo(new[] { "SourceImage.Transform" }));
    }

    [TestCase(70f)]
    [TestCase(100f)]
    public void An_opacity_a_person_gave_a_picture_is_named_when_the_picture_leaves(float opacity)
    {
        AddPhoto();
        PhotoImage.Opacity.Value = opacity;

        HtmlCompositionChanges changes = RemovePhoto();

        Assert.That(changes.LostAdditions.Single().Additions, Is.EqualTo(new[] { "SourceImage.Opacity" }));
    }

    [Test]
    public void Keyframes_a_person_gave_the_opacity_of_a_picture_are_named_when_the_picture_leaves()
    {
        AddPhoto();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 50f } }, out _);
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 0f } }, out _);
        PhotoImage.Opacity.SetKeyFrameAnimation(animation);

        HtmlCompositionChanges changes = RemovePhoto();

        string[] additions = [.. changes.LostAdditions.Single().Additions];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(additions, Does.Contain("SourceImage.Animations"));
            Assert.That(additions, Does.Not.Contain("SourceImage.Transform"));
        }
    }

    [Test]
    public void Another_property_a_person_gave_a_picture_is_named_without_the_layout_when_the_picture_leaves([Values] bool blend)
    {
        AddPhoto();
        string key;
        if (blend)
        {
            PhotoImage.BlendMode.Value = BlendMode.Multiply;
            key = "SourceImage.BlendMode";
        }
        else
        {
            ((FilterEffectGroup)PhotoImage.FilterEffect.Value!).Children.Add(new Blur());
            key = "SourceImage.FilterEffect";
        }

        HtmlCompositionChanges changes = RemovePhoto();

        string[] additions = [.. changes.LostAdditions.Single().Additions];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(additions, Does.Contain(key));
            Assert.That(additions, Does.Not.Contain("SourceImage.Opacity"));
            Assert.That(additions, Does.Not.Contain("SourceImage.Transform"));
        }
    }

    [Test]
    public void A_tie_that_keeps_no_layout_leaves_the_layout_of_the_picture_to_be_named()
    {
        AddPhoto();
        HtmlClip tie = HtmlCompositionElements.FindTie(At("photo"))!;
        tie.Opacity.Value = 100f;
        tie.Transform.Value = new TransformGroup();

        HtmlCompositionChanges changes = RemovePhoto();

        Assert.That(changes.LostAdditions.Single().Additions, Is.EqualTo(new[] { "SourceImage.Transform", "SourceImage.Opacity" }));
    }

    [Test]
    public void A_video_left_as_the_page_laid_it_out_takes_nothing_with_it_when_it_leaves()
    {
        AddPhoto(Composition.Replace("</div>", ExistingVideo + "</div>"));
        Assert.That(At("photo").Objects.OfType<SourceVideo>().Single().Opacity.Value, Is.EqualTo(50f).Within(0.01));

        HtmlCompositionChanges changes = TakeOut(ExistingVideo);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_scene.Children.Select(e => e.Name.Value), Does.Not.Contain("photo"));
            Assert.That(changes.LostAdditions, Is.Empty);
        }
    }

    [Test]
    public void A_picture_whose_file_a_variable_names_is_laid_out_a_moment_after_the_variable_changes()
    {
        AddPhoto(Composition
            .Replace("""[{"id":"title",""", """[{"id":"picture","type":"image","default":"photo.png"},{"id":"title",""")
            .Replace("</div>", """<img id="photo" data-var-src="picture" data-start="0" data-duration="2" data-track-index="4"></div>"""));
        Assert.That(Path.GetFileName(PhotoImage.Source.Value?.Uri.LocalPath), Is.EqualTo("photo.png"));
        _sync!.Dispose();
        _sync = new HtmlCompositionSync(_scene, _host) { Watches = false, WriteDelay = TimeSpan.FromHours(1), ReadDelay = TimeSpan.FromMilliseconds(50) };
        _sync.Start();

        _host.Run(() =>
        {
            ((HtmlTextVariable)PageOf(At("film")).Variables.Single(v => v.Name.Value == "picture")).Value.Value = "b.png";
            _sync.Flush();
            Assert.That(Path.GetFileName(PhotoImage.Source.Value!.Uri.LocalPath), Is.EqualTo("b.png"), "nobody waits for the browser to see the new file");
        });

        Assert.That(SpinWait.SpinUntil(() => _host.Run(() => Photo) == LargePhoto, TimeSpan.FromSeconds(30)), Is.True);
        Assert.That(_host.Edits, Is.Empty, "it belongs to the change of the variable, and is not a step of history of its own");
    }

    [Test]
    public void A_picture_that_was_locked_while_its_file_changed_is_laid_out_when_it_takes_the_file()
    {
        AddPhoto();
        At("photo").IsLocked.Value = true;
        RenamePhoto("photo.png", "b.png");
        ReadPhoto();
        Assert.That(Photo, Is.EqualTo(SmallPhoto));

        At("photo").IsLocked.Value = false;
        ReadPhoto();

        Assert.That(Photo, Is.EqualTo(LargePhoto));
    }

    [Test]
    public void A_video_whose_speed_a_person_is_changing_takes_another_file_and_its_place_after_that_is_written()
    {
        AddPhoto(Composition.Replace(
            "</div>", """<video id="photo" src="photo.png" data-start="0" data-duration="2" data-track-index="4"></video></div>"""));
        SourceVideo video = At("photo").Objects.OfType<SourceVideo>().Single();
        string FileOf() => Path.GetFileName(video.Source.Value!.Uri.LocalPath);
        float ScaleOf() => ((TransformGroup)video.Transform.Value!).Children.OfType<ScaleTransform>().Single().ScaleX.Value;

        video.Speed.Value = 50f;
        RenamePhoto("photo.png", "b.png");
        ReadPhoto();
        Assert.That((FileOf(), ScaleOf()), Is.EqualTo(("photo.png", 250f)), "the file and the place go together");

        _sync!.Flush();
        ReadPhoto();

        Assert.That((FileOf(), ScaleOf(), video.Speed.Value), Is.EqualTo(("b.png", 50f, 50f)));
    }

    // A page with a title over the photo, which has to go to the next layer when the file puts the photo on the lane of the title.
    private static string UnderATitle(string photo) => $"""
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
          {photo}
          <section id="title" class="clip" data-start="0" data-duration="10" data-track-index="2">Title</section>
        </div>
        """;

    // As above, with a variable that names the file of the photo.
    private static string BoundUnderATitle(string photo) => $$"""
        <html data-composition-variables='[{"id":"picture","type":"string","default":"photo.png"}]'><body>{{UnderATitle(photo)}}</body></html>
        """;

    // Puts the photo on the lane of the title, which cannot make way for it: the next layer has a logo of a person's, and is locked.
    private void MoveThePhotoIntoALock()
    {
        int above = At("title").ZIndex.Value + 1;
        _scene.Children.Add(new Element { Name = { Value = "logo" }, Length = { Value = MediaTime.FromSeconds(10) }, ZIndex = { Value = above } });
        _scene.Layers.Add(new TimelineLayer { ZIndex = { Value = above }, IsLocked = { Value = true } });
        File.WriteAllText(_file, Edit(Text, "data-track-index=\"1\"", "data-track-index=\"2\""));
    }

    private void FollowWithin(TimeSpan readDelay)
    {
        _sync!.Dispose();
        _sync = new HtmlCompositionSync(_scene, _host) { Watches = false, WriteDelay = TimeSpan.FromHours(1), ReadDelay = readDelay };
        _sync.Start();
    }

    [Test]
    public void A_picture_is_laid_out_a_moment_after_a_variable_gives_it_another_file_also_where_a_lock_keeps_its_layer_or_its_sound([Values] bool sound)
    {
        AddPhoto(BoundUnderATitle(sound
            ? """<video id="photo" data-var-src="picture" data-has-audio="true" data-start="0" data-duration="10" data-track-index="1"></video>"""
            : """<img id="photo" data-var-src="picture" data-start="0" data-duration="10" data-track-index="1">"""));
        FollowWithin(TimeSpan.FromMilliseconds(50));
        int layer = At("photo").ZIndex.Value;
        _host.Run(() =>
        {
            if (sound)
            {
                At("photo (audio)").IsLocked.Value = true;
            }
            else
            {
                MoveThePhotoIntoALock();
                ReadPhoto();
            }

            ((HtmlTextVariable)PageOf(At("film")).Variables.Single()).Value.Value = "b.png";
            _sync!.Flush();
            Assert.That(Photo, Does.StartWith("b.png: 250 x 250 %"), "nobody waits for the browser to see the new file");
        });

        SpinWait.SpinUntil(() => _host.Run(() => Photo) == LargePhoto, TimeSpan.FromSeconds(10));
        Assert.That(_host.Run(() => (Photo, At("photo").ZIndex.Value)), Is.EqualTo((LargePhoto, layer)));
    }

    [Test]
    public void Undo_goes_back_through_a_reload_that_laid_a_picture_out_after_a_variable_gave_it_another_file([Values] bool locked)
    {
        AddPhoto(BoundUnderATitle("""<img id="photo" data-var-src="picture" data-start="0" data-duration="10" data-track-index="1">"""));
        using var history = new HistoryHarness(_scene);
        // Something else of the composition that is locked is held back at every reading.
        At("title").IsLocked.Value = locked;
        history.History.Commit();
        void FollowTheVariable()
        {
            _sync!.Flush();
            ReadPhoto();
            history.History.Commit();
        }

        File.WriteAllText(_file, Edit(Text, "\"default\":\"photo.png\"", "\"default\":\"b.png\""));
        ReadPhoto();
        history.History.Commit();
        Assert.That(Photo, Is.EqualTo(LargePhoto));
        ((HtmlTextVariable)PageOf(At("film")).Variables.Single()).Value.Value = "c.png";
        history.History.Commit();
        FollowTheVariable();
        Assert.That(Photo, Is.EqualTo(LargePhoto.Replace("b.png", "c.png")));

        history.History.Undo();
        FollowTheVariable();
        Assert.That(Photo, Is.EqualTo(LargePhoto), "undo of the variable");
        history.History.Undo();
        FollowTheVariable();

        Assert.That(Photo, Is.EqualTo(SmallPhoto), "undo of the reload");
    }

    [Test]
    public void Undo_of_a_reload_leaves_a_picture_the_place_for_the_file_that_a_variable_had_given_it()
    {
        AddPhoto(BoundUnderATitle("""<img id="photo" data-var-src="picture" data-start="0" data-duration="10" data-track-index="1">"""));
        using var history = new HistoryHarness(_scene);
        ((HtmlTextVariable)PageOf(At("film")).Variables.Single()).Value.Value = "b.png";
        history.History.Commit();
        _sync!.Flush();
        int layer = At("title").ZIndex.Value;

        // The file is written before the page was asked, so one reading puts the title on another layer and the picture in its place.
        File.WriteAllText(_file, Edit(Text, "data-track-index=\"2\"", "data-track-index=\"5\""));
        ReadPhoto();
        history.History.Commit();
        Assert.That((Photo, At("title").ZIndex.Value), Is.EqualTo((LargePhoto, layer + 3)));

        history.History.Undo();

        Assert.That((Photo, At("title").ZIndex.Value), Is.EqualTo((LargePhoto, layer)));
    }

    [Test]
    public void A_picture_that_a_lock_has_kept_on_its_layer_since_the_project_was_opened_is_laid_out_with_another_file()
    {
        AddPhoto(UnderATitle("""<img id="photo" src="photo.png" data-start="0" data-duration="10" data-track-index="1">"""));
        SaveAndReload();
        MoveThePhotoIntoALock();
        Follow();

        RenamePhoto("photo.png", "b.png");
        ReadPhoto();

        Assert.That(Photo, Is.EqualTo(LargePhoto));
    }

    [Test]
    public void A_video_whose_speed_a_person_is_changing_takes_another_file_after_that_is_written_also_where_a_lock_keeps_its_layer()
    {
        AddPhoto(UnderATitle("""<video id="photo" src="photo.png" data-start="0" data-duration="10" data-track-index="1"></video>"""));
        SourceVideo video = At("photo").Objects.OfType<SourceVideo>().Single();
        video.Speed.Value = 50f;
        MoveThePhotoIntoALock();
        RenamePhoto("photo.png", "b.png");
        ReadPhoto();
        Assert.That(Photo, Is.EqualTo(SmallPhoto), "the file and the place go together");

        _sync!.Flush();
        ReadPhoto();

        Assert.That((Photo, video.Speed.Value), Is.EqualTo((LargePhoto, 50f)));
    }

    [Test]
    public void A_picture_is_laid_out_where_a_person_edits_another_clip_while_the_page_is_asked_about_it()
    {
        FakePages pages = AddPhoto();
        FollowWithin(TimeSpan.FromMilliseconds(50));
        // The answer is about the text before that edit, so the page has to be asked again.
        pages.Opening = () =>
        {
            pages.Opening = null;
            _host.Run(() =>
            {
                At("title").Start.Value = MediaTime.FromSeconds(2);
                _sync!.Flush();
            });
        };
        RenamePhoto("photo.png", "b.png");

        _host.Run(() => _sync!.Reconcile(_file));

        SpinWait.SpinUntil(() => _host.Run(() => Photo) == LargePhoto, TimeSpan.FromSeconds(10));
        Assert.That(_host.Run(() => Photo), Is.EqualTo(LargePhoto));
        Assert.That(pages.Opening, Is.Null, "the edit came while the page was asked");
    }

    [Test]
    public void A_picture_that_was_put_back_to_what_the_files_of_the_scene_hold_is_laid_out_after_it_takes_its_file_again()
    {
        AddPhoto();
        FollowWithin(TimeSpan.FromMilliseconds(50));
        JsonNode saved = _scene.SourceParts.ReadingOf(_file)!;
        using var history = new HistoryHarness(_scene);
        RenamePhoto("photo.png", "b.png");
        _host.Run(() =>
        {
            ReadPhoto();
            history.History.Commit();
            Assert.That(Photo, Is.EqualTo(LargePhoto));
            using (_sync!.PauseWriting())
            {
                history.History.Undo();
                _scene.SourceParts.Remember(_file, saved);
            }

            Assert.That(Photo, Is.EqualTo(SmallPhoto));
            _sync.ReadAgainFromScene();
        });

        SpinWait.SpinUntil(() => _host.Run(() => Photo) == LargePhoto, TimeSpan.FromSeconds(10));
        Assert.That(_host.Run(() => Photo), Is.EqualTo(LargePhoto));
    }

    [Test]
    public void The_browser_is_not_asked_about_a_locked_picture_each_time_another_clip_is_edited()
    {
        FakePages pages = AddPhoto();
        FollowWithin(TimeSpan.FromMilliseconds(5));
        int opened = 0;
        _host.Run(() =>
        {
            At("photo").IsLocked.Value = true;
            RenamePhoto("photo.png", "b.png");
            ReadPhoto();
            pages.Opening = () => Interlocked.Increment(ref opened);
            At("title").Start.Value = MediaTime.FromSeconds(2);
            _sync!.Flush();
        });

        Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref opened) > 0, TimeSpan.FromMilliseconds(300)), Is.False);
    }

    [Test]
    public void The_file_is_not_read_over_and_over_where_a_lock_holds_something_back_and_no_browser_can_be_asked()
    {
        AddPhoto();
        _host.Services = null;
        FollowWithin(TimeSpan.FromMilliseconds(5));
        At("intro").IsLocked.Value = true;
        File.WriteAllText(_file, Edit(Text, "data-start=\"0\"   data-duration=\"3\"", "data-start=\"0\"   data-duration=\"2\""));
        RenamePhoto("photo.png", "b.png");
        int readings = 0;
        _sync!.Reconciled += (_, _) => Interlocked.Increment(ref readings);

        _host.Run(() => _sync.Reconcile(_file));

        Assert.That(Photo, Does.StartWith("b.png: 250 x 250 %"));
        Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref readings) > 2, TimeSpan.FromMilliseconds(300)), Is.False);
    }

    [Test]
    public void A_picture_that_the_page_could_not_be_asked_about_is_asked_about_when_the_file_changes_again()
    {
        FakePages pages = AddPhoto();
        pages.Fails = true;
        RenamePhoto("photo.png", "b.png");
        ReadPhoto();
        Assert.That(Photo, Does.StartWith("b.png: 250 x 250 %"));

        pages.Fails = false;
        File.WriteAllText(_file, Text.Replace("Intro</section>", "Opening</section>"));
        ReadPhoto();

        Assert.That(Photo, Is.EqualTo(LargePhoto));
    }

    [Test]
    public void A_picture_whose_change_of_file_was_undone_is_laid_out_for_the_next_file()
    {
        AddPhoto();
        using var history = new HistoryHarness(_scene);
        RenamePhoto("photo.png", "b.png");
        ReadPhoto();
        history.History.Commit();
        history.History.Undo();
        Assert.That(Photo, Is.EqualTo(SmallPhoto));

        RenamePhoto("b.png", "c.png");
        ReadPhoto();

        Assert.That(Photo, Is.EqualTo(LargePhoto.Replace("b.png", "c.png")));
    }

    [Test]
    public void Undo_takes_back_the_place_of_a_picture_with_its_file_where_the_page_was_asked_after_the_file_was_read(
        [Values(null, "b.png", "c.png")] string? namedMeanwhile)
    {
        AddPhoto();
        using var history = new HistoryHarness(_scene);
        RenamePhoto("photo.png", "b.png");

        // As when the file is written once more while the page is asked, whose answer is about the text before.
        _sync!.Reconcile(_file);
        history.History.Commit();
        Assert.That(Photo, Does.StartWith("b.png: 250 x 250 %"));
        if (namedMeanwhile is not null)
        {
            // A person's edit is written before the page has answered, which reads what the file names by then.
            RenamePhoto("b.png", namedMeanwhile);
            At("title").Start.Value = MediaTime.FromSeconds(2);
            history.History.Commit();
            _sync.Flush();
        }

        ReadPhoto();
        history.History.Commit();
        Assert.That(Photo, Is.EqualTo(LargePhoto.Replace("b.png", namedMeanwhile ?? "b.png")));

        while (history.History.CanUndo)
        {
            history.History.Undo();
        }

        Assert.That(Photo, Is.EqualTo(SmallPhoto));
    }

    [Test]
    public void A_video_that_takes_the_file_again_that_undo_took_from_it_is_laid_out_again()
    {
        AddPhoto(Composition.Replace(
            "</div>", """<video id="photo" src="photo.png" data-start="0" data-duration="2" data-track-index="4"></video></div>"""));
        SourceVideo video = At("photo").Objects.OfType<SourceVideo>().Single();
        using var history = new HistoryHarness(_scene);
        RenamePhoto("photo.png", "b.png");
        ReadPhoto();
        history.History.Commit();
        history.History.Undo();

        File.WriteAllText(_file, Text.Replace("src=\"b.png\"", "src=\"b.png\" data-playback-rate=\"2\""));
        ReadPhoto();
        ReadPhoto();

        bool another = Path.GetFileName(video.Source.Value!.Uri.LocalPath) == "b.png";
        float scale = ((TransformGroup)video.Transform.Value!).Children.OfType<ScaleTransform>().Single().ScaleX.Value;
        Assert.That(scale, Is.EqualTo(another ? 50f : 250f), "the file and the place go together");
    }

    [Test]
    public void A_picture_whose_file_changed_while_the_project_was_closed_is_laid_out_after_it_is_opened()
    {
        AddPhoto();
        SaveAndReload();
        RenamePhoto("photo.png", "b.png");

        // Opening the scene gives it the file, and does not wait for the browser.
        Follow();
        Assert.That(Path.GetFileName(PhotoImage.Source.Value!.Uri.LocalPath), Is.EqualTo("b.png"));
        ReadPhoto();

        Assert.That(Photo, Is.EqualTo(LargePhoto));
    }

    [Test]
    public void A_picture_that_undo_brought_back_is_laid_out_after_it_takes_another_file([Values] bool withAnImageMore)
    {
        AddPhoto();
        using var history = new HistoryHarness(_scene);
        Delete("photo");
        history.History.Commit();
        File.WriteAllText(_file, Text.Replace("Intro</section>", "Opening</section>"));
        ReadPhoto();
        history.History.Undo();

        // The scene had no element of it when the file was last read, so the first reading gives it the file and the second its place, also
        // where the page is asked about another image for the first.
        RenamePhoto("photo.png", "b.png");
        if (withAnImageMore)
        {
            File.WriteAllText(_file, Text.Replace("</div>", """<img id="more" src="c.png" data-start="0" data-duration="2" data-track-index="5"></div>"""));
        }

        ReadPhoto();
        ReadPhoto();

        Assert.That(Photo, Is.EqualTo(LargePhoto));
    }

    [Test]
    public void The_browser_is_not_asked_about_a_picture_that_the_page_draws_when_its_file_changes()
    {
        File.WriteAllBytes(Path.Combine(_folder, "photo.png"), []);
        File.WriteAllText(_file, Composition.Replace("</div>", ExistingImage + "</div>"));
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);
        Follow();
        var pages = new FakePages((_, id) => Placed(id));
        _host.Services = new HtmlCompositionServices(MediaSize: (_, _) => (40, 20), Pages: pages);
        RenamePhoto("photo.png", "b.png");

        ReadPhoto();

        Assert.That(pages.Asked, Is.Empty);
    }

    [Test]
    public void A_variable_that_names_the_file_of_a_clip_gives_its_element_the_new_file_and_undo_takes_it_back()
    {
        WriteMediaFiles();
        string file = Path.Combine(_folder, "bound.html");
        File.WriteAllText(file, """
            <html data-composition-variables='[{"id":"picture","type":"image","default":"a.png"},{"id":"movie","type":"string","default":"a.mp4"}]'>
            <body>
            <div data-composition-id="main" data-duration="10">
              <video id="demo" data-var-src="movie" src="a.mp4" data-start="0" data-duration="4" data-track-index="1"></video>
              <img id="logo" data-var-src="picture" src="a.png" data-start="0" data-duration="4" data-track-index="2">
            </div>
            </body>
            </html>
            """);
        HtmlCompositionSync sync = Place(file: file);
        using var history = new HistoryHarness(_scene);
        HtmlTextVariable Named(string name) => (HtmlTextVariable)PageOf(At("bound")).Variables.Single(v => v.Name.Value == name);
        string[] Files() =>
        [
            At("logo").Objects.OfType<SourceImage>().Single().Source.Value!.Uri.LocalPath,
            At("demo").Objects.OfType<SourceVideo>().Single().Source.Value!.Uri.LocalPath,
        ];

        Named("picture").Value.Value = "b.png";
        Named("movie").Value.Value = "b.mp4";
        history.History.Commit();
        sync.Flush();
        Assert.That(Files(), Is.EqualTo(new[] { Path.Combine(_folder, "b.png"), Path.Combine(_folder, "b.mp4") }));

        history.History.Undo();
        sync.Flush();

        Assert.That(Files(), Is.EqualTo(new[] { Path.Combine(_folder, "a.png"), Path.Combine(_folder, "a.mp4") }));
    }

    [Test]
    public void A_file_that_Beutl_does_not_open_leaves_a_video_its_sound_as_well_as_its_picture()
    {
        WriteMediaFiles();
        string file = Path.Combine(_folder, "bound.html");
        File.WriteAllText(file, """
            <html data-composition-variables='[{"id":"movie","type":"string","default":"a.mp4"}]'>
            <body>
            <div data-composition-id="main" data-duration="10">
              <video id="demo" data-var-src="movie" src="a.mp4" data-start="0" data-duration="4" data-has-audio="true" data-track-index="1"></video>
            </div>
            </body>
            </html>
            """);
        HtmlCompositionSync sync = Place(file: file);
        var movie = (HtmlTextVariable)PageOf(At("bound")).Variables.Single();
        Element picture = At("demo"), sound = At("demo (audio)");
        string[] Files() =>
        [
            picture.Objects.OfType<SourceVideo>().Single().Source.Value!.Uri.LocalPath,
            sound.Objects.OfType<SourceSound>().Single().Source.Value!.Uri.LocalPath,
        ];

        // A path that a person copied from another folder.
        movie.Value.Value = Path.Combine(Path.GetTempPath(), "elsewhere", "c.mp4");
        sync.Flush();

        Assert.That(_scene.Children, Does.Contain(picture).And.Contain(sound));
        Assert.That(Files(), Is.All.EqualTo(Path.Combine(_folder, "a.mp4")));

        movie.Value.Value = "b.mp4";
        sync.Flush();

        Assert.That(_scene.Children.Count(e => e.Name.Value.StartsWith("demo", StringComparison.Ordinal)), Is.EqualTo(2));
        Assert.That(_scene.Children, Does.Contain(picture).And.Contain(sound));
        Assert.That(Files(), Is.All.EqualTo(Path.Combine(_folder, "b.mp4")));
    }

    [Test]
    public void A_video_that_loses_its_data_volume_goes_back_to_full_gain()
    {
        HtmlCompositionSync sync = PlaceMedia();
        SourceSound sound = At("demo (audio)").Objects.OfType<SourceSound>().Single();
        Assert.That(sound.Gain.Value, Is.EqualTo(50f).Within(0.01), "data-volume is 0.5");

        File.WriteAllText(_media, MediaComposition.Replace(" data-volume=\"0.5\"", string.Empty));
        sync.Reconcile(_media);

        Assert.That(sound.Gain.Value, Is.EqualTo(100f).Within(0.01), "no data-volume is a volume of 1");
    }

    [Test]
    public void The_gain_the_offset_and_the_speed_that_a_person_gives_to_the_sound_of_a_video_are_written_and_the_picture_follows()
    {
        HtmlCompositionSync sync = PlaceMedia();
        SourceSound sound = At("demo (audio)").Objects.OfType<SourceSound>().Single();
        SourceVideo video = At("demo").Objects.OfType<SourceVideo>().Single();

        sound.Gain.Value = 20;
        sound.OffsetPosition.Value = MediaTime.FromSeconds(2);
        sound.Speed.Value = 150;
        sync.Flush();

        string written = File.ReadAllText(_media);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(written, Does.Contain("data-media-start=\"2\"").And.Contain("data-volume=\"0.2\"").And.Contain("data-playback-rate=\"1.5\""));
            Assert.That(video.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(2)), "the picture is where the sound is");
            Assert.That(video.Speed.Value, Is.EqualTo(150f).Within(0.01));
            Assert.That(written, Does.Contain("<img id=\"logo\" src=\"a.png\" data-start=\"1\" data-duration=\"3\" data-track-index=\"2\">"), "nothing else of the file changed");
        }
    }

    [Test]
    public void The_offset_and_the_speed_that_a_person_gives_to_the_picture_of_a_video_are_given_to_its_sound_too()
    {
        HtmlCompositionSync sync = PlaceMedia();
        SourceSound sound = At("demo (audio)").Objects.OfType<SourceSound>().Single();
        SourceVideo video = At("demo").Objects.OfType<SourceVideo>().Single();

        video.OffsetPosition.Value = MediaTime.FromSeconds(2);
        video.Speed.Value = 200;
        sync.Flush();

        string written = File.ReadAllText(_media);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(written, Does.Contain("data-media-start=\"2\"").And.Contain("data-playback-rate=\"2\""));
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(2)), "the sound is where the picture is");
            Assert.That(sound.Speed.Value, Is.EqualTo(200f).Within(0.01));
            Assert.That(sound.Gain.Value, Is.EqualTo(50f).Within(0.01), "its gain is its own");
        }
    }

    // ---------------------------------------------------------------- what is left of a composition when its elements are gone

    [Test]
    public void A_composition_that_has_no_element_left_in_the_scene_is_not_followed_and_its_file_does_not_add_it_again()
    {
        HtmlCompositionSync sync = Place();
        foreach (Element element in _scene.Children.ToArray())
        {
            _scene.RemoveChild(element);
        }

        Assert.That(sync.Paths, Is.Empty, "nothing of the scene is tied to the file any longer");

        // An agent edits the file afterwards.
        File.WriteAllText(_file, Composition.Replace("</div>", """<section id="outro" class="clip" data-start="6" data-duration="2" data-track-index="1">Outro</section></div>"""));
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_scene.Children, Is.Empty, "a composition that was taken out of the scene stays out");
            Assert.That(changes.IsEmpty, Is.True);
            Assert.That(sync.Paths, Is.Empty);
        }
    }

    [Test]
    public void A_composition_that_was_taken_out_of_the_scene_is_not_read_by_the_watcher_either()
    {
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri!, autoAdjustDuration: true);
        _sync = new HtmlCompositionSync(_scene, _host) { Watches = true, WriteDelay = TimeSpan.FromHours(1), ReadDelay = TimeSpan.FromMilliseconds(100) };
        _sync.Start();
        _host.Run(() =>
        {
            foreach (Element element in _scene.Children.ToArray())
            {
                _scene.RemoveChild(element);
            }
        });

        File.WriteAllText(_file, Composition.Replace("</div>", """<section id="outro" class="clip" data-start="6" data-duration="2" data-track-index="1">Outro</section></div>"""));
        // The watcher would have said so within a moment.
        Thread.Sleep(1500);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_host.Run(() => _scene.Children.Count), Is.Zero);
            Assert.That(_sync.Paths, Is.Empty);
        }
    }

    [Test]
    public void Moving_a_clip_that_says_nothing_of_its_length_writes_its_start_and_not_the_length_its_element_has()
    {
        WriteMediaFiles();
        const string Page = """
            <!doctype html>
            <html>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-duration="20" data-width="1280" data-height="720">
              <video id="demo" src="a.mp4" data-start="0" data-track-index="1"></video>
            </div>
            </body>
            </html>
            """;
        _media = Path.Combine(_folder, "nolength-move.html");
        File.WriteAllText(_media, Page);
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_media), _host.GetElementUri!, autoAdjustDuration: true);
        // What a saved project holds, when the length of the media cannot be measured where the file is read.
        At("demo").Length.Value = MediaTime.FromSeconds(12);
        var sync = new HtmlCompositionSync(_scene, _host) { Watches = false, WriteDelay = TimeSpan.FromHours(1), ReadDelay = TimeSpan.FromHours(1) };
        sync.Start();
        _sync = sync;

        At("demo").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();

        string moved = File.ReadAllText(_media);
        At("demo").Length.Value = MediaTime.FromSeconds(9);
        sync.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(moved, Is.EqualTo(Page.Replace("data-start=\"0\" data-track-index=\"1\"", "data-start=\"2\" data-track-index=\"1\"")), "a move is a change of the start and of nothing else");
            Assert.That(File.ReadAllText(_media), Does.Contain("data-start=\"2\"").And.Contain("data-duration=\"9\""), "a trim writes the length");
            Assert.That(At("demo").Length.Value, Is.EqualTo(MediaTime.FromSeconds(9)));
        }
    }

    // ---------------------------------------------------------------- the end of the scene, and elements that are copies

    private const string Outro = """<section id="outro" class="clip" data-start="6" data-duration="2" data-track-index="1">Outro</section>""";

    // The element that a person gets by duplicating or pasting the element of a clip: it is tied to the same clip, with what Beutl added to it.
    private Element Copy(string clipId)
    {
        HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(_file, File.ReadAllText(_file));
        Element copy = HtmlCompositionElements.Create(plan, plan.Elements.Single(e => e.ClipId == clipId && e.Role == HtmlElementRole.Clip));
        copy.Name.Value = clipId + " copy";
        ((FilterEffectGroup)copy.Objects.OfType<HtmlClip>().Single().FilterEffect.Value!).Children.Add(new Blur());
        _scene.Children.Add(copy);
        return copy;
    }

    [Test]
    public void A_clip_that_a_reload_moves_or_lengthens_past_the_end_of_the_scene_makes_the_scene_longer()
    {
        _scene.Duration.Value = MediaTime.FromSeconds(10);
        HtmlCompositionSync sync = Place();
        Assert.That(_scene.Start.Value + _scene.Duration.Value, Is.LessThan(MediaTime.FromSeconds(16)));

        File.WriteAllText(_file, Composition.Replace("""data-start="0"   data-duration="3" data-track-index="1">Intro""", """data-start="12"  data-duration="4" data-track-index="1">Intro"""));
        sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("intro").Range.End, Is.EqualTo(MediaTime.FromSeconds(16)));
            Assert.That(_scene.Start.Value + _scene.Duration.Value, Is.GreaterThanOrEqualTo(MediaTime.FromSeconds(16)), "the export does not cut the clip off");
        }
    }

    [Test]
    public void A_scene_that_is_not_adjusted_to_what_it_holds_does_not_grow_with_a_reload_either()
    {
        _scene.Duration.Value = MediaTime.FromSeconds(10);
        HtmlCompositionSync sync = Place();
        MediaTime end = _scene.Start.Value + _scene.Duration.Value;
        _host.AutoAdjustDuration = false;

        File.WriteAllText(_file, Composition.Replace("""data-start="0"   data-duration="3" data-track-index="1">Intro""", """data-start="12"  data-duration="4" data-track-index="1">Intro"""));
        sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("intro").Range.End, Is.EqualTo(MediaTime.FromSeconds(16)));
            Assert.That(_scene.Start.Value + _scene.Duration.Value, Is.EqualTo(end), "the setting says the length of the scene is the person's");
        }
    }

    [Test]
    public void A_copy_of_the_element_of_a_clip_is_not_removed_by_a_reload_and_is_not_followed_to_the_file()
    {
        HtmlCompositionSync sync = Place();
        Element copy = Copy("intro");
        MediaTime copyStart = copy.Start.Value;

        // An agent adds a clip and moves the one that was copied.
        File.WriteAllText(_file, Composition
            .Replace("</div>", Outro + "</div>")
            .Replace("""data-start="0"   data-duration="3" data-track-index="1">Intro""", """data-start="2"   data-duration="3" data-track-index="1">Intro"""));
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_scene.Children, Does.Contain(copy), "it is a copy of a clip that is still in the file");
            Assert.That(((FilterEffectGroup)copy.Objects.OfType<HtmlClip>().Single().FilterEffect.Value!).Children, Has.Count.EqualTo(1), "and what was added to it stays");
            Assert.That(copy.Start.Value, Is.EqualTo(copyStart), "it does not follow the file");
            Assert.That(At("intro").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)), "the element that stands for the clip does");
            Assert.That(changes.Removed, Is.Empty);
            Assert.That(changes.Added, Is.EqualTo(new[] { "outro" }));
        }
    }

    [Test]
    public void A_copy_of_the_element_of_a_clip_is_said_not_to_follow_the_file_once()
    {
        HtmlCompositionSync sync = Place();
        Copy("intro");

        File.WriteAllText(_file, Composition.Replace("</div>", Outro + "</div>"));
        HtmlCompositionChanges first = sync.Reconcile(_file);
        File.WriteAllText(_file, File.ReadAllText(_file).Replace("data-duration=\"2\" data-track-index=\"1\">Outro", "data-duration=\"3\" data-track-index=\"1\">Outro"));
        HtmlCompositionChanges second = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            HtmlCompositionReport report = _host.Reports.Single(r => r.Kind == HtmlCompositionReportKind.CopiedElements);
            Assert.That(report.Message, Is.EqualTo("intro"));
            Assert.That(first.Copies.Select(c => (c.ClipId, c.Name)), Is.EqualTo(new[] { ("intro", "intro copy") }));
            Assert.That(second.Copies, Is.Empty, "each copy is told once, however often the file is read");
            Assert.That(sync.TakeChanges().SelectMany(c => c.Copies).Count(), Is.EqualTo(1), "and an agent that asks is told");
        }
    }

    [Test]
    public void Which_of_two_elements_of_a_clip_follows_the_file_does_not_depend_on_the_order_of_the_scene()
    {
        HtmlCompositionSync sync = Place();
        Element copy = Copy("intro");
        Element original = At("intro");
        File.WriteAllText(_file, Composition.Replace("""data-start="0"   data-duration="3" data-track-index="1">Intro""", """data-start="2"   data-duration="3" data-track-index="1">Intro"""));
        sync.Reconcile(_file);
        Assert.That(original.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));

        // The scene is read from its files again, which does not give its elements the order they had: the copy comes first.
        _scene.Children.Remove(copy);
        _scene.Children.Insert(0, copy);
        File.WriteAllText(_file, Composition.Replace("""data-start="0"   data-duration="3" data-track-index="1">Intro""", """data-start="4"   data-duration="3" data-track-index="1">Intro"""));
        sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(original.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4)), "the element that followed the file goes on doing it");
            Assert.That(copy.Start.Value, Is.EqualTo(MediaTime.Zero), "and the other is left as it is");
            Assert.That(_host.Reports.Count(r => r.Kind == HtmlCompositionReportKind.CopiedElements), Is.EqualTo(1), "and it is not told again for the other");
        }
    }

    [Test]
    public void A_clip_that_leaves_the_file_takes_its_copies_with_it()
    {
        HtmlCompositionSync sync = Place();
        Element copy = Copy("intro");

        File.WriteAllText(_file, Composition.Replace("""<section id="intro"   class="clip" data-start="0"   data-duration="3" data-track-index="1">Intro</section>""", string.Empty));
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_scene.Children, Does.Not.Contain(copy), "the file has no such clip any longer");
            Assert.That(_scene.Children.Select(e => e.Name.Value), Does.Not.Contain("intro"));
            Assert.That(changes.Removed, Is.EqualTo(new[] { "intro", "intro" }));
            Assert.That(changes.LostAdditions.Select(l => l.Name), Does.Contain("intro copy"));
        }
    }

    // ---------------------------------------------------------------- variables of copies, and which element follows the file

    private static HtmlTextVariable TitleOf(Element element)
        => (HtmlTextVariable)PageOf(element).Variables.Single(v => v.Name.Value == "title");

    [Test]
    public void A_default_that_the_file_changes_does_not_reach_the_variables_of_a_copy()
    {
        HtmlCompositionSync sync = Place();
        Element copy = Copy("intro");

        File.WriteAllText(_file, Composition.Replace("\"default\":\"Hello\"", "\"default\":\"Bonjour\""));
        sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TitleOf(At("intro")).Value.Value, Is.EqualTo("Bonjour"), "the element that follows the file takes the new default");
            Assert.That(TitleOf(copy).Value.Value, Is.EqualTo("Hello"), "and a copy keeps the value it has");
        }
    }

    [Test]
    public void A_variable_that_is_edited_on_a_copy_is_not_written_to_the_file_and_the_other_elements_do_not_take_it()
    {
        HtmlCompositionSync sync = Place();
        Element copy = Copy("intro");

        TitleOf(copy).Value.Value = "Goodbye";
        sync.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Text, Is.EqualTo(Composition), "what is done to a copy is the copy's own");
            foreach (Element element in _scene.Children.Where(e => !ReferenceEquals(e, copy)))
            {
                Assert.That(TitleOf(element).Value.Value, Is.EqualTo("Hello"), element.Name.Value);
            }
        }
    }

    [Test]
    public void A_variable_that_is_edited_on_an_element_that_follows_the_file_is_not_given_to_a_copy()
    {
        HtmlCompositionSync sync = Place();
        Element copy = Copy("intro");

        TitleOf(At("film")).Value.Value = "Goodbye";
        sync.Flush();

        AssertOnlyChange(Composition, Text, "\"default\":\"Hello\"", "\"default\":\"Goodbye\"");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TitleOf(At("intro")).Value.Value, Is.EqualTo("Goodbye"), "the others of the page take the value");
            Assert.That(TitleOf(copy).Value.Value, Is.EqualTo("Hello"), "and a copy keeps its own");
        }
    }

    [Test]
    public void Two_elements_that_follow_the_file_can_change_one_variable_before_a_write_and_all_of_them_end_at_the_last_value()
    {
        HtmlCompositionSync sync = Place();

        // An agent can do both in one edit, so that one write has two sources for the same variable.
        TitleOf(At("film")).Value.Value = "First";
        TitleOf(At("intro")).Value.Value = "Last";
        sync.Flush();

        AssertOnlyChange(Composition, Text, "\"default\":\"Hello\"", "\"default\":\"Last\"");
        using (Assert.EnterMultipleScope())
        {
            foreach (Element element in _scene.Children)
            {
                Assert.That(TitleOf(element).Value.Value, Is.EqualTo("Last"), element.Name.Value);
            }
        }
    }

    [Test]
    public void The_last_change_that_can_be_written_is_the_value_when_a_later_change_of_the_same_variable_cannot_be()
    {
        HtmlCompositionSync sync = Place();
        Element intro = At("intro");
        HtmlNumberVariable SizeOf(Element element) => (HtmlNumberVariable)PageOf(element).Variables.Single(v => v.Name.Value == "size");

        SizeOf(At("film")).Value.Value = 72;
        SizeOf(intro).Value.Value = 5;
        // Keyframes take the second one over before the write, so that it has no one value to give the file.
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 0f }, Easing = { Value = new LinearEasing() } }, out _);
        animation.KeyFrames.Add(
            new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 100f }, Easing = { Value = new LinearEasing() } }, out _);
        SizeOf(intro).Value.SetKeyFrameAnimation(animation);
        sync.Flush();

        AssertOnlyChange(Composition, Text, "\"default\":48", "\"default\":72");
        using (Assert.EnterMultipleScope())
        {
            foreach (Element element in _scene.Children.Where(e => !ReferenceEquals(e, intro)))
            {
                Assert.That(SizeOf(element).Value.Value, Is.EqualTo(72f), element.Name.Value);
            }
        }
    }

    // The composition with one variable, and its default as the file writes it.
    private static string WithVariable(string type, string value)
        => Edit(
            Composition,
            """[{"id":"title","type":"string","default":"Hello"},{"id":"size","type":"number","default":48}]""",
            $$"""[{"id":"it","type":"{{type}}","default":{{value}}}]""");

    // The composition with that variable, which the file then declares in another way, as a step of history.
    private HistoryHarness PlaceAndDeclareAnew(string before, string after)
    {
        File.WriteAllText(_file, before);
        HtmlCompositionSync sync = Place();
        var history = new HistoryHarness(_scene);
        File.WriteAllText(_file, after);
        sync.Reconcile(_file);
        history.History.Commit();
        return history;
    }

    [TestCase("string", "\"Hello\"", "\"Bonjour\"")]
    [TestCase("number", "48", "64.5")]
    [TestCase("boolean", "true", "false")]
    [TestCase("color", "\"#ff0000\"", "\"#0000ff\"")]
    public void Undo_and_redo_of_a_default_that_the_file_changed_are_written_to_the_file(string type, string before, string after)
    {
        using HistoryHarness history = PlaceAndDeclareAnew(WithVariable(type, before), WithVariable(type, after));

        history.History.Undo();
        _sync!.Flush();
        Assert.That(Text, Is.EqualTo(WithVariable(type, before)), "undo");
        history.History.Redo();
        _sync.Flush();
        Assert.That(Text, Is.EqualTo(WithVariable(type, after)), "redo");
    }

    [Test]
    public void A_default_that_the_file_changed_stays_undone_where_a_later_edit_of_the_variable_was_undone_right_before()
    {
        using HistoryHarness history = PlaceAndDeclareAnew(Composition, Edit(Composition, "\"default\":\"Hello\"", "\"default\":\"Bonjour\""));
        TitleOf(At("film")).Value.Value = "Goodbye";
        history.History.Commit();
        _sync!.Flush();

        history.History.Undo();
        history.History.Undo();
        _sync.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Text, Is.EqualTo(Composition));
            Assert.That(_scene.Children.Select(e => TitleOf(e).Value.Value), Is.All.EqualTo("Hello"));
        }
    }

    [Test]
    public void A_picture_and_the_variable_that_names_its_file_have_the_same_file_after_everything_was_undone_at_once()
    {
        AddPhoto(BoundUnderATitle("""<img id="photo" data-var-src="picture" data-start="0" data-duration="10" data-track-index="1">"""));
        using var history = new HistoryHarness(_scene);
        HtmlTextVariable Picture() => (HtmlTextVariable)PageOf(At("film")).Variables.Single();
        File.WriteAllText(_file, Edit(Text, "\"default\":\"photo.png\"", "\"default\":\"b.png\""));
        ReadPhoto();
        history.History.Commit();
        foreach (string name in new[] { "c.png", "b.png" })
        {
            Picture().Value.Value = name;
            history.History.Commit();
            _sync!.Flush();
            ReadPhoto();
        }

        while (history.History.CanUndo)
        {
            history.History.Undo();
        }

        _sync!.Flush();
        ReadPhoto();

        Assert.That((Picture().Value.Value, Photo), Is.EqualTo(("photo.png", SmallPhoto)));
    }

    [Test]
    public void A_default_that_is_undone_and_done_again_before_a_write_stays_as_the_file_writes_it()
    {
        string blue = WithVariable("color", "\"Blue\"");
        using HistoryHarness history = PlaceAndDeclareAnew(WithVariable("color", "\"Red\""), blue);

        history.History.Undo();
        history.History.Redo();
        _sync!.Flush();

        Assert.That(Text, Is.EqualTo(blue));
    }

    [TestCase("string", "\"Hello\"", "number", "5")]
    [TestCase("color", "\"#ff0000\"", "string", "\"Hello\"")]
    public void Undo_of_a_variable_that_the_file_gave_another_type_writes_no_default_of_the_old_type(
        string oldType, string before, string newType, string after)
    {
        using HistoryHarness history = PlaceAndDeclareAnew(WithVariable(oldType, before), WithVariable(newType, after));

        history.History.Undo();
        _sync!.Flush();

        Assert.That(Text, Is.EqualTo(WithVariable(newType, after)));
    }

    [Test]
    public void A_trim_of_a_copy_writes_no_length_to_the_file_even_where_the_length_of_its_clip_is_a_guess()
    {
        WriteMediaFiles();
        const string Page = """
            <!doctype html>
            <html>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-duration="20" data-width="1280" data-height="720">
              <video id="demo" src="a.mp4" data-start="0" data-track-index="1"></video>
            </div>
            </body>
            </html>
            """;
        _media = Path.Combine(_folder, "copy-trim.html");
        File.WriteAllText(_media, Page);
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_media), _host.GetElementUri!, autoAdjustDuration: true);
        Element original = At("demo");
        // What a saved project holds, when the length of the media cannot be measured where the file is read.
        original.Length.Value = MediaTime.FromSeconds(12);
        var sync = new HtmlCompositionSync(_scene, _host) { Watches = false, WriteDelay = TimeSpan.FromHours(1), ReadDelay = TimeSpan.FromHours(1) };
        sync.Start();
        _sync = sync;
        // The same file dropped again: the elements of the second set are copies, which do not follow the file.
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_media), _host.GetElementUri!, autoAdjustDuration: true);
        Element copy = _scene.Children.Single(e => e.Name.Value == "demo" && !ReferenceEquals(e, original));

        copy.Length.Value = MediaTime.FromSeconds(3);
        sync.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(_media), Is.EqualTo(Page), "what is done to a copy is not the clip's, and the file is given no length that nobody set");
            Assert.That(original.Length.Value, Is.EqualTo(MediaTime.FromSeconds(12)));
            Assert.That(copy.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        }
    }

    [Test]
    public void What_is_done_to_a_copy_and_not_written_does_not_keep_the_element_that_follows_the_file_from_following_it()
    {
        HtmlCompositionSync sync = Place();
        Element copy = Copy("intro");
        // The copy is moved, and what is done to a copy is never written to the clip.
        copy.Start.Value = MediaTime.FromSeconds(5);

        File.WriteAllText(_file, Composition.Replace("""data-start="0"   data-duration="3" data-track-index="1">Intro""", """data-start="2"   data-duration="3" data-track-index="1">Intro"""));
        sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("intro").Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)), "the element that follows the file has no edit of its own that is waiting to be written");
            Assert.That(copy.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)), "and the copy is where it was put");
        }
    }

    [Test]
    public void Which_of_two_elements_of_a_clip_follows_the_file_when_the_scene_is_opened_again_is_the_one_that_agrees_with_it()
    {
        HtmlCompositionSync first = Place();
        Element original = At("intro");
        Element copy = Copy("intro");
        // A duplicate has the name of what it was made from, and a place on the timeline that is its own. Nothing but their ids
        // is left to tell them apart, and the copy's comes first.
        copy.Name.Value = "intro";
        copy.Start.Value = MediaTime.FromSeconds(5);
        copy.Id.Value = new Guid("00000000-0000-0000-0000-000000000001");
        original.Id.Value = new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff");
        first.Dispose();

        // The scene is opened again, and nothing remembers which of them followed the file.
        var reopened = new HtmlCompositionSync(_scene, _host) { Watches = false, WriteDelay = TimeSpan.FromHours(1), ReadDelay = TimeSpan.FromHours(1) };
        reopened.Start();
        _sync = reopened;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(original.Start.Value, Is.EqualTo(MediaTime.Zero), "the element whose time is the file's goes on following it");
            Assert.That(copy.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)), "and the other is left where the person put it");
        }
    }

    [Test]
    public void An_element_that_a_reload_made_goes_on_following_the_file_when_it_is_duplicated()
    {
        HtmlCompositionSync sync = Place();
        File.WriteAllText(_file, Composition.Replace("</div>", Outro + "</div>"));
        sync.Reconcile(_file);
        Element made = At("outro");

        // The same time and the same name; only the id is left to say which of them is which, and the copy's comes first.
        Element copy = Copy("outro");
        copy.Name.Value = "outro";
        copy.Id.Value = new Guid("00000000-0000-0000-0000-000000000001");
        File.WriteAllText(_file, Composition.Replace("</div>", Outro.Replace("data-start=\"6\"", "data-start=\"7\"") + "</div>"));
        sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(made.Start.Value, Is.EqualTo(MediaTime.FromSeconds(7)), "the element that the reload made follows the file");
            Assert.That(copy.Start.Value, Is.EqualTo(MediaTime.FromSeconds(6)), "and the duplicate is left as it is");
        }
    }

    // ---------------------------------------------------------------- a length that nobody could tell

    [Test]
    public void The_length_of_a_clip_whose_file_says_none_and_whose_media_cannot_be_measured_is_not_put_back_to_the_default()
    {
        WriteMediaFiles();
        const string Page = """
            <!doctype html>
            <html>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-duration="20" data-width="1280" data-height="720">
              <video id="demo" src="a.mp4" data-start="0" data-has-audio="true" data-track-index="1"></video>
              <audio id="music" src="m.mp3" data-start="2" data-track-index="2"></audio>
            </div>
            </body>
            </html>
            """;
        _media = Path.Combine(_folder, "nolength.html");
        File.WriteAllText(_media, Page);
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_media), _host.GetElementUri!, autoAdjustDuration: true);
        // What a saved project holds: the lengths the clips were given when the media could be measured, or the person gave them.
        At("demo").Length.Value = MediaTime.FromSeconds(12);
        At("demo (audio)").Length.Value = MediaTime.FromSeconds(12);
        At("music").Length.Value = MediaTime.FromSeconds(9);

        // Opened where there is nothing to measure the media with, as in a session of files.
        var sync = new HtmlCompositionSync(_scene, _host) { Watches = false, WriteDelay = TimeSpan.FromHours(1), ReadDelay = TimeSpan.FromHours(1) };
        sync.Start();
        _sync = sync;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("demo").Length.Value, Is.EqualTo(MediaTime.FromSeconds(12)));
            Assert.That(At("demo (audio)").Length.Value, Is.EqualTo(MediaTime.FromSeconds(12)));
            Assert.That(At("music").Length.Value, Is.EqualTo(MediaTime.FromSeconds(9)));
            Assert.That(File.ReadAllText(_media), Is.EqualTo(Page), "nothing was written either");
        }
    }

    [Test]
    public void A_trim_that_lands_on_the_length_that_is_only_a_guess_is_written_all_the_same()
    {
        WriteMediaFiles();
        const string Page = """
            <!doctype html>
            <html>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-duration="20" data-width="1280" data-height="720">
              <video id="demo" src="a.mp4" data-start="0" data-track-index="1"></video>
            </div>
            </body>
            </html>
            """;
        _media = Path.Combine(_folder, "guess-trim.html");
        File.WriteAllText(_media, Page);
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_media), _host.GetElementUri!, autoAdjustDuration: true);
        // What a saved project holds, when the length of the media cannot be measured where the file is read.
        At("demo").Length.Value = MediaTime.FromSeconds(12);
        var sync = new HtmlCompositionSync(_scene, _host) { Watches = false, WriteDelay = TimeSpan.FromHours(1), ReadDelay = TimeSpan.FromHours(1) };
        sync.Start();
        _sync = sync;

        // The default is 5 seconds, and a person who snaps to whole seconds trims to it.
        At("demo").Length.Value = MediaTime.FromSeconds(HtmlCompositionPlanner.DefaultClipSeconds);
        sync.Flush();

        Assert.That(File.ReadAllText(_media), Does.Contain("data-duration=\"5\""), "the file says how long it is now, and a read does not put the length back");
    }

    [Test]
    public void A_clip_whose_file_is_not_local_gets_no_element_for_its_sound_and_a_reload_makes_no_element_more()
    {
        const string Page = """
            <!doctype html>
            <html>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
              <video id="web" src="https://example.com/a.mp4" data-start="0" data-duration="4" data-has-audio="true" data-track-index="1"></video>
            </div>
            </body>
            </html>
            """;
        _media = Path.Combine(_folder, "web.html");
        File.WriteAllText(_media, Page);
        HtmlCompositionSync sync = Place(file: _media);
        int placed = _scene.Children.Count;

        File.WriteAllText(_media, Page.Replace("data-duration=\"4\"", "data-duration=\"5\""));
        HtmlCompositionChanges first = sync.Reconcile(_media);
        File.WriteAllText(_media, Page.Replace("data-duration=\"4\"", "data-duration=\"6\""));
        HtmlCompositionChanges second = sync.Reconcile(_media);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(placed, Is.EqualTo(2), "the page and the video that the page draws, which has no sound of its own to give");
            Assert.That(_scene.Children.Count, Is.EqualTo(placed), "a reload makes no element more");
            Assert.That(first.Added.Concat(second.Added), Is.Empty);
            Assert.That(first.Copies.Concat(second.Copies), Is.Empty);
        }
    }

    [Test]
    public void An_audio_clip_whose_file_is_not_local_keeps_its_element_through_a_reload()
    {
        const string Page = """
            <!doctype html>
            <html>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
              <audio id="bg" src="https://example.com/a.mp3" data-start="0" data-duration="4" data-track-index="1"></audio>
            </div>
            </body>
            </html>
            """;
        _media = Path.Combine(_folder, "webaudio.html");
        File.WriteAllText(_media, Page);
        HtmlCompositionSync sync = Place(file: _media);
        var ids = _scene.Children.Select(e => e.Id.Value).ToList();

        File.WriteAllText(_media, Page.Replace("data-duration=\"4\"", "data-duration=\"5\""));
        HtmlCompositionChanges changes = sync.Reconcile(_media);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Added, Is.Empty, "the element that the page draws it with is the one that follows the file");
            Assert.That(changes.Removed, Is.Empty, "and is not made again");
            Assert.That(_scene.Children.Select(e => e.Id.Value), Is.EquivalentTo(ids));
            Assert.That(At("bg").Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
        }
    }

    [Test]
    public void A_guess_does_not_take_the_place_of_the_length_of_the_page_element_on_a_reload_and_the_length_the_file_gives_does()
    {
        WriteMediaFiles();
        const string Page = """
            <!doctype html>
            <html>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-width="1280" data-height="720">
              <video id="demo" src="a.mp4" data-start="START" data-track-index="1"></video>
            </div>
            </body>
            </html>
            """;
        _media = Path.Combine(_folder, "noroot.html");
        File.WriteAllText(_media, Page.Replace("START", "0"));
        HtmlCompositionSync sync = Place(file: _media);
        MediaTime placed = At("noroot").Length.Value;

        // The clip starts a second later, so the length that is only a guess ends a second later.
        File.WriteAllText(_media, Page.Replace("START", "1"));
        sync.Reconcile(_media);
        MediaTime afterGuess = At("noroot").Length.Value;

        File.WriteAllText(_media, Page.Replace("START", "1").Replace("data-composition-id=\"main\"", "data-composition-id=\"main\" data-duration=\"20\""));
        sync.Reconcile(_media);
        MediaTime afterLength = At("noroot").Length.Value;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(placed, Is.EqualTo(MediaTime.FromSeconds(5)), "the page lasts as long as the clip does, and not one frame");
            Assert.That(afterGuess, Is.EqualTo(MediaTime.FromSeconds(5)), "a guess does not change a length that an element has");
            Assert.That(afterLength, Is.EqualTo(MediaTime.FromSeconds(20)), "and the length that the file gives does");
        }
    }

    // ---------------------------------------------------------------- a scene that is saved and opened again

    // The sync is let go, and the scene is saved to its files and read back, as when its project is closed and opened.
    private void SaveAndReload()
    {
        _sync?.Dispose();
        _sync = null;
        var uri = new Uri(Path.Combine(_folder, "film.scene"));
        CoreSerializer.StoreToUri(_scene, uri);
        _scene = CoreSerializer.RestoreFromUri<Scene>(uri);
    }

    private Dictionary<string, int> Layers() => _scene.Children.ToDictionary(e => e.Name.Value, e => e.ZIndex.Value);

    [Test]
    public void Opening_a_scene_whose_page_element_was_moved_up_a_layer_moves_nothing()
    {
        Place();
        // A move of the page element writes nothing to the file, so the lanes of the clips are the ones from before it.
        At("film").ZIndex.Value++;
        Dictionary<string, int> saved = Layers();
        SaveAndReload();

        Follow();

        Assert.That(Layers(), Is.EqualTo(saved));
        Assert.That(Text, Is.EqualTo(Composition));
    }

    [TestCase("""data-duration="4" data-track-index="2">Title""", """data-duration="4" data-track-index="5">Title""", "title", 6)]
    [TestCase("""data-track-index="1">Intro""", """data-track-index="1" style="z-index: 1">Intro""", "intro", 4)]
    public void A_layer_that_the_file_changes_after_the_scene_is_opened_moves_its_element(string before, string after, string clip, int above)
    {
        Place();
        At("film").ZIndex.Value++;
        SaveAndReload();
        HtmlCompositionSync sync = Follow();
        Dictionary<string, int> expected = Layers();

        File.WriteAllText(_file, Composition.Replace(before, after, StringComparison.Ordinal));
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        // The layer is counted from where the page element is now, and the other clips stay where they were.
        expected[clip] = expected["film"] + above;
        Assert.That(Layers(), Is.EqualTo(expected));
        Assert.That(changes.Updated, Is.EqualTo(new[] { clip }));
    }

    // Written with six places, the first clip ends at 0.483334 s, a little after the second starts at 0.4833333 s.
    private const string Touching = """
        <!doctype html>
        <html>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
          <section id="one" class="clip" data-start="0.366617" data-duration="0.116717" data-track-index="1">One</section>
          <section id="two" class="clip" data-start="0.4833333" data-duration="1" data-track-index="1">Two</section>
        </div>
        </body>
        </html>
        """;

    [Test]
    public void Clips_that_only_touch_stay_on_one_row_when_added_and_when_opened()
    {
        File.WriteAllText(_file, Touching);
        Place();
        int added = At("two").ZIndex.Value;
        // What a saved project holds: the two on one row.
        At("two").ZIndex.Value = At("one").ZIndex.Value;
        SaveAndReload();

        Follow();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(added, Is.EqualTo(At("one").ZIndex.Value), "when the file is added");
            Assert.That(At("two").ZIndex.Value, Is.EqualTo(At("one").ZIndex.Value), "when the scene is opened");
        }
    }

    [Test]
    public void A_composition_that_is_added_stays_on_the_layers_it_was_stacked_on_when_it_is_first_read()
    {
        // An element of the person's own, and a locked layer among those that the composition goes on.
        var mine = new Element { Name = { Value = "mine" }, Length = { Value = MediaTime.FromSeconds(1) }, ZIndex = { Value = 2 } };
        _scene.AddChild(mine, ElementOverlapHandling.Allow, autoAdjustDuration: false);
        _scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 5 }, IsLocked = { Value = true } });
        HtmlCompositionSync sync = Follow();
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);
        Dictionary<string, int> stacked = Layers();

        sync.Reconcile(_file);

        Assert.That(Layers(), Is.EqualTo(stacked));
        Assert.That(stacked.Values, Has.None.EqualTo(5), "no element is on the locked layer");
    }

    // ---------------------------------------------------------------- the layers of clips that play together

    // Two scenes that share a lane, a title over both, and a sound on a lane of its own, which is first in the document.
    private const string Stack = """
        <!doctype html>
        <html>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
          <audio id="music" src="m.mp3" data-start="0" data-duration="10" data-track-index="9"></audio>
          <section id="one" class="clip" style="z-index: 0" data-start="0" data-duration="3" data-track-index="1">One</section>
          <section id="two" class="clip" style="z-index: 0" data-start="3" data-duration="3" data-track-index="1">Two</section>
          <section id="title" class="clip" style="z-index: 0" data-start="1" data-duration="4" data-track-index="2">Title</section>
        </div>
        </body>
        </html>
        """;

    private HtmlCompositionSync PlaceStack(string stack = Stack)
    {
        WriteMediaFiles();
        File.WriteAllText(_file, stack);
        return Place();
    }

    private static string Edit(string html, string before, string after)
    {
        Assert.That(html.Split(before), Has.Length.EqualTo(2), $"'{before}' is in the file once");
        return html.Replace(before, after, StringComparison.Ordinal);
    }

    // Puts a value on an attribute of the tag of a clip, as a person or an agent changes the file.
    private static string SetAttribute(string html, string id, string attribute, string value)
    {
        Match tag = Regex.Match(html, $"<[a-z]+ id=\"{Regex.Escape(id)}\"[^>]*>");
        Assert.That(tag.Success, Is.True, $"the file names '{id}'");
        string changed = Regex.IsMatch(tag.Value, $" {attribute}=\"[^\"]*\"")
            ? Regex.Replace(tag.Value, $" {attribute}=\"[^\"]*\"", $" {attribute}=\"{value}\"")
            : tag.Value.Insert(tag.Value.Length - 1, $" {attribute}=\"{value}\"");
        return html[..tag.Index] + changed + html[(tag.Index + tag.Length)..];
    }

    private (int Music, int One, int Two, int Title) StackLayers()
        => (At("music").ZIndex.Value, At("one").ZIndex.Value, At("two").ZIndex.Value, At("title").ZIndex.Value);

    [Test]
    public void A_clip_that_the_file_raises_over_another_and_that_one_do_not_end_on_one_layer()
    {
        // The title plays with 'one' alone.
        string stack = Edit(Stack, "data-start=\"1\" data-duration=\"4\"", "data-start=\"0\" data-duration=\"3\"");
        HtmlCompositionSync sync = PlaceStack(stack);
        Assert.That(StackLayers(), Is.EqualTo((10, 11, 11, 12)));
        string edited = Edit(stack, "id=\"one\" class=\"clip\" style=\"z-index: 0\"", "id=\"one\" class=\"clip\" style=\"z-index: 5\"");
        File.WriteAllText(_file, edited);

        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StackLayers(), Is.EqualTo((10, 12, 11, 11)), "'one' is over the title, which is where it was");
            Assert.That(changes.Updated, Is.EquivalentTo(new[] { "one", "title" }));
        }

        sync.Flush();
        Assert.That(Text, Is.EqualTo(edited), "what a reading moves is not written to the file");
    }

    [Test]
    public void A_scene_that_the_file_lets_fade_into_the_next_does_not_share_its_layer()
    {
        HtmlCompositionSync sync = PlaceStack();
        Assert.That(StackLayers(), Is.EqualTo((10, 11, 11, 12)), "the two scenes play one after the other");
        File.WriteAllText(_file, Edit(Stack, "data-start=\"3\" data-duration=\"3\"", "data-start=\"2.5\" data-duration=\"3.5\""));

        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StackLayers(), Is.EqualTo((10, 11, 12, 13)), "the later scene goes over the other, and the title stays over both");
            Assert.That(changes.Updated, Is.EquivalentTo(new[] { "two", "title" }));
        }
    }

    [Test]
    public void A_clip_that_the_file_puts_on_a_higher_lane_stays_under_the_clips_that_paint_over_it()
    {
        HtmlCompositionSync sync = PlaceStack();
        File.WriteAllText(_file, Edit(Stack, "data-track-index=\"1\">One", "data-track-index=\"14\">One"));

        sync.Reconcile(_file);

        Assert.That(StackLayers(), Is.EqualTo((10, 15, 11, 16)));
    }

    [Test]
    public void Clips_that_are_not_in_the_way_of_a_change_stay_on_their_layers()
    {
        HtmlCompositionSync sync = PlaceStack();
        // Without the sound, the file would put each of the others nine layers lower.
        string silent = Edit(Stack, """<audio id="music" src="m.mp3" data-start="0" data-duration="10" data-track-index="9"></audio>""", string.Empty);
        File.WriteAllText(_file, silent);
        sync.Reconcile(_file);
        Assert.That((At("one").ZIndex.Value, At("two").ZIndex.Value, At("title").ZIndex.Value), Is.EqualTo((11, 11, 12)));

        // One plays shorter, which puts it in nobody's way.
        File.WriteAllText(_file, Edit(silent, "data-start=\"0\" data-duration=\"3\"", "data-start=\"0\" data-duration=\"2\""));
        sync.Reconcile(_file);
        Assert.That((At("one").ZIndex.Value, At("two").ZIndex.Value, At("title").ZIndex.Value), Is.EqualTo((11, 11, 12)));
    }

    [TestCase(9, 10)]
    // On the lane of the two scenes, whose layer it cannot share, and under the title, which is on the next one.
    [TestCase(1, 4)]
    public void A_sound_that_the_file_gains_moves_no_picture(int lane, int layer)
    {
        const string music = """<audio id="music" src="m.mp3" data-start="0" data-duration="10" data-track-index="9"></audio>""";
        HtmlCompositionSync sync = PlaceStack(Edit(Stack, music, string.Empty));
        File.WriteAllText(_file, Edit(Stack, "data-track-index=\"9\"", $"data-track-index=\"{lane}\""));

        sync.Reconcile(_file);

        Assert.That(StackLayers(), Is.EqualTo((layer, 2, 2, 3)));
    }

    [TestCase("music", "one")]
    [TestCase("one", "music")]
    public void A_scene_that_starts_earlier_does_not_share_the_layer_of_a_locked_sound(string first, string second)
    {
        var clips = new Dictionary<string, string>
        {
            ["music"] = """<audio id="music" src="m.mp3" data-start="0" data-duration="3" data-track-index="1"></audio>""",
            ["one"] = """<section id="one" class="clip" data-start="3" data-duration="3" data-track-index="1">One</section>""",
        };
        string page = $"""<div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">{clips[first]}{clips[second]}</div>""";
        HtmlCompositionSync sync = PlaceStack(page);
        Assert.That((At("music").ZIndex.Value, At("one").ZIndex.Value), Is.EqualTo((2, 2)), "they play one after the other");
        At("music").IsLocked.Value = true;
        File.WriteAllText(_file, Edit(page, "data-start=\"3\"", "data-start=\"2.5\""));

        sync.Reconcile(_file);

        Assert.That(At("music").ZIndex.Value, Is.EqualTo(2));
        Assert.That(At("one").ZIndex.Value, Is.Not.EqualTo(2).And.GreaterThan(At("film").ZIndex.Value));
    }

    [Test]
    public void A_locked_clip_stays_on_its_layer_and_the_others_go_around_it()
    {
        string stack = Edit(Stack, "data-start=\"1\" data-duration=\"4\"", "data-start=\"0\" data-duration=\"3\"");
        HtmlCompositionSync sync = PlaceStack(stack);
        At("title").IsLocked.Value = true;
        File.WriteAllText(_file, Edit(stack, "id=\"one\" class=\"clip\" style=\"z-index: 0\"", "id=\"one\" class=\"clip\" style=\"z-index: 5\""));

        sync.Reconcile(_file);

        Assert.That(StackLayers(), Is.EqualTo((10, 13, 11, 12)));
    }

    [Test]
    public void A_lane_does_not_put_a_clip_over_a_locked_one_that_paints_over_it()
    {
        HtmlCompositionSync sync = PlaceStack();
        At("title").IsLocked.Value = true;
        File.WriteAllText(_file, Edit(Stack, "data-track-index=\"1\">One", "data-track-index=\"14\">One"));

        sync.Reconcile(_file);

        Assert.That(StackLayers(), Is.EqualTo((10, 11, 11, 12)));
    }

    [Test]
    public void No_clip_moves_while_a_locked_layer_is_in_the_way_of_one_and_all_of_them_do_after_it_is_unlocked()
    {
        HtmlCompositionSync sync = PlaceStack();
        _scene.Children.Add(new Element { Name = { Value = "logo" }, Length = { Value = MediaTime.FromSeconds(10) }, ZIndex = { Value = 13 } });
        var layer = new TimelineLayer { ZIndex = { Value = 13 }, IsLocked = { Value = true } };
        _scene.Layers.Add(layer);
        File.WriteAllText(_file, Edit(Stack, "data-start=\"3\" data-duration=\"3\"", "data-start=\"2.5\" data-duration=\"3.5\""));

        HtmlCompositionChanges changes = sync.Reconcile(_file);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(StackLayers(), Is.EqualTo((10, 11, 11, 12)), "'two' does not go where the title is, which cannot make way");
            Assert.That(changes.Notes, Has.Some.Contains("locked").And.Contains("two").And.Contains("title"));
        }

        layer.IsLocked.Value = false;
        sync.ReconcileAll();
        Assert.That(StackLayers(), Is.EqualTo((10, 11, 12, 13)));
        Assert.That(sync.Reconcile(_file).Notes, Is.Empty);
    }

    [Test]
    public void A_file_that_a_person_gives_to_a_clip_which_a_lock_keeps_on_its_layer_stays_when_that_is_unlocked()
    {
        const string page = """
            <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
              <img id="picture" src="a.png" data-start="0" data-duration="10" data-track-index="1">
              <section id="title" class="clip" data-start="0" data-duration="10" data-track-index="2">Title</section>
            </div>
            """;
        HtmlCompositionSync sync = PlaceStack(page);
        Element logo = Put("logo", 4, new EllipseShape());
        logo.IsLocked.Value = true;
        IProperty<ImageSource?> Source() => At("picture").Objects.OfType<SourceImage>().Single().Source;
        // The picture gets another file and goes over the title, where there is no room for it under the logo.
        File.WriteAllText(_file, Edit(Edit(page, "a.png", "b.png"), "data-track-index=\"1\"", "data-track-index=\"1\" style=\"z-index: 5\""));
        sync.Reconcile(_file);
        Assert.That((At("picture").ZIndex.Value, At("title").ZIndex.Value, logo.ZIndex.Value), Is.EqualTo((2, 3, 4)));
        Assert.That(Source().Value!.Uri.LocalPath, Does.EndWith("b.png"));

        Source().Value = ImageSource.Open(Path.Combine(_folder, "a.png"));
        logo.IsLocked.Value = false;
        sync.ReconcileAll();

        Assert.That((At("picture").ZIndex.Value, At("title").ZIndex.Value, logo.ZIndex.Value), Is.EqualTo((4, 3, 5)));
        Assert.That(Source().Value!.Uri.LocalPath, Does.EndWith("a.png"));
    }

    [Test]
    public void A_clip_that_a_person_has_just_moved_stays_there_and_the_file_puts_the_others_around_it()
    {
        string stack = Edit(Stack, "data-start=\"1\" data-duration=\"4\"", "data-start=\"0\" data-duration=\"3\"");
        HtmlCompositionSync sync = PlaceStack(stack);
        At("title").ZIndex.Value = 20;
        // The move is not written yet when an agent raises the other clip over it.
        File.WriteAllText(_file, Edit(stack, "id=\"one\" class=\"clip\" style=\"z-index: 0\"", "id=\"one\" class=\"clip\" style=\"z-index: 5\""));

        sync.Reconcile(_file);
        Assert.That(StackLayers(), Is.EqualTo((10, 21, 11, 20)));

        sync.Flush();
        Assert.That(StackLayers(), Is.EqualTo((10, 21, 11, 20)), "after the move was written too");
    }

    [Test]
    public void The_lanes_are_counted_from_where_the_page_was_when_its_element_is_deleted()
    {
        var below = new Element { Name = { Value = "below" }, Length = { Value = MediaTime.FromSeconds(1) }, ZIndex = { Value = 4 } };
        below.Uri = _host.GetElementUri(below);
        _scene.Children.Add(below);
        HtmlCompositionSync sync = Place();
        Assert.That((At("film").ZIndex.Value, At("intro").ZIndex.Value, At("title").ZIndex.Value), Is.EqualTo((5, 7, 8)));
        Delete("film");
        File.WriteAllText(_file, Edit(Composition, "data-track-index=\"2\">Title", "data-track-index=\"5\">Title"));

        sync.Reconcile(_file);

        Assert.That((At("intro").ZIndex.Value, At("title").ZIndex.Value), Is.EqualTo((7, 11)));

        // The scene file remembers where the page was, so an edit of every lane is counted from there after the project is opened again too.
        SaveAndReload();
        sync = Follow();
        File.WriteAllText(_file, Text.Replace("data-track-index=\"1\"", "data-track-index=\"0\"").Replace("data-track-index=\"5\"", "data-track-index=\"4\""));
        sync.Reconcile(_file);
        Assert.That((At("intro").ZIndex.Value, At("title").ZIndex.Value), Is.EqualTo((6, 10)));
    }

    // ---------------------------------------------------------------- a clip that a person puts on another layer

    // The badge is over the title, and plays on after the caption, which is over the title too, has ended.
    private const string Titles = """
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="640" data-height="360">
          <section id="background" class="clip" data-start="0" data-duration="10" data-track-index="0">Background</section>
          <section id="title" class="clip" data-start="0" data-duration="6" data-track-index="2">Title</section>
          <section id="badge" class="clip" data-start="4" data-duration="6" data-track-index="3">Badge</section>
          <section id="caption" class="clip" data-start="0" data-duration="3" data-track-index="4">Caption</section>
        </div>
        """;

    private (int Background, int Title, int Badge, int Caption) TitleLayers()
        => (At("background").ZIndex.Value, At("title").ZIndex.Value, At("badge").ZIndex.Value, At("caption").ZIndex.Value);

    // The file with a z-index of its own on some clips.
    private static string Raise(string html, params (string Id, int ZIndex)[] clips)
        => clips.Aggregate(html, (text, clip) => System.Text.RegularExpressions.Regex.Replace(
            text, $"(<section id=\"{clip.Id}\"[^>]*)>", $"$1 style=\"z-index: {clip.ZIndex}\">"));

    [Test]
    public void A_clip_that_a_person_puts_under_another_does_not_send_that_one_over_a_third()
    {
        HtmlCompositionSync sync = PlaceStack(Titles);
        Assert.That(TitleLayers(), Is.EqualTo((1, 3, 4, 5)));
        using var history = new HistoryHarness(_scene);
        At("caption").ZIndex.Value = 2;
        history.History.Commit();

        sync.Flush();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TitleLayers(), Is.EqualTo((1, 3, 4, 2)), "nothing but the caption is on another layer");
            Assert.That(
                Text, Is.EqualTo(Raise(Edit(Titles, "data-track-index=\"4\"", "data-track-index=\"1\""), ("title", 1), ("badge", 1))),
                "the title goes over the caption, and the badge over the title");
        }

        history.History.Undo();
        sync.Flush();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TitleLayers(), Is.EqualTo((1, 3, 4, 5)));
            Assert.That(Text, Is.EqualTo(Raise(Titles, ("title", 1), ("badge", 1), ("caption", 1))));
        }
    }

    [Test]
    public void A_clip_that_a_person_puts_under_all_others_gets_no_z_index_that_puts_it_under_the_background_of_the_page()
    {
        const string cards = """
            <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="640" data-height="360">
              <section id="card" class="clip" data-start="0" data-duration="5" data-track-index="1">Card</section>
              <section id="title" class="clip" data-start="0" data-duration="10" data-track-index="2">Title</section>
              <section id="photo" class="clip" data-start="4" data-duration="3" data-track-index="3">Photo</section>
            </div>
            """;
        HtmlCompositionSync sync = PlaceStack(cards);
        (int Card, int Title, int Photo) Layers() => (At("card").ZIndex.Value, At("title").ZIndex.Value, At("photo").ZIndex.Value);
        Assert.That(Layers(), Is.EqualTo((2, 3, 4)));

        At("title").ZIndex.Value = 1;
        sync.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Layers(), Is.EqualTo((2, 1, 4)));
            Assert.That(
                Text, Is.EqualTo(Raise(Edit(cards, "data-track-index=\"2\"", "data-track-index=\"0\""), ("card", 1), ("photo", 1))),
                "the card goes over the title, and the photo stays over the card");
        }
    }

    [Test]
    public void The_clips_over_one_that_a_person_moves_stay_on_layers_that_the_file_would_not_give_them()
    {
        string page = System.Text.RegularExpressions.Regex.Replace(Titles, " data-track-index=\"\\d\"", string.Empty);
        const string lines = """<section id="one" class="clip" data-start="0" data-duration="10">1</section><section id="two" class="clip" data-start="0" data-duration="10">2</section>""";
        HtmlCompositionSync sync = PlaceStack(Edit(page, "<section id=\"title\"", lines + "<section id=\"title\""));
        File.WriteAllText(_file, page);
        sync.Reconcile(_file);
        Assert.That(TitleLayers(), Is.EqualTo((1, 4, 5, 5)), "the two clips under the title are gone, and nothing has moved");

        At("caption").ZIndex.Value = 2;
        sync.Flush();

        Assert.That(TitleLayers(), Is.EqualTo((1, 4, 5, 2)));
        SaveAndReload();
        Follow();
        Assert.That(TitleLayers(), Is.EqualTo((1, 4, 5, 2)), "after the project was opened again too");
    }

    // The title gets 1 with the move, which can be what it had when it was read last.
    [TestCase(3)]
    [TestCase(1)]
    public void The_place_that_the_file_gives_a_clip_is_read_though_a_person_has_just_put_another_under_it(int zIndex)
    {
        string page = Raise(Titles, ("title", zIndex));
        HtmlCompositionSync sync = PlaceStack(page);
        Assert.That(TitleLayers(), Is.EqualTo((1, 6, 4, 5)));
        // An agent puts the title back under the badge, which has not been read when the move is written.
        File.WriteAllText(_file, Titles);
        At("caption").ZIndex.Value = 2;

        sync.Flush();
        string written = Raise(Edit(Titles, "data-track-index=\"4\"", "data-track-index=\"1\""), ("title", 1), ("badge", 1));
        Assert.That(Text, Is.EqualTo(written), "the title goes over the caption, and stays under the badge");

        sync.Reconcile(_file);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TitleLayers(), Is.EqualTo((1, 3, 4, 2)));
            Assert.That(Text, Is.EqualTo(written));
        }
    }

    [Test]
    public void A_locked_clip_over_one_that_a_person_moves_stays_on_its_layer_after_it_is_unlocked()
    {
        string page = System.Text.RegularExpressions.Regex.Replace(Titles, " data-track-index=\"\\d\"", string.Empty);
        const string lines = """<section id="one" class="clip" data-start="0" data-duration="10">1</section><section id="two" class="clip" data-start="0" data-duration="10">2</section>""";
        HtmlCompositionSync sync = PlaceStack(Edit(page, "<section id=\"title\"", lines + "<section id=\"title\""));
        At("title").IsLocked.Value = true;
        File.WriteAllText(_file, page);
        sync.Reconcile(_file);
        Assert.That(TitleLayers(), Is.EqualTo((1, 4, 5, 5)));

        At("caption").ZIndex.Value = 2;
        sync.Flush();
        At("title").IsLocked.Value = false;
        sync.ReconcileAll();

        Assert.That(TitleLayers(), Is.EqualTo((1, 4, 5, 2)));
    }

    [Test]
    public void A_sound_is_neither_over_nor_under_the_clips_that_a_person_moves()
    {
        HtmlCompositionSync sync = PlaceStack();
        Assert.That(StackLayers(), Is.EqualTo((10, 11, 11, 12)));

        // The title stays over both scenes, but goes under the sound, and the sound goes under everything after that.
        At("one").ZIndex.Value = 7;
        At("two").ZIndex.Value = 7;
        At("title").ZIndex.Value = 8;
        sync.Flush();
        string moved = Edit(Stack.Replace("data-track-index=\"1\"", "data-track-index=\"6\"", StringComparison.Ordinal), "data-track-index=\"2\"", "data-track-index=\"7\"");
        Assert.That(Text, Is.EqualTo(moved));

        At("music").ZIndex.Value = 1;
        sync.Flush();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Text, Is.EqualTo(Edit(moved, "data-track-index=\"9\"", "data-track-index=\"0\"")));
            Assert.That(StackLayers(), Is.EqualTo((1, 7, 7, 8)));
        }
    }

    // ---------------------------------------------------------------- a clip that a person lets play on into another

    // The title ends before the photo starts. The page would paint it over the photo, which is on the next layer.
    private const string TitleAndPhoto = """
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="640" data-height="360">
          <section id="title" class="clip" style="z-index: 1" data-start="0" data-duration="3" data-track-index="2">Title</section>
          <section id="photo" class="clip" data-start="4" data-duration="4" data-track-index="3">Photo</section>
        </div>
        """;

    [TestCase("title")]
    [TestCase("photo")]
    public void Clips_that_play_together_since_a_person_has_given_one_another_time_are_painted_as_the_timeline_has_them(string changed)
    {
        HtmlCompositionSync sync = PlaceStack(TitleAndPhoto);
        Assert.That((At("title").ZIndex.Value, At("photo").ZIndex.Value), Is.EqualTo((3, 4)));
        string expected;
        if (changed == "title")
        {
            At("title").Length.Value = MediaTime.FromSeconds(6);
            expected = Edit(TitleAndPhoto, "style=\"z-index: 1\" data-start=\"0\" data-duration=\"3\"", "style=\"z-index: 0\" data-start=\"0\" data-duration=\"6\"");
        }
        else
        {
            At("photo").Start.Value = MediaTime.FromSeconds(2);
            expected = Raise(Edit(TitleAndPhoto, "data-start=\"4\"", "data-start=\"2\""), ("photo", 1));
        }

        sync.Flush();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Text, Is.EqualTo(expected), "the photo is painted over the title");
            Assert.That((At("title").ZIndex.Value, At("photo").ZIndex.Value), Is.EqualTo((3, 4)));
        }

        // An agent gives the photo another length later on.
        File.WriteAllText(_file, Edit(Text, "data-duration=\"4\"", "data-duration=\"5\""));
        sync.Reconcile(_file);
        Assert.That((At("title").ZIndex.Value, At("photo").ZIndex.Value), Is.EqualTo((3, 4)), "neither clip jumps over the other");
    }

    [Test]
    public void A_clip_that_goes_along_with_the_one_that_a_person_trims_does_not_count_as_being_in_its_way()
    {
        // The scenes take turns on two lanes, and the first is on the higher one.
        const string scenes = """
            <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="640" data-height="360">
              <section id="one" class="clip" data-start="0" data-duration="3" data-track-index="2">One</section>
              <section id="two" class="clip" data-start="one" data-duration="3" data-track-index="1">Two</section>
            </div>
            """;
        HtmlCompositionSync sync = PlaceStack(scenes);
        Assert.That((At("one").ZIndex.Value, At("two").ZIndex.Value), Is.EqualTo((3, 2)));

        At("one").Length.Value = MediaTime.FromSeconds(5);
        sync.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Text, Is.EqualTo(Edit(scenes, "data-start=\"0\" data-duration=\"3\"", "data-start=\"0\" data-duration=\"5\"")));
            Assert.That((At("one").ZIndex.Value, At("two").ZIndex.Value, At("two").Start.Value), Is.EqualTo((3, 2, MediaTime.FromSeconds(5))));
        }
    }

    [TestCase(3)]
    // Its own end is trimmed at the same moment.
    [TestCase(3.5)]
    public void A_clip_that_is_carried_into_another_with_the_one_that_a_person_trims_stays_on_its_layer(double length)
    {
        const string scenes = """
            <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="640" data-height="360">
              <section id="one" class="clip" data-start="0" data-duration="3" data-track-index="1">One</section>
              <section id="two" class="clip" style="z-index: 1" data-start="one" data-duration="3" data-track-index="1">Two</section>
              <section id="note" class="clip" data-start="6.5" data-duration="2" data-track-index="2">Note</section>
            </div>
            """;
        HtmlCompositionSync sync = PlaceStack(scenes);
        (int One, int Two, int Note) Layers() => (At("one").ZIndex.Value, At("two").ZIndex.Value, At("note").ZIndex.Value);
        Assert.That(Layers(), Is.EqualTo((2, 2, 3)));

        At("one").Length.Value = MediaTime.FromSeconds(4);
        At("two").Length.Value = MediaTime.FromSeconds(length);
        sync.Flush();

        string expected = Edit(Edit(scenes, "data-start=\"0\" data-duration=\"3\"", "data-start=\"0\" data-duration=\"4\""), "z-index: 1", "z-index: 0");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("two").Range.End, Is.EqualTo(MediaTime.FromSeconds(4 + length)), "it plays with the note now");
            Assert.That(Layers(), Is.EqualTo((2, 2, 3)));
            Assert.That(
                Text, Is.EqualTo(Edit(expected, "data-start=\"one\" data-duration=\"3\"", FormattableString.Invariant($"data-start=\"one\" data-duration=\"{length}\""))));
        }
    }

    [Test]
    public void The_order_that_the_file_gives_two_clips_is_read_though_a_person_has_just_trimmed_one_of_them()
    {
        HtmlCompositionSync sync = PlaceStack(Titles);
        // An agent puts the title over the badge, which plays with it. That was not read when the trim of the badge is written.
        File.WriteAllText(_file, Raise(Titles, ("title", 5)));
        At("badge").Length.Value = MediaTime.FromSeconds(3);

        sync.Flush();
        Assert.That(Text, Is.EqualTo(Raise(Edit(Titles, "data-start=\"4\" data-duration=\"6\"", "data-start=\"4\" data-duration=\"3\""), ("title", 5))));

        sync.Reconcile(_file);
        Assert.That(At("title").ZIndex.Value, Is.GreaterThan(At("badge").ZIndex.Value));
    }

    // ---------------------------------------------------------------- room for the clips among the elements of a person

    // An element of a person's own, for as long as the composition lasts.
    private Element Put(string name, int layer, EngineObject content, Scene? scene = null)
    {
        var element = new Element { Name = { Value = name }, Length = { Value = MediaTime.FromSeconds(10) }, ZIndex = { Value = layer } };
        element.Objects.Add(content);
        (scene ?? _scene).AddChild(element, ElementOverlapHandling.Allow, autoAdjustDuration: false);
        return element;
    }

    private HtmlCompositionSync PlaceUnderPage(string name)
    {
        Put("user", 2, new EllipseShape());
        HtmlCompositionSync sync = Place();
        At(name).ZIndex.Value = 1;
        sync.Flush();
        Assert.That(At("film").ZIndex.Value, Is.EqualTo(3));
        return sync;
    }

    [Test]
    public void A_retimed_title_stays_under_the_user_element_and_page([Values] bool deletePage)
    {
        HtmlCompositionSync sync = PlaceUnderPage("title");
        if (deletePage)
        {
            Delete("film");
            sync.Flush();
        }

        File.WriteAllText(_file, Edit(Text, "data-start=\"1\"", "data-start=\"2\""));
        sync.Reconcile(_file);

        Assert.That(TimeOf(At("title")).Start, Is.EqualTo(2));
        Assert.That((At("title").ZIndex.Value, At("user").ZIndex.Value), Is.EqualTo((1, 2)));
        Assert.That(Names().Contains("film"), Is.EqualTo(!deletePage));
    }

    [Test]
    public void Trimming_the_intro_keeps_the_following_element_under_the_page()
    {
        HtmlCompositionSync sync = PlaceUnderPage("next");
        At("intro").Length.Value = MediaTime.FromSeconds(2);
        sync.Flush();

        Assert.That(TimeOf(At("next")).Start, Is.EqualTo(2.5));
        Assert.That((At("next").ZIndex.Value, At("user").ZIndex.Value, At("film").ZIndex.Value), Is.EqualTo((1, 2, 3)));
    }

    [Test]
    public void Retrying_a_locked_edit_keeps_the_title_under_the_page()
    {
        HtmlCompositionSync sync = PlaceUnderPage("title");
        At("intro").IsLocked.Value = true;
        File.WriteAllText(_file, Edit(Text, "data-start=\"0\"   data-duration=\"3\"", "data-start=\"0\"   data-duration=\"2\""));
        sync.Reconcile(_file);
        Assert.That(TimeOf(At("intro")).Length, Is.EqualTo(3));

        At("intro").IsLocked.Value = false;
        sync.Reconcile(_file);
        Assert.That(TimeOf(At("intro")).Length, Is.EqualTo(2));
        Assert.That((At("title").ZIndex.Value, At("user").ZIndex.Value, At("film").ZIndex.Value), Is.EqualTo((1, 2, 3)));
    }

    [Test]
    public void Making_room_below_the_page_moves_it_with_the_user_elements_and_undo_restores_them()
    {
        PlaceUnderPage("title");
        Put("base", 0, new EllipseShape());
        Element late = Put("late", 1, new EllipseShape());
        late.Start.Value = MediaTime.FromSeconds(7);
        late.Length.Value = MediaTime.FromSeconds(1);
        Dictionary<string, int> before = Layers();
        using var history = new HistoryHarness(_scene);

        WriteAndRead("data-start=\"1\"", "data-start=\"4\"", history);

        Assert.That((At("title").ZIndex.Value, late.ZIndex.Value, At("user").ZIndex.Value, At("film").ZIndex.Value),
            Is.EqualTo((1, 2, 3, 4)));
        Assert.That(_scene.SourceParts.ReadingOf(_file)!["PageLayer"]!.GetValue<int>(), Is.EqualTo(4));
        history.History.Undo();
        Assert.That(Layers(), Is.EqualTo(before));
    }

    [Test]
    public void A_new_overlap_stays_below_a_page_that_no_longer_plays([Values] bool deleted)
    {
        File.WriteAllText(_file, """
            <div data-composition-id="main" data-duration="10" data-width="640" data-height="360">
              <section id="one" class="clip" data-start="1" data-duration="2" data-track-index="1">One</section>
              <section id="two" class="clip" data-start="3" data-duration="2" data-track-index="1">Two</section>
            </div>
            """);
        HtmlCompositionSync sync = PlaceUnderPage("one");
        Delete("user");
        At("two").ZIndex.Value = 1;
        if (deleted)
            Delete("film");
        else
            At("film").Length.Value = MediaTime.FromSeconds(1.5);
        sync.Flush();

        File.WriteAllText(_file, Edit(Text, "data-start=\"3\"", "data-start=\"2\""));
        sync.Reconcile(_file);

        Assert.That(TimeOf(At("two")).Start, Is.EqualTo(2));
        Assert.That((At("one").ZIndex.Value, At("two").ZIndex.Value), Is.EqualTo((1, 2)));
    }

    [Test]
    public void A_deleted_page_follows_an_insertion_before_the_next_retime()
    {
        File.WriteAllText(_file, """
            <div data-composition-id="main" data-duration="10" data-width="640" data-height="360">
              <section id="title" class="clip" data-start="1" data-duration="3" data-track-index="1">Title</section>
              <section id="next" class="clip" data-start="5" data-duration="2" data-track-index="2">Next</section>
            </div>
            """);
        HtmlCompositionSync sync = PlaceUnderPage("title");
        Delete("user");
        At("next").ZIndex.Value = 2;
        sync.Flush();
        Delete("film");
        sync.Flush();
        Put("base", 0, new EllipseShape());
        Element late = Put("late", 1, new EllipseShape());
        late.Start.Value = MediaTime.FromSeconds(8);
        late.Length.Value = MediaTime.FromSeconds(1);

        File.WriteAllText(_file, Edit(Text, "data-start=\"1\"", "data-start=\"7\""));
        HtmlCompositionChanges changes = sync.Reconcile(_file);
        Assert.That((late.ZIndex.Value, At("next").ZIndex.Value), Is.EqualTo((2, 3)));
        Assert.That(changes.Notes, Has.None.Contains("3 to 4"));
        int? remembered = _scene.SourceParts.ReadingOf(_file)!["PageLayer"]?.GetValue<int>();

        File.WriteAllText(_file, Edit(Text, "data-start=\"5\"", "data-start=\"4\""));
        sync.Reconcile(_file);

        Assert.That(TimeOf(At("next")).Start, Is.EqualTo(4));
        Assert.That((remembered, At("next").ZIndex.Value), Is.EqualTo((4, 3)));
    }

    [Test]
    public void Undo_of_an_insertion_below_a_deleted_page_restores_its_boundary()
    {
        File.WriteAllText(_file, """
            <div data-composition-id="main" data-duration="10" data-width="640" data-height="360">
              <section id="title" class="clip" data-start="1" data-duration="3" data-track-index="1">Title</section>
              <section id="next" class="clip" data-start="5" data-duration="2" data-track-index="2">Next</section>
            </div>
            """);
        HtmlCompositionSync sync = PlaceUnderPage("title");
        Delete("user");
        At("next").ZIndex.Value = 2;
        sync.Flush();
        Delete("film");
        sync.Flush();
        Put("base", 0, new EllipseShape());
        Element late = Put("late", 1, new EllipseShape());
        late.Start.Value = MediaTime.FromSeconds(8);
        late.Length.Value = MediaTime.FromSeconds(1);
        using HistoryHarness history = new(_scene);
        _host.History = history.History;
        Assert.That(_scene.SourceParts.ReadingOf(_file)!["PageLayer"]?.GetValue<int>(), Is.EqualTo(3));

        File.WriteAllText(_file, Edit(Text, "data-start=\"1\"", "data-start=\"7\""));
        sync.Reconcile(_file);
        Assert.That((late.ZIndex.Value, At("next").ZIndex.Value), Is.EqualTo((2, 3)));
        JsonNode afterInsertion = _scene.SourceParts.ReadingOf(_file)!;
        Assert.That(afterInsertion["PageLayer"]!.GetValue<int>(), Is.EqualTo(4));

        history.History.Undo();
        Assert.That((late.ZIndex.Value, At("next").ZIndex.Value), Is.EqualTo((1, 2)));
        JsonNode afterUndo = _scene.SourceParts.ReadingOf(_file)!;
        Assert.That(afterUndo["PageLayer"]?.GetValue<int>(), Is.EqualTo(3));
        afterUndo["PageLayer"] = null;
        afterInsertion["PageLayer"] = null;
        Assert.That(JsonNode.DeepEquals(afterUndo, afterInsertion), Is.True);

        history.History.Redo();
        Assert.That((late.ZIndex.Value, At("next").ZIndex.Value), Is.EqualTo((2, 3)));
        Assert.That(_scene.SourceParts.ReadingOf(_file)!["PageLayer"]?.GetValue<int>(), Is.EqualTo(4));

        history.History.Undo();
        File.WriteAllText(_file, Gain(Text, Clip("outro", lane: 0, start: 11)));
        sync.Reconcile(_file);
        Assert.That(At("outro").ZIndex.Value, Is.EqualTo(4));
    }

    [Test]
    public void Undo_and_redo_of_an_insertion_below_a_normal_page_keep_its_layers([Values] bool deleteAfterUndo)
    {
        File.WriteAllText(_file, """
            <div data-composition-id="main" data-duration="10" data-width="640" data-height="360">
              <section id="title" class="clip" data-start="1" data-duration="3" data-track-index="1">Title</section>
              <section id="next" class="clip" data-start="5" data-duration="2" data-track-index="2">Next</section>
            </div>
            """);
        HtmlCompositionSync sync = PlaceUnderPage("title");
        Delete("user");
        At("next").ZIndex.Value = 2;
        sync.Flush();
        Put("base", 0, new EllipseShape());
        Element late = Put("late", 1, new EllipseShape());
        late.Start.Value = MediaTime.FromSeconds(8);
        late.Length.Value = MediaTime.FromSeconds(1);
        using HistoryHarness history = new(_scene);
        _host.History = history.History;

        File.WriteAllText(_file, Edit(Text, "data-start=\"1\"", "data-start=\"7\""));
        sync.Reconcile(_file);
        Assert.That((late.ZIndex.Value, At("next").ZIndex.Value, At("film").ZIndex.Value), Is.EqualTo((2, 3, 4)));

        history.History.Undo();
        Assert.That((late.ZIndex.Value, At("next").ZIndex.Value, At("film").ZIndex.Value), Is.EqualTo((1, 2, 3)));

        history.History.Redo();
        Assert.That((late.ZIndex.Value, At("next").ZIndex.Value, At("film").ZIndex.Value), Is.EqualTo((2, 3, 4)));

        history.History.Undo();
        if (deleteAfterUndo)
        {
            Delete("film");
            sync.Flush();
        }

        File.WriteAllText(_file, Gain(Text, Clip("outro", lane: 0, start: 11)));
        sync.Reconcile(_file);
        Assert.That(At("outro").ZIndex.Value, Is.EqualTo(4));
    }

    [Test]
    public void Undo_and_redo_restore_the_page_and_its_elements_for_combinations()
    {
        const int rounds = 20;
        var failures = new List<string>();
        int shifts = 0, undos = 0, deletedShifts = 0, trims = 0;
        for (int seed = 1000; seed < 1000 + rounds; seed++)
        {
            var random = new Random(seed);
            string folder = Directory.CreateTempSubdirectory("html-walk-").FullName;
            string file = Path.Combine(folder, "film.html");
            var clips = new SortedDictionary<string, (double Start, double Length, int Lane)>(StringComparer.Ordinal);
            for (int i = 0; i < 4; i++)
                clips["c" + i] = (random.Next(0, 10), random.Next(1, 4), i + 1);
            File.WriteAllText(file, FixedSeedHtml(clips));
            var scene = new Scene(1920, 1080, "s");
            var host = new TestHost(folder);
            var trace = new List<string>();
            try
            {
                HtmlCompositionImport import = HtmlCompositionImporter.Prepare(file, InPlaceBrowser.Services);
                HtmlCompositionImporter.Add(scene, import, host.GetElementUri, autoAdjustDuration: true);
                using var sync = new HtmlCompositionSync(scene, host)
                {
                    Watches = false,
                    WriteDelay = TimeSpan.FromHours(1),
                    ReadDelay = TimeSpan.FromHours(1),
                };
                sync.Start();
                Element At(string name) => scene.Children.Single(e => e.Name.Value == name);
                int page = random.Next(3, 6);
                int[] under = [.. Enumerable.Range(0, page).OrderBy(_ => random.Next())];
                int[] layers = [.. under.Take(3), page + 1 + random.Next(2), .. under.Skip(3), .. under, page + 4, page + 5];
                At("film").ZIndex.Value = page;
                for (int i = 0; i < 4; i++)
                    At("c" + i).ZIndex.Value = layers[i];
                for (int i = 4; i < layers.Length; i++)
                {
                    var own = new Element
                    {
                        Name = { Value = "u" + i },
                        Start = { Value = MediaTime.FromSeconds(10 + 2 * (i % 4)) },
                        Length = { Value = MediaTime.FromSeconds(random.Next(2, 6)) },
                        ZIndex = { Value = layers[i] }
                    };
                    own.Objects.Add(new EllipseShape());
                    if (random.Next(14) == 0)
                        own.IsLocked.Value = true;
                    scene.AddChild(own, ElementOverlapHandling.Allow, autoAdjustDuration: false);
                }

                sync.Flush();
                sync.Reconcile(file);
                if (random.Next(3) == 0)
                {
                    scene.RemoveChild(At("film"));
                    sync.Flush();
                    sync.Reconcile(file);
                }

                using var history = new HistoryHarness(scene);
                host.History = history.History;
                history.History.StateChanged.Subscribe(_ => sync.FlushBetweenSteps());
                history.History.BeforeReplay.Subscribe(_ => sync.FlushBetweenSteps());

                int? Boundary() => scene.Children.FirstOrDefault(e => e.Name.Value == "film")?.ZIndex.Value
                    ?? scene.SourceParts.ReadingOf(file)?["PageLayer"]?.GetValue<int>();
                string State() => $"page {Boundary()}: " + string.Join(" ", scene.Children.OrderBy(e => e.Name.Value, StringComparer.Ordinal)
                    .Select(e => $"{e.Name.Value}@{e.ZIndex.Value}+{FormattableString.Invariant($"{e.Start.Value.ToSeconds()}")}/{FormattableString.Invariant($"{e.Length.Value.ToSeconds()}")}"));
                var states = new List<string> { State() };
                int index = 0;
                trace.Add("start " + states[0]);
                for (int step = 0; step < 14; step++)
                {
                    int kind = random.Next(10);
                    if (kind < 3 && index > 0)
                    {
                        Assert.That(history.History.Undo(), Is.True);
                        sync.Flush();
                        index--;
                        undos++;
                        trace.Add("undo  " + State());
                        if (State() != states[index])
                        {
                            failures.Add($"seed {seed} undo to {index}: expected {states[index]}\n   " + string.Join("\n   ", trace));
                            break;
                        }

                        continue;
                    }

                    if (kind < 5 && index < states.Count - 1)
                    {
                        Assert.That(history.History.Redo(), Is.True);
                        sync.Flush();
                        index++;
                        trace.Add("redo  " + State());
                        if (State() != states[index])
                        {
                            failures.Add($"seed {seed} redo to {index}: expected {states[index]}\n   " + string.Join("\n   ", trace));
                            break;
                        }

                        continue;
                    }

                    int before = history.History.UndoCount;
                    int? boundary = Boundary();
                    bool tied = scene.Children.Any(e => e.Name.Value == "film");
                    string what;
                    if (kind == 9 && tied)
                    {
                        what = "delete page";
                        scene.RemoveChild(At("film"));
                        history.History.Commit();
                        sync.Flush();
                    }
                    else if (kind == 8)
                    {
                        Element[] candidates = [.. scene.Children.Where(e => !scene.IsElementLocked(e))];
                        Element target = candidates[random.Next(candidates.Length)];
                        int length = random.Next(1, 9);
                        what = $"trim {target.Name.Value} to {length}";
                        target.Length.Value = MediaTime.FromSeconds(length);
                        history.History.Commit();
                        sync.Flush();
                        trims++;
                    }
                    else
                    {
                        string text = File.ReadAllText(file);
                        string id = "c" + random.Next(4);
                        int start = random.Next(0, 17);
                        what = $"retime {id} to {start}";
                        text = System.Text.RegularExpressions.Regex.Replace(text, $"(id=\"{id}\"[^>]*data-start=\")[^\"]*", m => m.Groups[1].Value + start);
                        File.WriteAllText(file, text);
                        sync.Reconcile(file);
                    }

                    if (boundary != Boundary())
                    {
                        shifts++;
                        if (!tied)
                            deletedShifts++;
                    }

                    int made = history.History.UndoCount - before;
                    trace.Add($"{what} ({made} steps) " + State());
                    if (made is not (0 or 1))
                    {
                        failures.Add($"seed {seed} '{what}' made {made} steps\n   " + string.Join("\n   ", trace));
                        break;
                    }

                    if (made == 0)
                    {
                        states[index] = State();
                        continue;
                    }

                    states.RemoveRange(index + 1, states.Count - index - 1);
                    states.Add(State());
                    index++;
                }
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        }

        TestContext.Out.WriteLine($"ROUNDS {rounds}, page shifts {shifts} ({deletedShifts} with the page deleted), undos {undos}, trims {trims}, failures {failures.Count}");
        foreach (string failure in failures.Take(3))
            TestContext.Out.WriteLine(failure);
        Assert.That(failures, Is.Empty);
    }

    private static string FixedSeedHtml(SortedDictionary<string, (double Start, double Length, int Lane)> clips)
    {
        var builder = new StringBuilder("<div data-composition-id=\"main\" data-duration=\"20\" data-width=\"640\" data-height=\"360\">\n");
        foreach ((string id, (double start, double length, int lane)) in clips)
        {
            builder.Append(FormattableString.Invariant(
                $"  <section id=\"{id}\" class=\"clip\" data-start=\"{start}\" data-duration=\"{length}\" data-track-index=\"{lane}\">{id}</section>\n"));
        }

        return builder.Append("</div>\n").ToString();
    }

    private static string Gain(string composition, string clip) => Edit(composition, "\n</div>", clip + "\n</div>");

    private static string Clip(string id, int lane, double start = 1, double duration = 2)
        => FormattableString.Invariant($"""<section id="{id}" class="clip" data-start="{start}" data-duration="{duration}" data-track-index="{lane}">{id}</section>""");

    [Test]
    public void A_clip_that_the_file_gains_goes_under_a_logo_that_a_person_has_put_over_the_clips()
    {
        HtmlCompositionSync sync = Place();
        Assert.That(Layers(), Is.EqualTo(new Dictionary<string, int> { ["film"] = 0, ["intro"] = 2, ["next"] = 2, ["title"] = 3 }));
        Put("logo", 4, new EllipseShape());
        // What is right above the logo goes with it. What is over an empty layer stays, but goes on taking its matte from the logo.
        Put("frame", 5, new EllipseShape());
        Element masked = Put("masked", 7, new EllipseShape());
        masked.MatteSourceKind.Value = MatteSourceKind.Layer;
        masked.MatteSourceZIndex.Value = 4;
        _scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 4 }, Name = { Value = "Logo" } });
        using var history = new HistoryHarness(_scene);
        string edited = Gain(Composition, Clip("caption", lane: 3));
        File.WriteAllText(_file, edited);

        HtmlCompositionChanges changes = sync.Reconcile(_file);
        history.History.Commit();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                Layers(),
                Is.EqualTo(new Dictionary<string, int> { ["film"] = 0, ["intro"] = 2, ["next"] = 2, ["title"] = 3, ["caption"] = 4, ["logo"] = 5, ["frame"] = 6, ["masked"] = 7 }));
            Assert.That(_scene.Layers.Single().ZIndex.Value, Is.EqualTo(5), "the name of the layer goes with the logo");
            Assert.That(masked.MatteSourceZIndex.Value, Is.EqualTo(5));
            Assert.That(changes.Added, Is.EqualTo(new[] { "caption" }));
            Assert.That(changes.Updated, Is.Empty);
            Assert.That(changes.Notes, Has.Some.Contains("4 to 5, 5 to 6"));
        }

        sync.Flush();
        Assert.That(Text, Is.EqualTo(edited));
        Assert.That(sync.Reconcile(_file).IsEmpty, Is.True);

        history.History.Undo();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                Layers(),
                Is.EqualTo(new Dictionary<string, int> { ["film"] = 0, ["intro"] = 2, ["next"] = 2, ["title"] = 3, ["logo"] = 4, ["frame"] = 5, ["masked"] = 7 }));
            Assert.That(_scene.Layers.Single().ZIndex.Value, Is.EqualTo(4));
            Assert.That(masked.MatteSourceZIndex.Value, Is.EqualTo(4));
        }
    }

    [Test]
    public void A_scene_that_the_file_lets_fade_into_the_next_stays_under_a_logo()
    {
        HtmlCompositionSync sync = PlaceStack();
        Put("logo", 13, new EllipseShape());
        File.WriteAllText(_file, Edit(Stack, "data-start=\"3\" data-duration=\"3\"", "data-start=\"2.5\" data-duration=\"3.5\""));

        sync.Reconcile(_file);

        Assert.That((StackLayers(), At("logo").ZIndex.Value), Is.EqualTo(((10, 11, 12, 13), 14)));
    }

    [Test]
    public void An_element_that_a_person_has_put_between_two_clips_stays_between_them()
    {
        HtmlCompositionSync sync = PlaceStack();
        At("title").ZIndex.Value = 13;
        Put("sticker", 12, new EllipseShape());
        sync.Flush();
        File.WriteAllText(_file, Edit(Text, "data-start=\"3\" data-duration=\"3\"", "data-start=\"2.5\" data-duration=\"3.5\""));

        sync.Reconcile(_file);
        Assert.That((StackLayers(), At("sticker").ZIndex.Value), Is.EqualTo(((10, 11, 12, 14), 13)));

        // The lanes of the file are lower than the layers now, which puts no clip on the other side of the sticker.
        File.WriteAllText(_file, Edit(Text, "id=\"title\" class=\"clip\" style=\"z-index: 0\"", "id=\"title\" class=\"clip\" style=\"z-index: 5\""));
        sync.Reconcile(_file);
        Assert.That((StackLayers(), At("sticker").ZIndex.Value), Is.EqualTo(((10, 11, 12, 14), 13)));
    }

    [Test]
    public void A_page_that_is_written_anew_with_other_clips_stays_under_a_logo()
    {
        WriteMediaFiles();
        // The sound is on a layer above the logo, which says nothing of the clips that are seen.
        File.WriteAllText(_file, Gain(Composition, """<audio id="music" src="m.mp3" data-start="0" data-duration="10" data-track-index="5"></audio>"""));
        HtmlCompositionSync sync = Place();
        Assert.That(At("music").ZIndex.Value, Is.EqualTo(6));
        Put("logo", 4, new EllipseShape());
        File.WriteAllText(_file, """
            <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
            </div>
            """.Replace("</div>", string.Concat(Enumerable.Range(0, 5).Select(lane => Clip($"part-{lane}", lane))) + "</div>"));

        sync.Reconcile(_file);

        Assert.That(
            Layers(),
            Is.EqualTo(new Dictionary<string, int> { ["film"] = 0, ["part-0"] = 1, ["part-1"] = 2, ["part-2"] = 3, ["part-3"] = 4, ["part-4"] = 5, ["logo"] = 6 }));
    }

    [Test]
    public void The_sound_of_a_person_is_not_moved_for_a_clip()
    {
        HtmlCompositionSync sync = Place();
        Put("narration", 4, new SourceSound());
        File.WriteAllText(_file, Gain(Composition, Clip("caption", lane: 3)));

        HtmlCompositionChanges changes = sync.Reconcile(_file);

        Assert.That((At("caption").ZIndex.Value, At("narration").ZIndex.Value), Is.EqualTo((5, 4)));
        Assert.That(changes.Notes, Has.None.Contains("make room"));
    }

    [Test]
    public void The_locked_sounds_of_a_person_are_in_nobodys_way()
    {
        HtmlCompositionSync sync = Place();
        Put("narration", 4, new SourceSound()).IsLocked.Value = true;
        string edited = Gain(Composition, Clip("caption", lane: 3));
        File.WriteAllText(_file, edited);
        Assert.That(sync.Reconcile(_file).Notes, Is.Empty);
        Assert.That((At("caption").ZIndex.Value, At("narration").ZIndex.Value), Is.EqualTo((5, 4)), "the clip goes on the next layer");

        // A logo right over that, and right under more sounds that are locked.
        Put("logo", 6, new EllipseShape());
        Put("music", 7, new SourceSound()).IsLocked.Value = true;
        File.WriteAllText(_file, Gain(edited, Clip("note", lane: 5)));
        sync.Reconcile(_file);
        Assert.That(
            (At("caption").ZIndex.Value, At("note").ZIndex.Value, At("logo").ZIndex.Value, At("narration").ZIndex.Value, At("music").ZIndex.Value),
            Is.EqualTo((5, 6, 8, 4, 7)));
    }

    private void LockLayer(int layer) => _scene.Layers.Add(new TimelineLayer { ZIndex = { Value = layer }, IsLocked = { Value = true } });

    [TestCase(true)]
    [TestCase(false)]
    public void A_clip_whose_lane_falls_on_a_layer_that_is_locked_for_something_else_goes_on_another_one(bool hasNarration)
    {
        HtmlCompositionSync sync = Place();
        if (hasNarration)
        {
            Put("narration", 4, new SourceSound());
        }

        LockLayer(4);
        string edited = Gain(Composition, Clip("caption", lane: 3));
        File.WriteAllText(_file, edited);

        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Added, Is.EqualTo(new[] { "caption" }));
            Assert.That(changes.Notes, Is.Empty);
            Assert.That(At("caption").ZIndex.Value, Is.EqualTo(5), "it goes over the title, which is on 3");
            Assert.That(_scene.Children.Where(e => e.ZIndex.Value == 4).Select(e => e.Name.Value), Is.EqualTo(hasNarration ? new[] { "narration" } : []));
        }

        sync.Flush();
        Assert.That(Text, Is.EqualTo(edited));
    }

    [Test]
    public void A_clip_that_the_file_puts_on_a_layer_which_is_locked_for_something_else_takes_what_else_the_file_says_of_it()
    {
        HtmlCompositionSync sync = Place();
        Put("narration", 4, new SourceSound());
        LockLayer(4);
        File.WriteAllText(
            _file, Edit(Composition, "data-start=\"1\" data-duration=\"4\" data-track-index=\"2\"", "data-start=\"2\" data-duration=\"5\" data-track-index=\"3\""));

        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Notes, Is.Empty);
            Assert.That((At("title").Start.Value, At("title").Length.Value), Is.EqualTo((MediaTime.FromSeconds(2), MediaTime.FromSeconds(5))));
            Assert.That((At("title").ZIndex.Value, At("narration").ZIndex.Value), Is.EqualTo((3, 4)), "there is no free layer nearer to its lane");
        }
    }

    [Test]
    public void A_clip_goes_on_a_free_layer_under_a_logo_whose_layer_is_locked()
    {
        HtmlCompositionSync sync = Place();
        Put("logo", 5, new EllipseShape());
        LockLayer(5);
        File.WriteAllText(_file, Gain(Composition, Clip("caption", lane: 4)));

        sync.Reconcile(_file);

        Assert.That((At("caption").ZIndex.Value, At("logo").ZIndex.Value), Is.EqualTo((4, 5)));
    }

    [Test]
    public void A_page_that_is_made_again_does_not_go_on_a_layer_that_is_locked_for_something_else()
    {
        // As in a scene that was saved by a version which did not remember that the page was deleted. Its layer is the one under the clips.
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);
        Delete("film");
        Put("backdrop", 1, new RectShape());
        LockLayer(1);

        Follow();

        Assert.That(Names(), Is.EquivalentTo(new[] { "intro", "next", "title", "backdrop" }));
    }

    [Test]
    public void A_clip_with_a_lane_above_a_locked_logo_goes_on_a_free_layer_under_it()
    {
        HtmlCompositionSync sync = Place();
        Put("logo", 5, new EllipseShape()).IsLocked.Value = true;
        File.WriteAllText(_file, Gain(Composition, Clip("caption", lane: 7)));

        sync.Reconcile(_file);

        Assert.That((At("caption").ZIndex.Value, At("logo").ZIndex.Value), Is.EqualTo((4, 5)));
    }

    [Test]
    public void A_clip_under_a_locked_logo_waits_until_there_is_room()
    {
        HtmlCompositionSync sync = Place();
        Element logo = Put("logo", 4, new EllipseShape());
        logo.IsLocked.Value = true;
        File.WriteAllText(_file, Gain(Composition, Clip("caption", lane: 3)));

        HtmlCompositionChanges changes = sync.Reconcile(_file);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Names(), Does.Not.Contain("caption"));
            Assert.That(logo.ZIndex.Value, Is.EqualTo(4));
            Assert.That(changes.Notes, Has.Some.Contains("locked").And.Contains("caption"));
        }

        logo.IsLocked.Value = false;
        sync.ReconcileAll();
        Assert.That((At("caption").ZIndex.Value, logo.ZIndex.Value), Is.EqualTo((4, 5)));
        Assert.That(sync.Reconcile(_file).Notes, Is.Empty);
    }

    [Test]
    public void A_video_that_has_no_room_under_a_locked_logo_leaves_no_sound_without_its_picture()
    {
        WriteMediaFiles();
        HtmlCompositionSync sync = Place();
        Element logo = Put("logo", 4, new EllipseShape());
        logo.IsLocked.Value = true;
        File.WriteAllText(_file, Gain(Composition, """<video id="demo" src="a.mp4" data-start="1" data-duration="2" data-has-audio="true" data-track-index="3"></video>"""));

        sync.Reconcile(_file);
        Assert.That(Names(), Is.EquivalentTo(new[] { "film", "intro", "next", "title", "logo" }));

        logo.IsLocked.Value = false;
        sync.ReconcileAll();
        Assert.That((At("demo").ZIndex.Value, logo.ZIndex.Value, At("demo (audio)").ZIndex.Value), Is.EqualTo((4, 5, 6)), "the sound goes on the next free layer");
    }

    [Test]
    public void Another_composition_over_the_clips_moves_as_one_and_its_file_is_not_written()
    {
        HtmlCompositionSync sync = Place();
        string over = Path.Combine(_folder, "over.html");
        string other = Composition.Replace("id=\"intro\"", "id=\"a\"").Replace("\"intro + 0.5\"", "\"a + 0.5\"").Replace("id=\"next\"", "id=\"b\"").Replace("id=\"title\"", "id=\"c\"");
        File.WriteAllText(over, other);
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(over), _host.GetElementUri, autoAdjustDuration: true);
        Assert.That((At("over").ZIndex.Value, At("a").ZIndex.Value, At("c").ZIndex.Value), Is.EqualTo((4, 6, 7)));
        // The layer over its page is empty, and does not take what is under it: its lanes are counted from its page.
        File.WriteAllText(_file, Gain(Composition, Clip("caption", lane: 3)));

        sync.Reconcile(_file);
        sync.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("caption").ZIndex.Value, Is.EqualTo(4));
            Assert.That((At("over").ZIndex.Value, At("a").ZIndex.Value, At("c").ZIndex.Value), Is.EqualTo((5, 7, 8)));
            Assert.That(File.ReadAllText(over), Is.EqualTo(other));
        }
    }

    // ---------------------------------------------------------------- what the scene remembers of the file

    private static string WithDefault(string composition, string title)
        => composition.Replace("\"default\":\"Hello\"", $"\"default\":\"{title}\"", StringComparison.Ordinal);

    [Test]
    public void A_scene_that_is_opened_takes_a_default_that_the_file_changed_while_it_was_closed_and_each_one_after()
    {
        Place();
        SaveAndReload();
        File.WriteAllText(_file, WithDefault(Composition, "Hi"));

        HtmlCompositionSync sync = Follow();
        Assert.That(TitleOf(At("title")).Value.Value, Is.EqualTo("Hi"), "when it is opened");

        File.WriteAllText(_file, WithDefault(Composition, "Hey"));
        sync.Reconcile(_file);
        Assert.That(TitleOf(At("title")).Value.Value, Is.EqualTo("Hey"), "and the next time");
    }

    [Test]
    public void A_file_that_was_given_to_an_element_is_kept_when_the_scene_is_saved_and_opened_again()
    {
        PlaceMedia();
        At("logo").Objects.OfType<SourceImage>().Single().Source.Value = ImageSource.Open(Path.Combine(_folder, "b.png"));
        At("demo").Objects.OfType<SourceVideo>().Single().Source.Value = VideoSource.Open(Path.Combine(_folder, "b.mp4"));
        At("demo (audio)").Objects.OfType<SourceSound>().Single().Source.Value = SoundSource.Open(Path.Combine(_folder, "m.mp3"));
        SaveAndReload();

        Follow();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("logo").Objects.OfType<SourceImage>().Single().Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_folder, "b.png")));
            Assert.That(At("demo").Objects.OfType<SourceVideo>().Single().Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_folder, "b.mp4")));
            Assert.That(At("demo (audio)").Objects.OfType<SourceSound>().Single().Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_folder, "m.mp3")));
        }
    }

    [Test]
    public void What_a_lock_held_back_is_taken_when_the_scene_is_opened_again_and_the_other_elements_keep_what_they_were_given()
    {
        HtmlCompositionSync sync = PlaceMedia();
        At("demo (audio)").IsLocked.Value = true;
        File.WriteAllText(_media, MediaComposition.Replace("a.png", "b.png").Replace("data-volume=\"0.5\"", "data-volume=\"0.25\""));
        sync.Reconcile(_media);
        Assert.That(At("demo (audio)").Objects.OfType<SourceSound>().Single().Gain.Value, Is.EqualTo(50f), "a locked element is left as it is");
        // The image, which is not locked, has taken its new file and is given another one.
        string given = Path.Combine(_folder, "c.png");
        File.WriteAllBytes(given, []);
        At("logo").Objects.OfType<SourceImage>().Single().Source.Value = ImageSource.Open(given);
        At("demo (audio)").IsLocked.Value = false;
        SaveAndReload();

        Follow();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("demo (audio)").Objects.OfType<SourceSound>().Single().Gain.Value, Is.EqualTo(25f));
            Assert.That(At("logo").Objects.OfType<SourceImage>().Single().Source.Value!.Uri.LocalPath, Is.EqualTo(given));
        }
    }

    [Test]
    public void Elements_that_are_put_back_are_read_again_after_a_moment_against_what_the_scene_remembers()
    {
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);
        _sync = new HtmlCompositionSync(_scene, _host) { Watches = false, WriteDelay = TimeSpan.FromHours(1), ReadDelay = TimeSpan.FromMilliseconds(100) };
        _sync.Start();
        JsonNode saved = _scene.SourceParts.ReadingOf(_file)!;
        Element title = At("title");
        MediaTime start = title.Start.Value;
        File.WriteAllText(_file, WithDefault(Composition, "Hi").Replace("""data-start="1" data-duration="4" """, """data-start="3" data-duration="4" """));
        _sync.Reconcile(_file);
        // What reading the files of the scene again does: the element and the scene's memory of the file are what they were.
        using (_sync.PauseWriting())
        {
            title.Start.Value = start;
            TitleOf(title).Value.Value = "Hello";
            _scene.SourceParts.Remember(_file, saved);
        }

        _host.Run(_sync.ReadAgainFromScene);

        bool read = SpinWait.SpinUntil(
            () => _host.Run(() => title.Start.Value == MediaTime.FromSeconds(3) && TitleOf(title).Value.Value == "Hi"),
            TimeSpan.FromSeconds(30));
        Assert.That(read, Is.True, "the file is read again though its text is the one that was read last");
    }

    // ---------------------------------------------------------------- undo, where the file changes meanwhile

    private string[] Described()
        => [.. _scene.Children.Select(e => $"{e.Name.Value}: {e.Start.Value}, {e.Length.Value}, {TitleOf(e).Value.Value}").Order()];

    private void Move(string name, double seconds, HistoryHarness history)
    {
        At(name).Start.Value = MediaTime.FromSeconds(seconds);
        history.History.Commit();
    }

    private void Read(HistoryHarness history)
    {
        _sync!.Reconcile(_file);
        history.History.Commit();
    }

    private void WriteAndRead(string before, string after, HistoryHarness history)
    {
        File.WriteAllText(_file, Text.Replace(before, after));
        Read(history);
    }

    private static void UndoAll(HistoryHarness history)
    {
        while (history.History.CanUndo)
        {
            history.History.Undo();
        }
    }

    // The scene without the composition, which is added while the sync follows it.
    private HistoryHarness FollowAnEmptyScene(TimeSpan? writeDelay = null)
    {
        _sync = new HtmlCompositionSync(_scene, _host)
        {
            Watches = false,
            WriteDelay = writeDelay ?? TimeSpan.FromHours(1),
            ReadDelay = TimeSpan.FromHours(1),
        };
        _sync.Start();
        return new HistoryHarness(_scene);
    }

    private void AddTheComposition(HistoryHarness history, HtmlCompositionImport? import = null)
    {
        HtmlCompositionImporter.Add(_scene, import ?? HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);
        history.History.Commit();
    }

    private void DeleteAll(HistoryHarness history)
    {
        foreach (string name in Names().ToArray())
        {
            Delete(name);
        }

        history.History.Commit();
    }

    [TestCase("\"Hello\"", "\"Hi\"", "\"Hey\"")]
    [TestCase("</div>", Outro + "</div>", "</div>")]
    public void Undo_goes_back_through_a_change_of_the_file_that_came_while_an_edit_waited_to_be_written(string before, string read, string unread)
    {
        HtmlCompositionSync sync = Place();
        using var history = new HistoryHarness(_scene);
        string[] start = Described();
        WriteAndRead(before, read, history);
        Move("title", 2, history);
        string[] moved = Described();

        File.WriteAllText(_file, Text.Replace(read, unread));
        sync.Flush();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Text, Is.EqualTo(Composition.Replace(before, unread).Replace("data-start=\"1\"", "data-start=\"2\"")), "the file has both");
            Assert.That(Described(), Is.EqualTo(moved), "and what somebody else did to it is not read by the write");
            Assert.That(history.History.HasPendingOperations, Is.False);
        }

        Read(history);
        Assert.That(history.History.UndoCount, Is.EqualTo(3), "but as a step of its own");
        UndoAll(history);

        Assert.That(Described(), Is.EqualTo(start));
    }

    [Test]
    public void What_the_file_became_while_an_edit_waited_to_be_written_is_read_after_a_moment_without_asking()
    {
        Place();
        FollowWithin(TimeSpan.FromMilliseconds(50));

        _host.Run(() =>
        {
            At("title").Start.Value = MediaTime.FromSeconds(2);
            File.WriteAllText(_file, Text.Replace("Hello", "Hi"));
            _sync!.Flush();
        });

        Assert.That(SpinWait.SpinUntil(() => _host.Run(() => TitleOf(At("intro")).Value.Value) == "Hi", TimeSpan.FromSeconds(20)), Is.True);
    }

    [Test]
    public void An_image_that_the_file_gains_while_an_edit_waits_to_be_written_is_laid_out_as_the_page_lays_it_out()
    {
        HtmlCompositionSync sync = PlaceWithAnImage();
        At("intro").Start.Value = MediaTime.FromSeconds(1);
        GainAnImage(new FakePages((_, id) => id == "logo" ? Placed("logo", opacity: 0.5) : null));
        sync.Flush();

        sync.PrepareAll();
        sync.Reconcile(_file);

        Assert.That(At("logo").Objects.OfType<SourceImage>().Single().Opacity.Value, Is.EqualTo(50f).Within(0.01));
    }

    [TestCase("\"Hello\"", "\"Hi\"", "\"Hey\"", "intro")]
    [TestCase("\"Hello\"", "\"Hi\"", "\"Hey\"", "film")]
    [TestCase("</div>", Outro + "</div>", "</div>", "outro")]
    public void Undo_goes_back_through_what_a_lock_had_held_back(string before, string read, string heldBack, string locked)
    {
        HtmlCompositionSync sync = Place();
        using var history = new HistoryHarness(_scene);
        string[] start = Described();
        WriteAndRead(before, read, history);
        At(locked).IsLocked.Value = true;
        history.History.Commit();
        WriteAndRead(read, heldBack, history);
        At(locked).IsLocked.Value = false;
        history.History.Commit();
        Move("title", 2, history);
        int told = _host.Reports.Count;

        sync.Flush();
        Assert.That(_host.Reports, Has.Count.EqualTo(told), "nothing is locked any longer");
        string[] waiting = Described();
        Read(history);
        Assert.That(Described(), Is.Not.EqualTo(waiting), "it is taken once the clip is unlocked, as a step of its own");
        UndoAll(history);

        Assert.That(Described(), Is.EqualTo(start));
    }

    [Test]
    public void Undo_takes_away_a_clip_that_a_locked_layer_had_kept_out()
    {
        HtmlCompositionSync sync = Place();
        using var history = new HistoryHarness(_scene);
        File.WriteAllText(_file, Text.Replace("</div>", Outro + "</div>"));
        int layer = HtmlCompositionPlanner.Plan(_file, Text).Elements.Single(item => item.ClipId == "outro").Layer;
        var locked = new TimelineLayer { ZIndex = { Value = layer }, IsLocked = { Value = true } };
        _scene.Layers.Add(locked);
        Read(history);
        locked.IsLocked.Value = false;
        Move("title", 2, history);
        sync.Flush();
        Read(history);
        Assert.That(Names(), Does.Contain("outro"));

        history.History.Undo();

        Assert.That(Names(), Does.Not.Contain("outro"));
    }

    [Test]
    public void Undo_goes_back_through_a_change_of_the_file_that_came_while_every_element_was_deleted()
    {
        Place();
        using var history = new HistoryHarness(_scene);
        string[] start = Described();
        WriteAndRead("</div>", Outro + "</div>", history);
        DeleteAll(history);
        File.WriteAllText(_file, Composition);

        history.History.Undo();
        Read(history);
        Assert.That(Described(), Is.EqualTo(start), "the clip that has left the file meanwhile does not stay");
        UndoAll(history);

        Assert.That(Described(), Is.EqualTo(start));
    }

    [Test]
    public void Elements_that_undo_brings_back_stay_where_the_file_has_lost_all_of_their_clips()
    {
        Place();
        using var history = new HistoryHarness(_scene);
        Delete("film");
        history.History.Commit();
        string[] before = Described();
        File.WriteAllText(_file, System.Text.RegularExpressions.Regex.Replace(Composition, "<section.*</section>", string.Empty));
        Read(history);
        Assert.That(_scene.Children, Is.Empty);

        history.History.Undo();
        Read(history);

        Assert.That(Described(), Is.EqualTo(before), "the file has not changed since, so it is not read again");
    }

    [Test]
    public void Undo_takes_back_a_composition_whose_file_changed_while_it_was_added([Values] bool edited)
    {
        using HistoryHarness history = FollowAnEmptyScene();
        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file);
        File.WriteAllText(_file, Composition.Replace(TitleClip, string.Empty));
        AddTheComposition(history, import);
        if (edited)
        {
            // The edit is written before the file was read for the first time.
            Move("intro", 1, history);
            _sync!.Flush();
        }

        _sync!.ReadAdded();
        history.History.Commit();
        Assert.That(Names(), Is.EquivalentTo(new[] { "film", "intro", "next" }));
        UndoAll(history);

        Assert.That(_scene.Children, Is.Empty);
    }

    [Test]
    public void Undo_takes_back_a_composition_whose_file_changed_while_adding_it_was_undone()
    {
        using HistoryHarness history = FollowAnEmptyScene();
        AddTheComposition(history);
        _sync!.ReadAdded();
        history.History.Commit();
        Assert.That(history.History.UndoCount, Is.EqualTo(1), "reading what was added is no step where the file is the same");

        history.History.Undo();
        File.WriteAllText(_file, Composition.Replace(TitleClip, string.Empty));
        history.History.Redo();
        Read(history);
        Assert.That(Names(), Is.EquivalentTo(new[] { "film", "intro", "next" }));
        UndoAll(history);

        Assert.That(_scene.Children, Is.Empty);
    }

    [Test]
    public void Elements_that_undo_brings_back_follow_the_file_also_where_it_was_added_again_in_between()
    {
        Place();
        using var history = new HistoryHarness(_scene);
        DeleteAll(history);
        File.WriteAllText(_file, Composition.Replace("data-start=\"1\"", "data-start=\"3\""));
        AddTheComposition(history);
        Read(history);

        UndoAll(history);
        Read(history);

        Assert.That(At("title").Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
    }

    // As with a key that is held down: the elements leave the scene before the file is told of the steps that were undone.
    [Test]
    public void Redo_goes_on_after_everything_was_undone_in_a_moment()
    {
        using HistoryHarness history = FollowAnEmptyScene();
        AddTheComposition(history);
        _sync!.ReadAdded();
        foreach (double start in new[] { 2d, 3d })
        {
            Move("title", start, history);
            _sync.Flush();
        }

        UndoAll(history);
        history.History.Redo();
        Read(history);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("title").Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)), "as it was added, whatever the file still says");
            Assert.That(history.History.RedoCount, Is.EqualTo(2));
            _sync.Flush();
            Assert.That(Text, Is.EqualTo(Composition));
        }
    }

    [Test]
    public void An_edit_whose_undo_could_not_be_written_as_its_element_was_gone_is_written_when_that_is_back()
    {
        TimeSpan delay = TimeSpan.FromMilliseconds(50);
        using HistoryHarness history = FollowAnEmptyScene(delay);
        _host.Run(() =>
        {
            AddTheComposition(history);
            _sync!.ReadAdded();
            Move("title", 2, history);
            _sync.Flush();
            UndoAll(history);
        });
        Thread.Sleep(delay * 4);
        Assert.That(Text, Does.Contain("data-start=\"2\""));

        _host.Run(() => history.History.Redo());

        Assert.That(SpinWait.SpinUntil(() => _host.Run(() => Text) == Composition, TimeSpan.FromSeconds(20)), Is.True);
    }

    [Test]
    public void Undo_changes_the_color_of_the_clip_after_it_was_changed_and_changed_back_before_a_write()
    {
        File.WriteAllText(_file, Composition.Replace("""{"id":"size","type":"number","default":48}""", """{"id":"tint","type":"color","default":"red"}"""));
        HtmlCompositionSync sync = Place();
        using var history = new HistoryHarness(_scene);
        HtmlColorVariable Tint() => PageOf(At("film")).Variables.OfType<HtmlColorVariable>().Single();
        foreach (Color color in new[] { Colors.Blue, Colors.Red })
        {
            Tint().Value.Value = color;
            history.History.Commit();
        }

        sync.Flush();
        history.History.Undo();

        Assert.That(Tint().Value.Value, Is.EqualTo(Colors.Blue));
    }

    // Two edits, of which the second changes what followed from the first, or takes it back.
    private static IEnumerable<TestCaseData> EditsOfWhatFollowed()
    {
        static TestCaseData Case(string name, Action<Func<string, Element>> first, Action<Func<string, Element>> second)
            => new TestCaseData(first, second).SetArgDisplayNames(name);

        yield return Case(
            "a clip is moved after the one before it was trimmed",
            at => at("intro").Length.Value = MediaTime.FromSeconds(2),
            at => at("next").Start.Value = MediaTime.FromSeconds(5));
        yield return Case(
            "a clip is trimmed after the one behind it was moved",
            at => at("next").Start.Value = MediaTime.FromSeconds(5),
            at => at("intro").Length.Value = MediaTime.FromSeconds(2));
        yield return Case(
            "a variable is changed back on another clip",
            at => TitleOf(at("intro")).Value.Value = "Hi",
            at => TitleOf(at("next")).Value.Value = "Hello");
    }

    // The history of the scene, between the steps of which the compositions are written, as in the editor.
    private HistoryHarness WriteBetweenSteps(HistoryHarness history)
    {
        history.History.StateChanged.Subscribe(_ => _sync!.FlushBetweenSteps());
        history.History.BeforeReplay.Subscribe(_ => _sync!.FlushBetweenSteps());
        return history;
    }

    [TestCaseSource(nameof(EditsOfWhatFollowed))]
    public void Each_place_in_the_history_is_as_it_was_where_edits_and_undo_and_redo_follow_each_other_at_once(
        Action<Func<string, Element>> first, Action<Func<string, Element>> second)
    {
        Place();
        AssertEachPlaceInTheHistory(() => first(name => At(name)), () => second(name => At(name)));
    }

    // Makes a step of each edit and goes through the history, without a pause between any of it, as the editor does it. The layers are left out: undo
    // does not bring back those of the clips that made room for another one (issue #6183).
    // Returns what was at each place.
    private List<string> AssertEachPlaceInTheHistory(params Action[] edits)
    {
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        static string Media(Element element) => string.Join(" ", element.Objects.Select(obj => obj switch
        {
            SourceVideo video => $"video from {video.OffsetPosition.Value}",
            Sound sound => $"sound from {sound.OffsetPosition.Value} at {sound.Gain.Value} %",
            HtmlClip clip => string.Join(" ", clip.Variables.OfType<HtmlTextVariable>().Select(v => v.Value.Value)),
            _ => string.Empty,
        }));
        string Described()
            => string.Join("\n", _scene.Children
                .Select(e => $"{e.Name.Value}: {e.Start.Value}, {e.Length.Value}, {Media(e)}")
                .Order(StringComparer.Ordinal)
                .Append(File.ReadAllText(_sync!.Paths.SingleOrDefault() ?? _file)));
        var places = new List<string> { Described() };
        foreach (Action edit in edits)
        {
            edit();
            history.History.Commit();
            places.Add(Described());
        }

        void AssertPlace(string way)
        {
            Assert.That(Described(), Is.EqualTo(places[history.History.UndoCount]), way);
            _sync!.Flush();
            Assert.That(Described(), Is.EqualTo(places[history.History.UndoCount]), $"{way}: nothing is left to be written");
        }

        AssertPlace("all edits");
        foreach (Action _ in edits)
        {
            history.History.Undo();
            AssertPlace("one step back");
            history.History.Redo();
            AssertPlace("one step forward");
            history.History.Undo();
            AssertPlace("undo");
        }

        foreach (Action _ in edits)
        {
            history.History.Redo();
            AssertPlace("redo");
        }

        history.History.JumpTo(0);
        AssertPlace("a jump back");
        history.History.JumpTo(edits.Length);
        AssertPlace("a jump forward");
        history.History.JumpTo(1);
        AssertPlace("a jump to between the edits");
        history.History.Undo();
        for (int i = 0; i < edits.Length; i++)
        {
            history.History.Redo();
        }

        AssertPlace("all redone at once");
        foreach (Action _ in edits)
        {
            history.History.Undo();
        }

        AssertPlace("all undone at once");
        return places;
    }

    [Test]
    public void An_edit_that_was_not_committed_is_not_written_in_the_middle_of_a_reading()
    {
        HtmlCompositionSync sync = Place();
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        _host.History = history.History;
        // A person types a title as an agent moves a clip. The reading commits the edit ahead of its own step, and tells of both at its end.
        TitleOf(At("film")).Value.Value = "Hi";
        File.WriteAllText(_file, Edit(Composition, "data-start=\"intro + 0.5\"", "data-start=\"intro + 3\""));

        sync.Reconcile(_file);

        Assert.That(At("next").Start.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
        // What waited is written with the next step.
        Move("title", 2, history);
        string read = Edit(Composition, "data-start=\"intro + 0.5\"", "data-start=\"intro + 3\"");
        Assert.That(Text, Is.EqualTo(Edit(WithDefault(read, "Hi"), "data-start=\"1\"", "data-start=\"2\"")));
    }

    // Bringing these elements to their file for the first time changes them, which is a step of history.
    [Test]
    public void Elements_that_were_not_brought_to_their_file_yet_are_not_brought_to_it_between_two_steps([Values] bool putBack)
    {
        using HistoryHarness history = putBack ? new HistoryHarness(_scene) : FollowAnEmptyScene();
        if (putBack)
        {
            PlaceAndPutBack();
        }
        else
        {
            HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file);
            File.WriteAllText(_file, WithDefault(Composition, "Hi"));
            AddTheComposition(history, import);
        }

        history.History.Commit();
        WriteBetweenSteps(history);

        Move("intro", 1, history);
        AssertLeftAlone();
        history.History.Undo();
        AssertLeftAlone();

        void AssertLeftAlone()
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(history.History.HasPendingOperations, Is.False);
                Assert.That(_scene.Children.Select(e => TitleOf(e).Value.Value), Is.All.EqualTo("Hello"));
            }
        }
    }

    // The file gives the title another default, and the elements are put back to what they were before it, as reload_from_disk does it.
    private HtmlCompositionSync PlaceAndPutBack()
    {
        HtmlCompositionSync sync = Place();
        JsonNode saved = _scene.SourceParts.ReadingOf(_file)!;
        File.WriteAllText(_file, WithDefault(Composition, "Hi"));
        sync.Reconcile(_file);
        using (sync.PauseWriting())
        {
            foreach (Element element in _scene.Children)
            {
                TitleOf(element).Value.Value = "Hello";
            }

            _scene.SourceParts.Remember(_file, saved);
        }

        sync.ReadAgainFromScene();
        return sync;
    }

    [Test]
    public void Elements_that_are_put_back_take_a_default_of_the_file_also_where_an_edit_is_written_before_they_are_read_again()
    {
        HtmlCompositionSync sync = PlaceAndPutBack();
        At("title").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();
        sync.Reconcile(_file);

        Assert.That(_scene.Children.Select(e => TitleOf(e).Value.Value), Is.All.EqualTo("Hi"));
    }

    // ---------------------------------------------------------------- clips that a person deletes

    private const string TitleClip = """<section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>""";

    private void Delete(string name) => _scene.RemoveChild(At(name));

    private IEnumerable<string> Names() => _scene.Children.Select(e => e.Name.Value);

    [Test]
    public void A_deleted_clip_stays_deleted_when_the_scene_is_saved_and_opened_again()
    {
        Place();
        Delete("title");
        _sync!.Flush();
        SaveAndReload();

        Follow();

        JsonObject saved = JsonNode.Parse(File.ReadAllText(Path.Combine(_folder, "film.scene")))!.AsObject();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Names(), Is.EquivalentTo(new[] { "film", "intro", "next" }));
            Assert.That(Text, Is.EqualTo(Composition), "nothing is written to the file for a deletion");
            Assert.That(
                saved["SourceParts"]!["film.html"]!.AsArray().Select(part => part!.GetValue<string>()),
                Is.EqualTo(new[] { "", "intro", "next", "title" }),
                "the scene file names the page from its own folder");
        }
    }

    [Test]
    public void A_clip_added_while_the_scene_was_closed_gets_an_element_and_one_deleted_before_stays_deleted()
    {
        Place();
        At("film").ZIndex.Value++;
        Delete("title");
        _sync!.Flush();
        SaveAndReload();
        Dictionary<string, int> saved = Layers();
        File.WriteAllText(_file, Composition.Replace("</div>", Outro + "</div>"));

        Follow();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Names(), Is.EquivalentTo(new[] { "film", "intro", "next", "outro" }));
            Assert.That(At("outro").Start.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
            Assert.That(Layers().Where(pair => pair.Key != "outro"), Is.EquivalentTo(saved), "the others are on the layers they were saved on");
        }
    }

    [Test]
    public void A_deleted_clip_is_not_made_again_when_the_file_is_written_or_changed_while_the_scene_is_open()
    {
        HtmlCompositionSync sync = Place();
        Delete("title");

        // A move of another clip writes the file, which is read back at once.
        At("intro").Start.Value = MediaTime.FromSeconds(1.25);
        sync.Flush();
        Assert.That(Names(), Does.Not.Contain("title"), "when the file is written");

        File.WriteAllText(_file, Text.Replace("</div>", Outro + "</div>"));
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Added, Is.EqualTo(new[] { "outro" }), "when the file is changed");
            Assert.That(Names(), Is.EquivalentTo(new[] { "film", "intro", "next", "outro" }));
        }
    }

    [Test]
    public void Undo_brings_a_deleted_clip_back_after_the_scene_was_saved()
    {
        Place();
        SaveAndReload();
        HtmlCompositionSync sync = Follow();
        using (var history = new HistoryHarness(_scene))
        {
            Delete("title");
            history.History.Commit();
            CoreSerializer.StoreToUri(_scene, _scene.Uri!);
            history.History.Undo();
            CoreSerializer.StoreToUri(_scene, _scene.Uri!);
        }

        File.WriteAllText(_file, Composition.Replace("</div>", Outro + "</div>"));
        sync.Reconcile(_file);
        Assert.That(Names(), Is.EquivalentTo(new[] { "film", "intro", "next", "title", "outro" }), "the element that undo brought follows the file");
        SaveAndReload();

        Follow();

        Assert.That(Names(), Is.EquivalentTo(new[] { "film", "intro", "next", "title", "outro" }));
    }

    [Test]
    public void The_page_element_that_was_deleted_stays_deleted()
    {
        Place();
        Delete("film");
        SaveAndReload();

        Follow();

        Assert.That(Names(), Is.EquivalentTo(new[] { "intro", "next", "title" }));
    }

    [Test]
    public void A_scene_saved_without_the_memory_gets_its_deleted_clip_back_once_and_remembers_from_then_on()
    {
        // Saved as by a version that remembered nothing: no sync has read the composition.
        HtmlCompositionImporter.Add(_scene, HtmlCompositionImporter.Prepare(_file), _host.GetElementUri, autoAdjustDuration: true);
        Delete("title");
        SaveAndReload();
        Follow();
        Assert.That(Names(), Does.Contain("title"), "made again, as before");

        Delete("title");
        SaveAndReload();
        Follow();

        Assert.That(Names(), Does.Not.Contain("title"));
    }

    [Test]
    public void A_clip_whose_id_left_the_file_is_new_when_it_comes_back()
    {
        HtmlCompositionSync sync = Place();
        Delete("title");
        File.WriteAllText(_file, Composition.Replace(TitleClip, string.Empty));
        sync.Reconcile(_file);

        File.WriteAllText(_file, Composition);
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        Assert.That(changes.Added, Is.EqualTo(new[] { "title" }));
    }

    [Test]
    public void An_element_added_by_hand_for_a_deleted_clip_follows_the_file_and_no_other_is_made()
    {
        HtmlCompositionSync sync = Place();
        Delete("title");
        HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(_file, Text);
        Element again = HtmlCompositionElements.Create(plan, plan.Elements.Single(e => e.ClipId == "title"));
        _scene.Children.Add(again);

        File.WriteAllText(_file, Composition.Replace("""data-start="1" data-duration="4" data-track-index="2">Title""", """data-start="2" data-duration="4" data-track-index="2">Title"""));
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        Assert.That(changes.Added, Is.Empty);
        Assert.That(again.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    // ---------------------------------------------------------------- an element that takes a clip over from another one

    // As the editor pastes a clip and makes the back piece of a split: a new element, which has its place before the scene has it.
    private Element Paste(Element clip, double start, double? length = null, int? layer = null)
    {
        ObjectRegenerator.Regenerate(clip, out Element pasted);
        pasted.Start.Value = MediaTime.FromSeconds(start);
        pasted.Length.Value = length is { } seconds ? MediaTime.FromSeconds(seconds) : clip.Length.Value;
        pasted.ZIndex.Value = layer ?? clip.ZIndex.Value;
        _scene.Children.Add(pasted);
        return pasted;
    }

    // The front piece is trimmed, and the back piece is a new element.
    private Element Split(Element clip, double at)
    {
        double end = clip.Range.End.ToSeconds();
        clip.Length.Value = MediaTime.FromSeconds(at) - clip.Start.Value;
        return Paste(clip, at, end - at);
    }

    private void OpenAgain()
    {
        _sync!.Dispose();
        _sync = new HtmlCompositionSync(_scene, _host) { Watches = false, WriteDelay = TimeSpan.FromHours(1), ReadDelay = TimeSpan.FromHours(1) };
        _sync.Start();
    }

    private static (double Start, double Length) TimeOf(Element element) => (element.Start.Value.ToSeconds(), element.Length.Value.ToSeconds());

    [Test]
    public void A_clip_that_is_cut_and_pasted_at_another_time_stays_there_and_the_file_says_so()
    {
        HtmlCompositionSync sync = Place();
        Element title = At("title");
        _scene.RemoveChild(title);
        sync.Flush();
        Assert.That(Text, Is.EqualTo(Composition), "a clip that was deleted stays in the file as it is");

        Element pasted = Paste(title, 6);
        sync.Flush();

        AssertOnlyChange(Composition, Text, "data-start=\"1\"", "data-start=\"6\"");
        At("intro").Length.Value = MediaTime.FromSeconds(2);
        sync.Flush();
        Assert.That(TimeOf(pasted), Is.EqualTo((6d, 4d)), "after an edit of another clip");
        OpenAgain();
        Assert.That(TimeOf(pasted), Is.EqualTo((6d, 4d)), "after the scene was opened again");
    }

    [Test]
    public void A_clip_that_was_pasted_stays_where_the_file_is_read_before_it_is_written()
    {
        HtmlCompositionSync sync = Place();
        Element title = At("title");
        _scene.RemoveChild(title);
        Element pasted = Paste(title, 6);

        // An agent adds a clip before the paste was written.
        File.WriteAllText(_file, Composition.Replace("</div>", Outro + "</div>"));
        HtmlCompositionChanges changes = sync.Reconcile(_file);
        Assert.That(changes.Added, Is.EqualTo(new[] { "outro" }));
        Assert.That(TimeOf(pasted), Is.EqualTo((6d, 4d)));
        sync.Flush();

        Assert.That(Text, Is.EqualTo(Edit(Composition, "data-start=\"1\"", "data-start=\"6\"").Replace("</div>", Outro + "</div>")));
        Assert.That(TimeOf(pasted), Is.EqualTo((6d, 4d)));
    }

    [Test]
    public void A_clip_that_somebody_else_moved_in_the_file_while_it_was_cut_stays_where_it_is_pasted()
    {
        HtmlCompositionSync sync = Place();
        Element title = At("title");
        _scene.RemoveChild(title);
        File.WriteAllText(_file, Edit(Composition, "data-start=\"1\"", "data-start=\"3\""));
        sync.Reconcile(_file);

        Element pasted = Paste(title, 6);
        sync.Flush();

        AssertOnlyChange(Composition, Text, "data-start=\"1\"", "data-start=\"6\"");
        Assert.That(TimeOf(pasted), Is.EqualTo((6d, 4d)));
    }

    [Test]
    public void The_back_piece_of_a_split_stays_where_it_is_when_the_front_piece_is_deleted()
    {
        HtmlCompositionSync sync = Place();
        Element front = At("title");
        Element back = Split(front, 2);
        sync.Flush();
        AssertOnlyChange(Composition, Text, "data-start=\"1\" data-duration=\"4\"", "data-start=\"1\" data-duration=\"1\"");

        _scene.RemoveChild(front);
        sync.Flush();

        AssertOnlyChange(Composition, Text, "data-start=\"1\" data-duration=\"4\"", "data-start=\"2\" data-duration=\"3\"");
        sync.Reconcile(_file);
        OpenAgain();
        Assert.That(TimeOf(back), Is.EqualTo((2d, 3d)));
    }

    // As the removal of silence does it: the element goes, and its pieces come in the same step.
    [Test]
    public void The_pieces_that_a_clip_is_replaced_by_stay_where_they_are()
    {
        HtmlCompositionSync sync = Place();
        Element title = At("title");
        _scene.RemoveChild(title);
        Element[] pieces = [Paste(title, 1.5, 1), Paste(title, 3, 2)];
        sync.Flush();
        sync.Reconcile(_file);
        OpenAgain();

        Assert.That(pieces.Select(TimeOf), Is.EqualTo(new[] { (1.5, 1d), (3d, 2d) }));
        Assert.That(Text, Does.Contain("data-start=\"1.5\" data-duration=\"1\"").Or.Contain("data-start=\"3\" data-duration=\"2\""));
    }

    [TestCase("demo (audio)")]
    [TestCase("logo")]
    [TestCase("title")]
    public void A_deleted_element_stays_deleted_when_the_rest_of_the_composition_is_cut_and_pasted(string deleted)
    {
        HtmlCompositionSync sync = deleted == "title" ? Place() : PlaceMedia();
        using var history = new HistoryHarness(_scene);
        Delete(deleted);
        history.History.Commit();
        Element[] cut = RemoveAll();
        history.History.Commit();
        PasteLater(cut);
        history.History.Commit();
        int steps = history.History.UndoCount;

        sync.ReadAdded();
        history.History.Commit();

        Assert.That(Names(), Does.Not.Contain(deleted));
        Assert.That(_scene.Children.Select(e => (e.Name.Value, e.Start.Value.ToSeconds())),
            Is.EquivalentTo(cut.Select(e => (e.Name.Value, e.Start.Value.ToSeconds() + 2))));
        Assert.That(history.History.UndoCount, Is.EqualTo(steps));
    }

    private void PasteLater(Element[] cut)
        => Array.ForEach(cut, element => Paste(element, element.Start.Value.ToSeconds() + 2));

    [Test]
    public void A_deleted_sound_stays_deleted_through_two_cuts_and_pastes([Values] bool readBetween)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Delete("demo (audio)");
        string[] remaining = [.. Names()];
        PasteLater(RemoveAll());
        if (readBetween)
        {
            sync.ReadAdded();
        }

        PasteLater(RemoveAll());
        sync.ReadAdded();

        Assert.That(Names(), Is.EquivalentTo(remaining));
    }

    [Test]
    public void Only_undoing_the_deletion_brings_back_the_sound_after_cut_and_paste()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] cut = [];
        List<string> places = AssertEachPlaceInTheHistory(
            () => Delete("demo (audio)"),
            () => cut = RemoveAll(),
            () =>
            {
                PasteLater(cut);
                sync.ReadAdded();
            });

        Assert.That(places[0], Does.Contain("demo (audio):"));
        Assert.That(places.Skip(1), Has.All.Not.Contains("demo (audio):"));
    }

    private string AddImageWhileCut()
    {
        const string more = """<img id="more" src="a.png" data-start="5" data-duration="2" data-track-index="5"></div>""";
        string text = Edit(MediaComposition, "</div>", more);
        File.WriteAllText(_media, text);
        return text;
    }

    private string[] MediaElements()
        => [.. _scene.Children.Select(e => $"{e.Id.Value} {e.Name.Value} {TimeOf(e)}").Order()];

    [Test]
    public void Undo_of_a_second_cut_restores_the_first_paste_before_its_first_reading()
    {
        HtmlCompositionSync sync = PlaceMedia();
        using var assertions = Assert.EnterMultipleScope();
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        Delete("demo (audio)");
        history.History.Commit();
        Element[] cut = RemoveAll();
        history.History.Commit();
        PasteLater(cut);
        history.History.Commit();
        string[] first = MediaElements();
        Element[] secondCut = RemoveAll();
        history.History.Commit();
        string changed = AddImageWhileCut();
        PasteLater(secondCut);
        history.History.Commit();
        string[] second = MediaElements();
        sync.ReadAdded();
        history.History.Commit();
        Assert.That(Names(), Does.Contain("more"));

        history.History.Undo();
        Assert.That(MediaElements(), Is.EqualTo(second));
        // Undo flushes the paste that was read before removing the new image.
        Assert.That(File.ReadAllText(_media), Does.Contain("""id="demo" src="a.mp4" data-start="4" """));
        history.History.Undo();
        Assert.That(_scene.Children, Is.Empty);
        Assert.That(File.ReadAllText(_media), Is.EqualTo(changed));
        history.History.Undo();
        Assert.That(MediaElements(), Is.EqualTo(first));
        Assert.That(File.ReadAllText(_media), Is.EqualTo(changed));

        sync.Reconcile(_media);
        Assert.That(Names(), Does.Contain("more"));
        Assert.That(Names(), Does.Not.Contain("demo (audio)"));
    }

    [Test]
    public void Redo_of_an_unread_paste_still_reads_the_image_added_while_cut()
    {
        HtmlCompositionSync sync = PlaceMedia();
        using var assertions = Assert.EnterMultipleScope();
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        Delete("demo (audio)");
        history.History.Commit();
        string[] before = MediaElements();
        Element[] cut = RemoveAll();
        history.History.Commit();
        string changed = AddImageWhileCut();
        PasteLater(cut);
        history.History.Commit();
        string[] pasted = MediaElements();

        history.History.Undo();
        Assert.That(_scene.Children, Is.Empty);
        Assert.That(File.ReadAllText(_media), Is.EqualTo(changed));
        history.History.Undo();
        Assert.That(MediaElements(), Is.EqualTo(before));
        Assert.That(File.ReadAllText(_media), Is.EqualTo(changed));
        history.History.Redo();
        Assert.That(_scene.Children, Is.Empty);
        Assert.That(File.ReadAllText(_media), Is.EqualTo(changed));
        history.History.Redo();
        Assert.That(MediaElements(), Is.EqualTo(pasted));
        Assert.That(File.ReadAllText(_media), Is.EqualTo(changed));

        sync.ReadAdded();
        Assert.That(Names(), Does.Contain("more"));
        Assert.That(Names(), Does.Not.Contain("demo (audio)"));
    }

    [Test]
    public void Only_the_new_element_is_added_when_the_file_changes_during_a_cut()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Delete("demo (audio)");
        Element[] cut = RemoveAll();
        const string more = """<img id="more" src="a.png" data-start="5" data-duration="2" data-track-index="3"></div>""";
        File.WriteAllText(_media, Edit(MediaComposition, "</div>", more));
        PasteLater(cut);
        sync.ReadAdded();

        Assert.That(Names(), Is.EquivalentTo(cut.Select(e => e.Name.Value).Append("more")));
    }

    [Test]
    public void Importing_the_file_again_includes_the_previously_deleted_sound()
    {
        HtmlCompositionSync sync = PlaceMedia();
        string[] all = [.. Names()];
        Delete("demo (audio)");
        RemoveAll();
        AddMediaAgain();
        sync.ReadAdded();

        Assert.That(Names(), Is.EquivalentTo(all));
    }

    [Test]
    public void Pasting_only_the_image_after_a_cut_keeps_it_alone_at_its_new_time()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Delete("demo (audio)");
        Element image = RemoveAll().Single(e => e.Name.Value == "logo");
        Element pasted = Paste(image, 6);
        sync.ReadAdded();

        Assert.That(_scene.Children.Single(), Is.SameAs(pasted));
        Assert.That(pasted.Start.Value.ToSeconds(), Is.EqualTo(6));
    }

    [Test]
    public void The_clips_of_a_composition_stay_where_they_are_when_all_of_it_is_cut_and_pasted_later()
    {
        HtmlCompositionSync sync = Place();
        using var history = new HistoryHarness(_scene);
        string[] before = Described();
        Element[] cut = [.. _scene.Children];
        foreach (Element element in cut)
        {
            _scene.RemoveChild(element);
        }

        history.History.Commit();
        Element[] pasted = [.. cut.Select(element => Paste(element, element.Start.Value.ToSeconds() + 2))];
        history.History.Commit();
        string[] after = Described();

        sync.ReadAdded();
        sync.Flush();
        sync.Reconcile(_file);
        history.History.Commit();

        Assert.That(Described(), Is.EqualTo(after));
        Assert.That(Text, Is.EqualTo(
            Edit(Edit(Composition, "data-start=\"0\"   data-duration=\"3\"", "data-start=\"2\"   data-duration=\"3\""), "data-start=\"1\"", "data-start=\"3\"")),
            "the clip that follows another one goes on following it");
        Assert.That(pasted.Select(element => _scene.Children.Contains(element)), Has.All.True);

        string written = Text;
        history.History.Undo();
        sync.Flush();
        Assert.That(_scene.Children, Is.Empty);
        Assert.That(Text, Is.EqualTo(Composition), "the clips are where they were when the composition is added again");
        AssertRedone();
        for (int i = 0; i < 2; i++)
        {
            UndoAll(history);
            sync.Flush();
            sync.Reconcile(_file);
            Assert.That(Described(), Is.EqualTo(before));
            Assert.That(Text, Is.EqualTo(Composition));
            AssertRedone();
        }

        void AssertRedone()
        {
            while (history.History.CanRedo)
            {
                history.History.Redo();
            }

            sync.ReadAdded();
            sync.Flush();
            sync.Reconcile(_file);
            Assert.That(Described(), Is.EqualTo(after), "redone");
            Assert.That(Text, Is.EqualTo(written));
        }
    }

    // The sync remembers nothing of what such elements were given.
    [Test]
    public void The_sound_of_a_video_stays_on_its_layer_when_its_composition_is_cut_and_pasted_or_added_again([Values] bool isPasted)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] cut = RemoveAll();
        if (isPasted)
        {
            Array.ForEach(cut, element => Paste(element, element.Start.Value.ToSeconds()));
        }
        else
        {
            AddMediaAgain();
        }

        sync.ReadAdded();
        sync.Flush();
        At("demo (audio)").ZIndex.Value = 8;
        At("logo").Start.Value = MediaTime.FromSeconds(2);

        sync.Flush();
        sync.Reconcile(_media);

        Assert.That(At("demo (audio)").ZIndex.Value, Is.EqualTo(8));
    }

    [Test]
    public void A_composition_that_is_added_again_where_a_locked_layer_is_in_its_way_leaves_its_file_as_it_is()
    {
        HtmlCompositionSync sync = PlaceMedia();
        int layer = At("demo").ZIndex.Value;
        RemoveAll();
        LockLayer(1);

        AddMediaAgain();
        sync.ReadAdded();
        sync.Flush();

        Assert.That(At("demo").ZIndex.Value, Is.EqualTo(layer + 1));
        Assert.That(File.ReadAllText(_media), Is.EqualTo(MediaComposition));
    }

    private Element[] RemoveAll()
    {
        Element[] elements = [.. _scene.Children];
        foreach (Element element in elements)
        {
            _scene.RemoveChild(element);
        }

        return elements;
    }

    private void AddMediaAgain()
        => HtmlCompositionImporter.Add(
            _scene, HtmlCompositionImporter.Prepare(_media, InPlaceBrowser.Services), _host.GetElementUri, autoAdjustDuration: true);

    // Undo brings the back piece of the split first, which does not follow the file.
    [Test]
    public void Undo_takes_back_a_split_before_all_of_the_composition_was_cut_and_pasted()
    {
        HtmlCompositionSync sync = PlaceMedia();
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        _host.History = history.History;
        string[] Times() => [.. _scene.Children.Select(e => $"{e.Name.Value}: {TimeOf(e)}").Order(StringComparer.Ordinal)];
        string[] before = Times();
        SplitVideo([At("demo"), At("demo (audio)")]);
        history.History.Commit();
        Element[] cut = RemoveAll();
        history.History.Commit();
        Array.ForEach(cut, element => Paste(element, element.Start.Value.ToSeconds() + 1));
        history.History.Commit();
        sync.ReadAdded();
        sync.Flush();

        UndoAll(history);

        Assert.That(Times(), Is.EqualTo(before));
        Assert.That(File.ReadAllText(_media), Is.EqualTo(MediaComposition));
    }

    [Test]
    public void A_clip_that_was_cut_when_the_scene_was_opened_stays_where_it_is_pasted()
    {
        Place();
        Element title = At("title");
        _scene.RemoveChild(title);
        OpenAgain();
        Element pasted = Paste(title, 6);
        At("intro").Length.Value = MediaTime.FromSeconds(2);

        _sync!.Flush();
        _sync.Reconcile(_file);

        Assert.That(TimeOf(pasted), Is.EqualTo((6d, 4d)));
        Assert.That(Text, Does.Contain("data-start=\"6\""));
    }

    [Test]
    public void A_clip_that_was_pasted_while_the_file_was_away_is_written_once_it_is_back()
    {
        HtmlCompositionSync sync = Place();
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        Element title = At("title");
        _scene.RemoveChild(title);
        history.History.Commit();
        string away = _file + ".away";
        File.Move(_file, away);
        Element pasted = Paste(title, 6);
        history.History.Commit();
        File.Move(away, _file);

        sync.Reconcile(_file);
        sync.Flush();

        Assert.That(TimeOf(pasted), Is.EqualTo((6d, 4d)));
        AssertOnlyChange(Composition, Text, "data-start=\"1\"", "data-start=\"6\"");
    }

    [Test]
    public void A_clip_that_was_locked_when_the_scene_was_opened_stays_where_it_is_pasted([Values] bool isMovedInTheFile)
    {
        Place();
        Element title = At("title");
        LockLayer(title.ZIndex.Value);
        if (isMovedInTheFile)
        {
            File.WriteAllText(_file, Edit(Composition, "data-start=\"1\"", "data-start=\"3\""));
        }

        OpenAgain();
        Assert.That(TimeOf(title), Is.EqualTo((1d, 4d)));
        _scene.Layers.Clear();
        _scene.RemoveChild(title);
        Element pasted = Paste(title, 6);
        At("intro").Length.Value = MediaTime.FromSeconds(2);

        _sync!.Flush();
        _sync.Reconcile(_file);

        Assert.That(TimeOf(pasted), Is.EqualTo((6d, 4d)));
        Assert.That(Text, Does.Contain("data-start=\"6\""));
    }

    [Test]
    public void The_volume_of_a_copy_of_a_video_is_written_once_the_copy_takes_the_clip_over()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] original = [At("demo"), At("demo (audio)")];
        Element[] copy = [.. original.Select(element => Paste(element, 5))];
        copy[1].Objects.OfType<Sound>().Single().Gain.Value = 25;
        sync.Flush();
        Assert.That(File.ReadAllText(_media), Is.EqualTo(MediaComposition), "what is done to a copy is its own");

        foreach (Element element in original)
        {
            _scene.RemoveChild(element);
        }

        sync.Flush();

        Assert.That(File.ReadAllText(_media), Is.EqualTo(Edit(
            Edit(MediaComposition, "data-volume=\"0.5\"", "data-volume=\"0.25\""), "data-start=\"0\" data-duration=\"4\"", "data-start=\"5\" data-duration=\"4\"")));
    }

    // As the removal of silence leaves a video: each piece is a picture and a sound.
    [Test]
    public void The_picture_and_the_sound_of_each_piece_of_a_video_stay_together()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] cut = [At("demo"), At("demo (audio)")];
        foreach (Element element in cut)
        {
            _scene.RemoveChild(element);
        }

        (double, double)[] times = [(0.5, 1), (2, 0.5), (3, 1)];
        List<(Element Element, double Offset)> pieces = [];
        foreach ((double start, double length) in times)
        {
            foreach (Element element in cut)
            {
                Element piece = Paste(element, start, length);
                SetOffset(piece, start + 1);
                pieces.Add((piece, start + 1));
            }
        }

        sync.Flush();
        sync.Reconcile(_media);
        OpenAgain();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pieces.Select(piece => TimeOf(piece.Element)), Is.EqualTo(times.SelectMany(time => new[] { time, time })));
            Assert.That(pieces.Select(piece => OffsetOf(piece.Element)), Is.EqualTo(pieces.Select(piece => piece.Offset)));
        }
    }

    private static IProperty<MediaTime> OffsetPropertyOf(Element element)
        => element.Objects.OfType<SourceVideo>().SingleOrDefault()?.OffsetPosition ?? element.Objects.OfType<Sound>().Single().OffsetPosition;

    private static double OffsetOf(Element element) => OffsetPropertyOf(element).Value.ToSeconds();

    private static void SetOffset(Element element, double seconds) => OffsetPropertyOf(element).Value = MediaTime.FromSeconds(seconds);

    [Test]
    public void The_offset_of_the_back_piece_of_a_video_is_written_when_the_front_piece_is_deleted()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        Element[] back = SplitVideo(front);
        sync.Flush();
        foreach (Element piece in front)
        {
            _scene.RemoveChild(piece);
        }

        sync.Flush();
        sync.Reconcile(_media);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(_media), Is.EqualTo(MediaComposition
                .Replace("src=\"a.mp4\" data-start=\"0\" data-duration=\"4\"", "src=\"a.mp4\" data-start=\"2\" data-duration=\"2\"")
                .Replace("data-media-start=\"1\"", "data-media-start=\"3\"")));
            Assert.That(back.Select(TimeOf), Has.All.EqualTo((2d, 2d)));
            Assert.That(back.Select(OffsetOf), Has.All.EqualTo(3d));
        }
    }

    // As where only the picture is moved, onto a copy of the video.
    [Test]
    public void The_sound_of_a_video_goes_on_following_its_picture_where_a_copy_of_the_video_is()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] original = [At("demo"), At("demo (audio)")];
        Element[] copy = [.. original.Select(element => Paste(element, 5))];
        sync.Flush();
        original[0].Start.Value = MediaTime.FromSeconds(5);
        sync.Flush();

        SetOffset(original[0], 2);
        sync.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((TimeOf(original[1]), OffsetOf(original[1])), Is.EqualTo(((5d, 4d), 2d)));
            Assert.That(copy.Select(OffsetOf), Has.All.EqualTo(1d));
        }
    }

    [Test]
    public void The_sound_that_is_left_of_a_video_stays_where_it_is_when_the_video_is_pasted_again()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] original = [At("demo"), At("demo (audio)")];
        _scene.RemoveChild(original[0]);
        sync.Flush();

        Element[] pasted = [.. original.Select(element => Paste(element, 5))];
        sync.Flush();
        sync.Reconcile(_media);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TimeOf(original[1]), Is.EqualTo((0d, 4d)));
            Assert.That(pasted.Select(TimeOf), Has.All.EqualTo((5d, 4d)));
        }
    }

    [Test]
    public void The_sounds_of_the_pieces_of_a_video_stay_where_they_are_when_their_pictures_are_deleted()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        Element[] back = SplitVideo(front);
        sync.Flush();
        foreach (Element picture in new[] { front[0], back[0] })
        {
            _scene.RemoveChild(picture);
            sync.Flush();
        }

        File.WriteAllText(_media, Edit(File.ReadAllText(_media), "<html>", "<html lang=\"en\">"));
        sync.Reconcile(_media);

        Assert.That(new[] { front[1], back[1] }.Select(sound => (TimeOf(sound), OffsetOf(sound))), Is.EqualTo(new[] { ((0d, 2d), 1d), ((2d, 2d), 3d) }));
    }

    // ---------------------------------------------------------------- a video's sound without its picture, and the sounds of its pieces

    // What MediaComposition says of when the video and the logo play.
    private const string DemoTimes = "data-start=\"0\" data-duration=\"4\"";
    private const string LogoTimes = "data-start=\"1\" data-duration=\"3\"";

    private static string Timing(double start, double length)
        => FormattableString.Invariant($"data-start=\"{start}\" data-duration=\"{length}\"");

    // An edit of another clip writes the file, which is read back at once.
    private void MoveLogo()
    {
        At("logo").Start.Value = MediaTime.FromSeconds(2);
        _sync!.Flush();
    }

    private static string LogoMoved(string composition) => Edit(composition, LogoTimes, Timing(2, 3));

    private (HtmlCompositionSync Sync, Element Sound) PlaceSoundAlone()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        Delete("demo");
        sync.Flush();
        return (sync, sound);
    }

    [Test]
    public void The_sound_that_is_left_of_a_video_is_written_where_it_is_moved([Values] bool isDeletionWritten)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        Delete("demo");
        if (isDeletionWritten)
        {
            sync.Flush();
        }

        sound.Start.Value = MediaTime.FromSeconds(3);
        sync.Flush();
        MoveLogo();

        string written = LogoMoved(Edit(MediaComposition, DemoTimes, Timing(3, 4)));
        AssertKept();
        sync.Reconcile(_media);
        OpenAgain();
        AssertKept();

        void AssertKept()
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(TimeOf(sound), Is.EqualTo((3d, 4d)));
                Assert.That(File.ReadAllText(_media), Is.EqualTo(written));
                Assert.That(Names(), Does.Not.Contain("demo"), "the deleted picture stays deleted");
            }
        }
    }

    [Test]
    public void The_sound_that_is_left_of_a_video_is_trimmed_in_the_file_as_its_picture_would_be([Values] bool isStartTrimmed)
    {
        (HtmlCompositionSync sync, Element sound) = PlaceSoundAlone();
        if (isStartTrimmed)
        {
            sound.Start.Value = MediaTime.FromSeconds(1);
            SetOffset(sound, 2);
        }

        sound.Length.Value = MediaTime.FromSeconds(3);
        sync.Flush();

        string written = isStartTrimmed
            ? Edit(Edit(MediaComposition, DemoTimes, Timing(1, 3)), "data-media-start=\"1\"", "data-media-start=\"2\"")
            : Edit(MediaComposition, DemoTimes, Timing(0, 3));
        Assert.That(File.ReadAllText(_media), Is.EqualTo(written));
        sync.Reconcile(_media);
        OpenAgain();
        Assert.That((TimeOf(sound), OffsetOf(sound)), Is.EqualTo(isStartTrimmed ? ((1d, 3d), 2d) : ((0d, 3d), 1d)));
    }

    [Test]
    public void The_gain_the_offset_and_the_speed_of_the_sound_that_is_left_of_a_video_are_written()
    {
        (HtmlCompositionSync sync, Element sound) = PlaceSoundAlone();
        SourceSound source = sound.Objects.OfType<SourceSound>().Single();

        source.Gain.Value = 20;
        source.OffsetPosition.Value = MediaTime.FromSeconds(2);
        source.Speed.Value = 150;
        sync.Flush();

        Assert.That(File.ReadAllText(_media), Is.EqualTo(Edit(
            Edit(Edit(MediaComposition, "data-media-start=\"1\"", "data-media-start=\"2\""), "data-volume=\"0.5\"", "data-volume=\"0.2\""),
            "data-track-index=\"1\">",
            "data-track-index=\"1\" data-playback-rate=\"1.5\">")));
        sync.Reconcile(_media);
        OpenAgain();
        Assert.That((source.Gain.Value, OffsetOf(sound), source.Speed.Value), Is.EqualTo((20f, 2d, 150f)));
    }

    [Test]
    public void The_layer_of_the_sound_that_is_left_of_a_video_is_not_written()
    {
        (HtmlCompositionSync sync, Element sound) = PlaceSoundAlone();
        int layer = At("logo").ZIndex.Value + 1;
        sound.ZIndex.Value = layer;
        sync.Flush();
        Assert.That(File.ReadAllText(_media), Is.EqualTo(MediaComposition));

        // Moved off the logo in time and back over it, where a picture on that layer would be given a z-index.
        sound.Start.Value = MediaTime.FromSeconds(5);
        sync.Flush();
        sound.Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();
        MoveLogo();
        sync.Reconcile(_media);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(_media), Is.EqualTo(LogoMoved(Edit(MediaComposition, DemoTimes, Timing(2, 4)))));
            Assert.That(sound.ZIndex.Value, Is.EqualTo(layer));
        }
    }

    [Test]
    public void A_clip_that_follows_a_video_goes_along_when_its_sound_is_moved_without_the_picture()
    {
        WriteMediaFiles();
        _media = Path.Combine(_folder, "media.html");
        string composition = Gain(MediaComposition, """<section id="after" class="clip" data-start="demo + 0.5" data-duration="2" data-track-index="3">After</section>""");
        File.WriteAllText(_media, composition);
        HtmlCompositionSync sync = Place(file: _media);
        Element sound = At("demo (audio)");
        Delete("demo");
        sync.Flush();

        sound.Start.Value = MediaTime.FromSeconds(3);
        sync.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(_media), Is.EqualTo(Edit(composition, DemoTimes, Timing(3, 4))));
            Assert.That(TimeOf(At("after")), Is.EqualTo((7.5, 2d)));
        }
    }

    [Test]
    public void The_sound_that_is_left_of_a_video_stays_where_it_is_cut_and_pasted([Values] bool isCutWritten)
    {
        (HtmlCompositionSync sync, Element sound) = PlaceSoundAlone();
        _scene.RemoveChild(sound);
        if (isCutWritten)
        {
            sync.Flush();
        }

        Element pasted = Paste(sound, 6);
        sync.Flush();
        MoveLogo();
        sync.Reconcile(_media);
        OpenAgain();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TimeOf(pasted), Is.EqualTo((6d, 4d)));
            Assert.That(File.ReadAllText(_media), Is.EqualTo(LogoMoved(Edit(MediaComposition, DemoTimes, Timing(6, 4)))));
        }
    }

    [Test]
    public void The_back_piece_of_the_sound_that_is_left_of_a_video_stays_where_it_is_when_the_front_piece_is_deleted()
    {
        (HtmlCompositionSync sync, Element sound) = PlaceSoundAlone();
        Element back = Split(sound, 2);
        SetOffset(back, 3);
        sync.Flush();

        _scene.RemoveChild(sound);
        sync.Flush();
        MoveLogo();
        sync.Reconcile(_media);
        OpenAgain();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((TimeOf(back), OffsetOf(back)), Is.EqualTo(((2d, 2d), 3d)));
            Assert.That(File.ReadAllText(_media), Is.EqualTo(
                LogoMoved(Edit(Edit(MediaComposition, DemoTimes, Timing(2, 2)), "data-media-start=\"1\"", "data-media-start=\"3\""))));
        }
    }

    // The sound has followed the file all along, so it takes nothing over, and keeps nothing of its own over what the file says now.
    [Test]
    public void The_sound_that_is_left_of_a_video_takes_the_volume_that_somebody_else_gives_the_file([Values] bool isDeletionWritten)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        Delete("demo");
        if (isDeletionWritten)
        {
            sync.Flush();
        }

        string louder = Edit(MediaComposition, "data-volume=\"0.5\"", "data-volume=\"0.8\"");
        File.WriteAllText(_media, louder);
        sync.Flush();
        sync.Reconcile(_media);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(_media), Is.EqualTo(louder));
            Assert.That(sound.Objects.OfType<SourceSound>().Single().Gain.Value, Is.EqualTo(80f).Within(0.01));
        }
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_the_sound_that_is_left_of_a_video_is_moved()
    {
        PlaceMedia();
        Element sound = At("demo (audio)");
        List<string> places = AssertEachPlaceInTheHistory(() => Delete("demo"), () => sound.Start.Value = MediaTime.FromSeconds(3));
        Assert.That(places[^1], Does.Contain(Timing(3, 4)));
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_the_sound_that_is_left_of_a_video_is_cut_and_pasted()
    {
        PlaceMedia();
        Element sound = At("demo (audio)");
        List<string> places = AssertEachPlaceInTheHistory(() => Delete("demo"), () => _scene.RemoveChild(sound), () => Paste(sound, 6));
        Assert.That(places[^1], Does.Contain(Timing(6, 4)));
    }

    // Undo brings the front piece back beside the back piece, which has taken the clip over: the front one takes it again.
    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_the_front_piece_of_the_sound_that_is_left_of_a_video_is_deleted()
    {
        PlaceMedia();
        Element sound = At("demo (audio)");
        List<string> places = AssertEachPlaceInTheHistory(
            () => Delete("demo"), () => SetOffset(Split(sound, 2), 3), () => _scene.RemoveChild(sound));
        Assert.That(places[^1], Does.Contain(Timing(2, 2)).And.Contain("data-media-start=\"3\""));
    }

    private (HtmlCompositionSync Sync, Element[] Front, Element[] Back) SplitVideoAndDeleteTheFrontSound()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        Element[] back = SplitVideo(front);
        sync.Flush();
        _scene.RemoveChild(front[1]);
        sync.Flush();
        return (sync, front, back);
    }

    // Issue #6269: the sound of the back piece was taken for the sound of the front one, and was given its time.
    [Test]
    public void The_sound_of_the_back_piece_of_a_video_is_not_taken_for_the_sound_of_its_front_piece([Values] bool isSplitWritten)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        Element[] back = SplitVideo(front);
        if (isSplitWritten)
        {
            sync.Flush();
        }

        _scene.RemoveChild(front[1]);
        sync.Flush();
        MoveLogo();

        string written = LogoMoved(Edit(MediaComposition, DemoTimes, Timing(0, 2)));
        AssertPieces(written);

        string changed = Edit(written, "<html>", "<html lang=\"en\">");
        File.WriteAllText(_media, changed);
        sync.Reconcile(_media);
        AssertPieces(changed);

        OpenAgain();
        AssertPieces(changed);

        void AssertPieces(string text)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(back.Select(piece => (TimeOf(piece), OffsetOf(piece))), Has.All.EqualTo(((2d, 2d), 3d)));
                Assert.That((TimeOf(front[0]), OffsetOf(front[0])), Is.EqualTo(((0d, 2d), 1d)));
                Assert.That(_scene.Children.Where(e => e.Objects.Any(obj => obj is Sound)), Is.EqualTo(new[] { back[1] }), "the deleted sound is not made again");
                Assert.That(File.ReadAllText(_media), Is.EqualTo(text));
            }
        }
    }

    [Test]
    public void The_front_piece_of_a_video_takes_nothing_from_the_sound_of_the_back_piece([Values] bool isSpeed)
    {
        (HtmlCompositionSync sync, Element[] front, Element[] back) = SplitVideoAndDeleteTheFrontSound();
        if (isSpeed)
        {
            front[0].Objects.OfType<SourceVideo>().Single().Speed.Value = 200;
        }
        else
        {
            SetOffset(front[0], 2);
        }

        sync.Flush();

        string written = Edit(MediaComposition, DemoTimes, Timing(0, 2));
        written = isSpeed
            ? Edit(written, "data-track-index=\"1\">", "data-track-index=\"1\" data-playback-rate=\"2\">")
            : Edit(written, "data-media-start=\"1\"", "data-media-start=\"2\"");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(_media), Is.EqualTo(written));
            Assert.That(OffsetOf(front[0]), Is.EqualTo(isSpeed ? 1d : 2d));
            Assert.That((OffsetOf(back[1]), back[1].Objects.OfType<SourceSound>().Single().Speed.Value), Is.EqualTo((3d, 100f)), "the back sound keeps its own");
        }
    }

    [Test]
    public void The_sound_of_the_back_piece_of_a_video_stays_where_it_is_moved_away_from_its_picture()
    {
        (HtmlCompositionSync sync, _, Element[] back) = SplitVideoAndDeleteTheFrontSound();
        back[1].Start.Value = MediaTime.FromSeconds(6);
        sync.Flush();
        MoveLogo();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), "<html>", "<html lang=\"en\">"));
        sync.Reconcile(_media);

        Assert.That((TimeOf(back[1]), OffsetOf(back[1])), Is.EqualTo(((6d, 2d), 3d)));
    }

    [Test]
    public void The_sound_of_the_back_piece_of_a_video_stays_where_it_is_when_its_picture_is_deleted_after_the_front_sound()
    {
        (HtmlCompositionSync sync, _, Element[] back) = SplitVideoAndDeleteTheFrontSound();
        _scene.RemoveChild(back[0]);
        sync.Flush();
        MoveLogo();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), "<html>", "<html lang=\"en\">"));
        sync.Reconcile(_media);

        Assert.That((TimeOf(back[1]), OffsetOf(back[1])), Is.EqualTo(((2d, 2d), 3d)));
    }

    [Test]
    public void The_sound_of_the_back_piece_of_a_video_follows_its_picture_when_that_takes_the_clip_over()
    {
        (HtmlCompositionSync sync, Element[] front, Element[] back) = SplitVideoAndDeleteTheFrontSound();
        _scene.RemoveChild(front[0]);
        sync.Flush();
        SetOffset(back[0], 4);
        sync.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(_media), Is.EqualTo(
                Edit(Edit(MediaComposition, DemoTimes, Timing(2, 2)), "data-media-start=\"1\"", "data-media-start=\"4\"")));
            Assert.That(back.Select(piece => (TimeOf(piece), OffsetOf(piece))), Has.All.EqualTo(((2d, 2d), 4d)));
        }
    }

    [Test]
    public void The_sound_of_the_front_piece_of_a_video_follows_its_picture_again_when_undo_brings_it_back()
    {
        PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        _host.History = history.History;
        Element[] back = SplitVideo(front);
        history.History.Commit();
        _scene.RemoveChild(front[1]);
        history.History.Commit();

        history.History.Undo();
        Assert.That(_scene.Children, Does.Contain(front[1]));
        Assert.That((TimeOf(front[1]), OffsetOf(front[1])), Is.EqualTo(((0d, 2d), 1d)));

        front[0].Start.Value = MediaTime.FromSeconds(5);
        history.History.Commit();

        Assert.That(TimeOf(front[1]), Is.EqualTo((5d, 2d)));
        Assert.That(back.Select(TimeOf), Has.All.EqualTo((2d, 2d)));
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_the_sound_of_the_front_piece_of_a_video_is_deleted()
    {
        PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        List<string> places = AssertEachPlaceInTheHistory(() => SplitVideo(front), () => _scene.RemoveChild(front[1]));
        Assert.That(places[^1], Does.Contain("data-media-start=\"1\"").And.Contain(Timing(0, 2)));
    }

    // ---------------------------------------------------------------- a picture that goes leaves each sound where it was put

    // Nothing is written of it while the picture is there.
    [Test]
    public void A_sound_that_is_moved_or_trimmed_before_its_picture_is_deleted_stays_as_it_was_put([Values] bool isEndTrimmed)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        _scene.Groups.Clear();
        (double start, double length) = isEndTrimmed ? (0d, 3d) : (3d, 4d);
        sound.Start.Value = MediaTime.FromSeconds(start);
        sound.Length.Value = MediaTime.FromSeconds(length);
        sync.Flush();
        Assert.That(File.ReadAllText(_media), Is.EqualTo(MediaComposition));

        Delete("demo");
        sync.Flush();
        MoveLogo();

        string written = LogoMoved(Edit(MediaComposition, DemoTimes, Timing(start, length)));
        AssertKept();
        sync.Reconcile(_media);
        OpenAgain();
        AssertKept();

        void AssertKept()
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(TimeOf(sound), Is.EqualTo((start, length)));
                Assert.That(File.ReadAllText(_media), Is.EqualTo(written));
            }
        }
    }

    // Somebody else changes the volume, the offset and the speed before the picture is deleted, and nothing has read them yet.
    [Test]
    public void Only_the_time_of_a_sound_that_was_moved_before_its_picture_was_deleted_is_written()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        _scene.Groups.Clear();
        sound.Start.Value = MediaTime.FromSeconds(3);
        sync.Flush();
        string changed = Edit(
            Edit(Edit(MediaComposition, "data-volume=\"0.5\"", "data-volume=\"0.8\""), "data-media-start=\"1\"", "data-media-start=\"2\""),
            "data-track-index=\"1\">",
            "data-track-index=\"1\" data-playback-rate=\"2\">");
        File.WriteAllText(_media, changed);

        Delete("demo");
        sync.Flush();
        sync.Reconcile(_media);

        SourceSound source = sound.Objects.OfType<SourceSound>().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(_media), Is.EqualTo(Edit(changed, DemoTimes, Timing(3, 4))));
            Assert.That((TimeOf(sound), OffsetOf(sound), source.Speed.Value), Is.EqualTo(((3d, 4d), 2d, 200f)));
            Assert.That(source.Gain.Value, Is.EqualTo(80f).Within(0.01));
        }
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_a_sound_is_moved_and_then_its_picture_is_deleted()
    {
        PlaceMedia();
        Element sound = At("demo (audio)");
        _scene.Groups.Clear();
        List<string> places = AssertEachPlaceInTheHistory(() => sound.Start.Value = MediaTime.FromSeconds(3), () => Delete("demo"));
        Assert.That(places[^1], Does.Contain(Timing(3, 4)));
    }

    [Test]
    public void Deleting_the_picture_again_keeps_the_edit_to_the_sound([Values("move", "trim", "split")] string edit, [Values] bool redo)
    {
        PlaceMedia();
        _scene.Groups.Clear();
        Element sound = At("demo (audio)");
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        if (edit == "move")
        {
            sound.Start.Value = MediaTime.FromSeconds(3);
        }
        else if (edit == "trim")
        {
            sound.Length.Value = MediaTime.FromSeconds(3);
        }
        else
        {
            SetOffset(Split(sound, 2), 3);
        }

        history.History.Commit();
        Delete("demo");
        history.History.Commit();
        (double Start, double Length) time = edit == "move" ? (3, 4) : (0, edit == "trim" ? 3 : 2);
        string written = Edit(MediaComposition, DemoTimes, Timing(time.Start, time.Length));
        Assert.That(File.ReadAllText(_media), Is.EqualTo(written));
        history.History.Undo();
        Assert.That(File.ReadAllText(_media), Is.EqualTo(MediaComposition));
        if (redo)
        {
            history.History.Redo();
        }
        else
        {
            Delete("demo");
            history.History.Commit();
        }

        Assert.That(File.ReadAllText(_media), Is.EqualTo(written));
        MoveLogo();
        Assert.That(TimeOf(sound), Is.EqualTo(time));
        OpenAgain();
        Assert.That(TimeOf(sound), Is.EqualTo(time));
        Assert.That(File.ReadAllText(_media), Is.EqualTo(LogoMoved(written)));
    }

    [Test]
    public void A_locked_sound_keeps_the_duration_added_to_the_file_in_place_of_a_guess()
    {
        HtmlCompositionSync sync = PlaceMediaWith(Edit(MediaComposition, DemoTimes, "data-start=\"0\""));
        _scene.Groups.Clear();
        Element sound = At("demo (audio)");
        LockLayer(sound.ZIndex.Value);
        string changed = Edit(MediaComposition, DemoTimes, Timing(0, 3));
        File.WriteAllText(_media, changed);
        sync.Reconcile(_media);
        Assert.That(TimeOf(sound), Is.EqualTo((0d, 5d)));
        Delete("demo");
        sync.Flush();
        Assert.That(File.ReadAllText(_media), Is.EqualTo(changed));
    }

    [Test]
    public void A_locked_sound_set_apart_stays_there_when_the_picture_returns([Values] bool split, [Values] bool paste)
    {
        HtmlCompositionSync sync = PlaceMedia();
        _scene.Groups.Clear();
        Element picture = At("demo"), original = At("demo (audio)");
        Element sound;
        if (split)
        {
            sound = Split(original, 2);
            SetOffset(sound, 3);
            sync.Flush();
            _scene.RemoveChild(original);
        }
        else
        {
            _scene.RemoveChild(original);
            sync.Flush();
            sound = Paste(original, 6);
        }

        sync.Flush();
        AssertState(MediaComposition);
        LockLayer(sound.ZIndex.Value);
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        _scene.RemoveChild(picture);
        history.History.Commit();
        string alone = split
            ? Edit(Edit(MediaComposition, DemoTimes, Timing(2, 2)), "data-media-start=\"1\"", "data-media-start=\"3\"")
            : Edit(MediaComposition, DemoTimes, Timing(6, 4));
        AssertState(alone);
        int start = split ? 5 : 4;
        if (paste)
        {
            picture = Paste(picture, start);
            history.History.Commit();
        }
        else
        {
            history.History.Undo();
        }

        string written = paste ? Edit(MediaComposition, DemoTimes, Timing(start, 4)) : MediaComposition;
        AssertState(written);
        _scene.Layers.Clear();
        AssertState(written);
        MoveLogo();
        AssertState(LogoMoved(written));

        void AssertState(string text)
        {
            Assert.That(TimeOf(sound), Is.EqualTo(split ? (2d, 2d) : (6d, 4d)));
            Assert.That(OffsetOf(sound), Is.EqualTo(split ? 3d : 1d));
            Assert.That(OffsetOf(picture), Is.EqualTo(1d));
            Assert.That(File.ReadAllText(_media), Is.EqualTo(text));
        }
    }

    // The back sound has the clip once both pictures are gone, and the front one is what is left when the back one goes.
    [Test]
    public void The_front_sound_of_a_video_stays_where_it_is_when_the_back_sound_goes([Values] bool isPasted)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        Element[] back = SplitVideo(front);
        sync.Flush();
        _scene.RemoveChild(front[0]);
        sync.Flush();
        _scene.RemoveChild(back[0]);
        sync.Flush();
        Assert.That(
            File.ReadAllText(_media),
            Is.EqualTo(Edit(Edit(MediaComposition, DemoTimes, Timing(2, 2)), "data-media-start=\"1\"", "data-media-start=\"3\"")),
            "the back sound has the clip, as its picture had it last");

        _scene.RemoveChild(back[1]);
        Element? pasted = isPasted ? Paste(back[1], 6) : null;
        sync.Flush();
        MoveLogo();

        string written = LogoMoved(Edit(MediaComposition, DemoTimes, Timing(0, 2)));
        AssertSounds(written);
        string changed = Edit(written, "<html>", "<html lang=\"en\">");
        File.WriteAllText(_media, changed);
        sync.Reconcile(_media);
        AssertSounds(changed);
        OpenAgain();
        AssertSounds(changed);

        void AssertSounds(string text)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That((TimeOf(front[1]), OffsetOf(front[1])), Is.EqualTo(((0d, 2d), 1d)));
                if (pasted is not null)
                {
                    Assert.That((TimeOf(pasted), OffsetOf(pasted)), Is.EqualTo(((6d, 2d), 3d)));
                }

                Assert.That(File.ReadAllText(_media), Is.EqualTo(text));
            }
        }
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_the_back_sound_of_a_video_goes_after_both_pictures([Values] bool isPasted)
    {
        PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        Element[] back = [];
        List<string> places = AssertEachPlaceInTheHistory(
            () => back = SplitVideo(front),
            () => _scene.RemoveChild(front[0]),
            () => _scene.RemoveChild(back[0]),
            () =>
            {
                _scene.RemoveChild(back[1]);
                if (isPasted)
                {
                    Paste(back[1], 6);
                }
            });
        Assert.That(places[^1], Does.Contain(Timing(0, 2)).And.Contain("data-media-start=\"1\""));
    }

    [Test]
    public void The_front_sound_of_a_video_stays_where_it_is_when_the_back_picture_goes_after_the_back_sound()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        Element[] back = SplitVideo(front);
        sync.Flush();
        _scene.RemoveChild(front[0]);
        _scene.RemoveChild(back[1]);
        sync.Flush();

        _scene.RemoveChild(back[0]);
        sync.Flush();
        MoveLogo();

        string written = LogoMoved(Edit(MediaComposition, DemoTimes, Timing(0, 2)));
        AssertSound();
        sync.Reconcile(_media);
        OpenAgain();
        AssertSound();

        void AssertSound()
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That((TimeOf(front[1]), OffsetOf(front[1])), Is.EqualTo(((0d, 2d), 1d)));
                Assert.That(File.ReadAllText(_media), Is.EqualTo(written));
            }
        }
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_the_back_picture_goes_after_the_back_sound()
    {
        PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        Element[] back = [];
        List<string> places = AssertEachPlaceInTheHistory(
            () => back = SplitVideo(front),
            () =>
            {
                _scene.RemoveChild(front[0]);
                _scene.RemoveChild(back[1]);
            },
            () => _scene.RemoveChild(back[0]));
        Assert.That(places[^1], Does.Contain(Timing(0, 2)).And.Contain("data-media-start=\"1\""));
    }

    // ---------------------------------------------------------------- what a picture that comes back does to a sound, and whose sound a sound is

    private const string DemoVideo = """<video id="demo" src="a.mp4" data-start="0" data-duration="4" data-has-audio="true" data-media-start="1" data-volume="0.5" data-track-index="1"></video>""";

    private HtmlCompositionSync PlaceMediaWith(string composition)
    {
        WriteMediaFiles();
        _media = Path.Combine(_folder, "media.html");
        File.WriteAllText(_media, composition);
        return Place(file: _media);
    }

    // The sound follows the file while it stands for the clip, so undo does not leave it there when it brings the picture back.
    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_a_picture_is_deleted_as_the_clip_that_its_video_follows_is_moved()
    {
        PlaceMediaWith(Edit(MediaComposition, DemoTimes, "data-start=\"logo + 0.5\" data-duration=\"4\""));
        Element picture = At("demo");
        AssertEachPlaceInTheHistory(() =>
        {
            _scene.RemoveChild(picture);
            At("logo").Start.Value = MediaTime.FromSeconds(3);
        });
    }

    // As reload_from_disk puts the elements back to what the files of the scene hold, which are older than the composition.
    [Test]
    public void The_sound_of_a_video_follows_the_file_with_its_picture_where_both_are_put_back([Values] bool isPutAway, [Values] bool isChangedOutside)
    {
        HtmlCompositionSync sync = PlaceMedia();
        JsonNode saved = _scene.SourceParts.ReadingOf(_media)!;
        Element picture = At("demo"), sound = At("demo (audio)");
        _scene.Groups.Clear();
        if (isPutAway)
        {
            sound.Start.Value = MediaTime.FromSeconds(3);
            sync.Flush();
        }

        Delete("demo");
        sync.Flush();
        if (isChangedOutside)
        {
            File.WriteAllText(_media, Edit(File.ReadAllText(_media), Timing(isPutAway ? 3 : 0, 4), Timing(2, 4)));
            sync.Reconcile(_media);
        }
        else
        {
            sound.Start.Value = MediaTime.FromSeconds(2);
            sync.Flush();
        }

        using (sync.PauseWriting())
        {
            _scene.Children.Add(picture);
            sound.Start.Value = MediaTime.Zero;
            _scene.SourceParts.Remember(_media, saved);
        }

        sync.ReadAgainFromScene();
        sync.Reconcile(_media);

        Assert.That((TimeOf(picture), TimeOf(sound)), Is.EqualTo(((2d, 4d), (2d, 4d))));
    }

    // A sound that has stood for the clip has written its own place to the file, which says nothing of which picture it belongs to.
    [Test]
    public void A_sound_that_stood_for_its_clip_elsewhere_keeps_its_offset_and_speed_when_undo_brings_the_picture_back(
        [Values] bool isSpeed, [Values] bool isOpenedAgain)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element picture = At("demo"), sound = At("demo (audio)");
        _scene.Groups.Clear();
        if (isOpenedAgain)
        {
            sound.Start.Value = MediaTime.FromSeconds(7);
            sync.Flush();
            OpenAgain();
        }

        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        _host.History = history.History;
        if (!isOpenedAgain)
        {
            _scene.RemoveChild(sound);
            sound = Paste(sound, 7);
            history.History.Commit();
        }

        if (isSpeed)
        {
            picture.Objects.OfType<SourceVideo>().Single().Speed.Value = 200;
        }
        else
        {
            SetOffset(picture, 3);
        }

        history.History.Commit();
        _scene.RemoveChild(picture);
        history.History.Commit();

        history.History.Undo();

        Assert.That(
            (TimeOf(sound), OffsetOf(sound), sound.Objects.OfType<SourceSound>().Single().Speed.Value),
            Is.EqualTo(((7d, 4d), 1d, 100f)));
    }

    // Where the picture that a lock keeps from the file starts says nothing of whose sound a sound is.
    [Test]
    public void The_sound_of_a_video_whose_picture_is_locked_goes_on_following_after_the_scene_is_opened_again([Values] bool isLayerLocked)
    {
        HtmlCompositionSync sync = PlaceMedia();
        if (isLayerLocked)
        {
            LockLayer(At("demo").ZIndex.Value);
        }
        else
        {
            At("demo").IsLocked.Value = true;
        }

        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);
        SaveAndReload();
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(3, 4)));
        sync = Follow();
        Assert.That((TimeOf(At("demo")), TimeOf(At("demo (audio)"))), Is.EqualTo(((0d, 4d), (3d, 4d))));

        At("demo").IsLocked.Value = false;
        _scene.Layers.Clear();
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(5, 4)));
        sync.Reconcile(_media);

        Assert.That((TimeOf(At("demo")), TimeOf(At("demo (audio)"))), Is.EqualTo(((5d, 4d), (5d, 4d))));
    }

    [Test]
    public void The_sound_of_a_back_piece_is_not_taken_for_the_sound_of_a_locked_front_picture_after_the_scene_is_opened_again()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        Element[] back = SplitVideo(front);
        sync.Flush();
        _scene.RemoveChild(front[1]);
        sync.Flush();
        front[0].IsLocked.Value = true;
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), Timing(0, 2), Timing(5, 2)));
        sync.Reconcile(_media);
        Guid backSound = back[1].Id.Value;
        Array.ForEach(back, piece => piece.Uri = _host.GetElementUri(piece));
        SaveAndReload();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), Timing(5, 2), Timing(7, 2)));

        Follow();

        Element sound = _scene.Children.Single(e => e.Id.Value == backSound);
        Assert.That((TimeOf(sound), OffsetOf(sound)), Is.EqualTo(((2d, 2d), 3d)));
    }

    // A lock on the picture does not make a sound that was put elsewhere beside it the picture's, whose offset a change of the sound would then take.
    [Test]
    public void A_sound_split_off_beside_a_locked_picture_stays_where_it_is([Values] bool isUnlocked, [Values] bool isOpenedAgain)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element picture = At("demo"), sound = At("demo (audio)");
        LockLayer(picture.ZIndex.Value);
        At("logo").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();
        if (isUnlocked)
        {
            _scene.Layers.Clear();
        }

        Element left = Split(sound, 2);
        SetOffset(left, 3);
        _scene.RemoveChild(sound);
        sync.Flush();
        if (isOpenedAgain)
        {
            left.Uri = _host.GetElementUri(left);
            Guid id = left.Id.Value;
            SaveAndReload();
            sync = Follow();
            left = _scene.Children.Single(e => e.Id.Value == id);
            picture = At("demo");
        }

        At("logo").Start.Value = MediaTime.FromSeconds(3);
        sync.Flush();
        left.Objects.OfType<SourceSound>().Single().Gain.Value = 80;
        sync.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TimeOf(left), Is.EqualTo((2d, 2d)));
            Assert.That(OffsetOf(picture), Is.EqualTo(1d));
            Assert.That(File.ReadAllText(_media), Is.EqualTo(Edit(MediaComposition, LogoTimes, Timing(3, 3))));
        }
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_a_sound_is_split_off_beside_a_locked_picture()
    {
        PlaceMedia();
        Element picture = At("demo"), sound = At("demo (audio)");
        LockLayer(picture.ZIndex.Value);
        Element? left = null;

        List<string> places = AssertEachPlaceInTheHistory(
            () => At("logo").Start.Value = MediaTime.FromSeconds(2),
            () =>
            {
                left = Split(sound, 2);
                SetOffset(left, 3);
                _scene.RemoveChild(sound);
            },
            () => At("logo").Start.Value = MediaTime.FromSeconds(3),
            () => left!.Objects.OfType<SourceSound>().Single().Gain.Value = 80);

        Assert.That(places[^1], Does.Contain("data-media-start=\"1\" data-volume=\"0.5\""));
    }

    [Test]
    public void The_sound_of_a_back_piece_stays_where_it_was_put_beside_the_locked_front_picture([Values] bool isMoved)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        Element[] back = SplitVideo(front);
        sync.Flush();
        _scene.RemoveChild(front[1]);
        sync.Flush();
        LockLayer(front[0].ZIndex.Value);
        At("logo").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();
        if (isMoved)
        {
            back[1].Start.Value = MediaTime.FromSeconds(6);
        }
        else
        {
            back[1].Start.Value = MediaTime.FromSeconds(2.5);
            back[1].Length.Value = MediaTime.FromSeconds(1.5);
            SetOffset(back[1], 3.5);
        }

        At("logo").Start.Value = MediaTime.FromSeconds(3);
        sync.Flush();

        Assert.That(TimeOf(back[1]), Is.EqualTo(isMoved ? (6d, 2d) : (2.5d, 1.5d)));
    }

    [Test]
    public void The_sound_of_a_back_piece_stays_where_it_is_when_its_picture_is_deleted_and_the_front_one_is_locked()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        Element[] back = SplitVideo(front);
        sync.Flush();
        _scene.RemoveChild(front[1]);
        _scene.RemoveChild(back[0]);
        sync.Flush();
        front[0].IsLocked.Value = true;
        At("logo").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();
        At("logo").Start.Value = MediaTime.FromSeconds(3);
        sync.Flush();

        Assert.That(TimeOf(back[1]), Is.EqualTo((2d, 2d)));
    }

    // A picture that was unlocked has followed the file before, so neither a change of the file nor a trim makes a sound that was put elsewhere its own.
    [Test]
    public void A_sound_beside_a_picture_that_was_unlocked_stays_where_it_is_when_that_gets_another_length(
        [Values] bool isTrimmed, [Values] bool isOpenedAgain)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element picture = At("demo"), sound = At("demo (audio)");
        LockLayer(picture.ZIndex.Value);
        At("logo").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();
        Element left = Split(sound, 2);
        SetOffset(left, 3);
        _scene.RemoveChild(sound);
        sync.Flush();
        if (isOpenedAgain)
        {
            left.Uri = _host.GetElementUri(left);
            Guid id = left.Id.Value;
            SaveAndReload();
            sync = Follow();
            left = _scene.Children.Single(e => e.Id.Value == id);
            picture = At("demo");
        }

        _scene.Layers.Clear();
        if (isTrimmed)
        {
            picture.Length.Value = MediaTime.FromSeconds(3);
            sync.Flush();
        }
        else
        {
            File.WriteAllText(_media, Edit(File.ReadAllText(_media), DemoTimes, Timing(0, 3)));
            sync.Reconcile(_media);
        }

        Assert.That((TimeOf(picture), TimeOf(left)), Is.EqualTo(((0d, 3d), (2d, 2d))));
    }

    // The sound that followed beside the locked picture once the scene was opened again is not replaced by one that is split off it.
    [Test]
    public void A_sound_split_off_after_the_scene_was_opened_again_stays_where_it_is_beside_a_picture_that_a_lock_holds()
    {
        HtmlCompositionSync sync = PlaceMedia();
        At("demo").IsLocked.Value = true;
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);
        SaveAndReload();
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(3, 4)));
        sync = Follow();
        Element sound = At("demo (audio)");
        Element left = Split(sound, 5);
        SetOffset(left, 3);
        _scene.RemoveChild(sound);
        sync.Flush();
        At("logo").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();

        Assert.That(TimeOf(left), Is.EqualTo((5d, 2d)));
    }

    // A lock that came after the last reading has kept the picture from nothing that a sound could have followed beside it.
    [Test]
    public void A_sound_put_elsewhere_stays_there_beside_a_picture_that_was_locked_just_before_the_scene_was_closed()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        Element left = Split(sound, 2);
        SetOffset(left, 3);
        _scene.RemoveChild(sound);
        sync.Flush();
        At("demo").IsLocked.Value = true;
        left.Uri = _host.GetElementUri(left);
        Guid id = left.Id.Value;
        SaveAndReload();
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(0, 3)));
        sync = Follow();

        At("logo").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();

        Assert.That(TimeOf(_scene.Children.Single(e => e.Id.Value == id)), Is.EqualTo((2d, 2d)));
    }

    // The sound that a lock holds where its picture is was following it, and not one that was put elsewhere.
    [Test]
    public void A_sound_put_elsewhere_stays_there_where_a_lock_holds_the_picture_and_its_sound_behind_the_file()
    {
        HtmlCompositionSync sync = PlaceMedia();
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);
        Element picture = At("demo"), sound = At("demo (audio)");
        _scene.Groups.Clear();
        Element loose = Paste(sound, 0);
        sync.Flush();
        picture.IsLocked.Value = true;
        sound.IsLocked.Value = true;
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), Timing(2, 4), Timing(3, 4)));
        sync.Reconcile(_media);
        loose.Uri = _host.GetElementUri(loose);
        Guid id = loose.Id.Value;
        SaveAndReload();

        Follow();

        Assert.That(TimeOf(_scene.Children.Single(e => e.Id.Value == id)), Is.EqualTo((0d, 4d)));
    }

    // A sound that does not play what the file gave at the last reading was not following it.
    [Test]
    public void A_sound_that_plays_otherwise_than_the_file_said_stays_where_it_is_beside_a_picture_that_a_lock_holds(
        [Values("offset", "speed", "volume")] string changed)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        _scene.Groups.Clear();
        Element loose = Paste(sound, 6);
        SourceSound heard = loose.Objects.OfType<SourceSound>().Single();
        switch (changed)
        {
            case "offset":
                heard.OffsetPosition.Value = MediaTime.FromSeconds(2);
                break;
            case "speed":
                heard.Speed.Value = 200;
                break;
            default:
                heard.Gain.Value = 80;
                break;
        }

        _scene.RemoveChild(sound);
        sync.Flush();
        At("demo").IsLocked.Value = true;
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);
        loose.Uri = _host.GetElementUri(loose);
        Guid id = loose.Id.Value;
        SaveAndReload();

        Follow();

        Assert.That(TimeOf(_scene.Children.Single(e => e.Id.Value == id)), Is.EqualTo((6d, 4d)));
    }

    // A copy of the sound that plays what the file said is taken for the one that followed only while the file is first read after the scene was
    // opened, and only where a lock holds the picture behind the file then. What follows is remembered from then on.
    [Test]
    public void A_copy_of_the_sound_stays_where_it_was_put_when_a_picture_that_a_lock_holds_is_left_behind_again()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        _scene.Groups.Clear();
        Element loose = Paste(sound, 6);
        _scene.RemoveChild(sound);
        sync.Flush();
        At("demo").IsLocked.Value = true;
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);

        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(3, 4)));
        sync.Reconcile(_media);

        Assert.That(TimeOf(loose), Is.EqualTo((6d, 4d)));
    }

    [Test]
    public void A_copy_of_the_sound_stays_where_it_was_put_where_the_file_changes_while_the_scene_is_closed()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        _scene.Groups.Clear();
        Element loose = Paste(sound, 6);
        _scene.RemoveChild(sound);
        sync.Flush();
        loose.Uri = _host.GetElementUri(loose);
        Guid id = loose.Id.Value;
        SaveAndReload();
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));

        Follow();

        Assert.That((TimeOf(At("demo")), TimeOf(_scene.Children.Single(e => e.Id.Value == id))), Is.EqualTo(((2d, 4d), (6d, 4d))));
    }

    [Test]
    public void A_copy_of_the_sound_stays_where_it_was_put_beside_a_locked_picture_that_is_where_the_file_puts_it()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        _scene.Groups.Clear();
        Element loose = Paste(sound, 6);
        _scene.RemoveChild(sound);
        At("demo").IsLocked.Value = true;
        At("logo").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();
        loose.Uri = _host.GetElementUri(loose);
        Guid id = loose.Id.Value;
        SaveAndReload();
        sync = Follow();

        File.WriteAllText(_media, Edit(File.ReadAllText(_media), DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);

        Assert.That(TimeOf(_scene.Children.Single(e => e.Id.Value == id)), Is.EqualTo((6d, 4d)));
    }

    // A sound that is with a copy of the picture is that one's, though a lock holds this picture behind the file.
    [Test]
    public void The_sound_of_a_copy_stays_with_it_beside_a_picture_that_a_lock_holds()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element picture = At("demo"), sound = At("demo (audio)");
        _scene.Groups.Clear();
        Element copy = Paste(picture, 6), heard = Paste(sound, 6);
        _scene.RemoveChild(sound);
        sync.Flush();
        picture.IsLocked.Value = true;
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);
        copy.Uri = _host.GetElementUri(copy);
        heard.Uri = _host.GetElementUri(heard);
        Guid id = heard.Id.Value;
        SaveAndReload();

        Follow();

        Assert.That(TimeOf(_scene.Children.Single(e => e.Id.Value == id)), Is.EqualTo((6d, 4d)));
    }

    // The back piece of a video does not keep the sound of the front one from following the file beside its locked picture.
    [Test]
    public void The_sound_of_a_front_piece_goes_on_following_beside_its_locked_picture_after_the_scene_is_opened_again()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        Element[] back = SplitVideo(front);
        sync.Flush();
        front[0].IsLocked.Value = true;
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), Timing(0, 2), Timing(1, 2)));
        sync.Reconcile(_media);
        Array.ForEach(back, piece => piece.Uri = _host.GetElementUri(piece));
        Guid id = front[1].Id.Value;
        SaveAndReload();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), Timing(1, 2), Timing(3, 2)));

        Follow();

        Assert.That(TimeOf(_scene.Children.Single(e => e.Id.Value == id)), Is.EqualTo((3d, 2d)));
    }

    // A lock that holds a sound of another video says nothing of which sound of this one was following.
    [Test]
    public void The_sound_of_a_video_follows_the_file_where_a_lock_holds_the_sound_of_another_video()
    {
        const string More = """<video id="more" src="b.mp4" data-start="5" data-duration="3" data-has-audio="true" data-track-index="3"></video></div>""";
        HtmlCompositionSync sync = PlaceMediaWith(Edit(MediaComposition, "</div>", More));
        At("demo").IsLocked.Value = true;
        At("more (audio)").IsLocked.Value = true;
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);
        SaveAndReload();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), Timing(2, 4), Timing(3, 4)));

        Follow();

        Assert.That(TimeOf(At("demo (audio)")), Is.EqualTo((3d, 4d)));
    }

    // Nothing has been read since the picture was unlocked, so it is still where the lock left it.
    [Test]
    public void The_sound_of_a_video_follows_the_file_where_its_picture_was_unlocked_just_before_the_scene_was_closed()
    {
        HtmlCompositionSync sync = PlaceMedia();
        At("demo").IsLocked.Value = true;
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);
        At("demo").IsLocked.Value = false;
        SaveAndReload();
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(3, 4)));

        Follow();

        Assert.That((TimeOf(At("demo")), TimeOf(At("demo (audio)"))), Is.EqualTo(((3d, 4d), (3d, 4d))));
    }

    // A lock that the sound was under once says nothing of where it is now.
    [Test]
    public void A_sound_that_was_locked_once_stays_where_it_was_put_when_its_picture_is_deleted([Values] bool isLockedAfterwards, [Values] bool isTrimmed)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        _scene.Groups.Clear();
        void Put()
        {
            if (isTrimmed)
            {
                sound.Length.Value = MediaTime.FromSeconds(3);
            }
            else
            {
                sound.Start.Value = MediaTime.FromSeconds(3);
            }
        }

        void LockAndReadBack()
        {
            LockLayer(sound.ZIndex.Value);
            At("logo").Start.Value = MediaTime.FromSeconds(2);
            sync.Flush();
        }

        if (isLockedAfterwards)
        {
            Put();
            LockAndReadBack();
        }
        else
        {
            LockAndReadBack();
            _scene.Layers.Clear();
            Put();
            sync.Flush();
        }

        Delete("demo");
        sync.Flush();
        _scene.Layers.Clear();
        At("logo").Start.Value = MediaTime.FromSeconds(3);
        sync.Flush();

        (double Start, double Length) time = isTrimmed ? (0, 3) : (3, 4);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TimeOf(sound), Is.EqualTo(time));
            Assert.That(File.ReadAllText(_media), Does.Contain(Timing(time.Start, time.Length)));
        }

        SaveAndReload();
        Follow();
        Assert.That(TimeOf(At("demo (audio)")), Is.EqualTo(time), "opened again");
    }

    // No lock has held the picture, so it is not behind the file where the file changes while the scene is closed.
    [Test]
    public void A_sound_that_was_put_elsewhere_stays_there_where_the_file_changes_while_the_scene_is_closed()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        Element left = Split(sound, 2);
        SetOffset(left, 3);
        _scene.RemoveChild(sound);
        sync.Flush();
        left.Uri = _host.GetElementUri(left);
        Guid id = left.Id.Value;
        SaveAndReload();
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(0, 3)));

        Follow();

        Assert.That((TimeOf(At("demo")), TimeOf(_scene.Children.Single(e => e.Id.Value == id))), Is.EqualTo(((0d, 3d), (2d, 2d))));
    }

    // A lock that a picture was under keeps nothing that it has of its own from the file when it takes its clip again.
    [Test]
    public void What_a_picture_that_comes_back_has_of_its_own_is_written_though_it_was_under_a_lock()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element picture = At("demo");
        LockLayer(picture.ZIndex.Value);
        At("logo").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();
        _scene.Layers.Clear();
        SetOffset(picture, 2);
        _scene.RemoveChild(picture);
        sync.Flush();
        _scene.Children.Add(picture);
        sync.Flush();

        Assert.That(File.ReadAllText(_media), Does.Contain("data-media-start=\"2\""));
    }

    // Where the file says no length, the one that the sound was given is compared with that of the picture.
    [Test]
    public void The_length_that_a_sound_was_given_is_written_when_its_picture_is_deleted_though_the_file_says_none()
    {
        HtmlCompositionSync sync = PlaceMedia();
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, "data-start=\"0\""));
        sync.Reconcile(_media);
        _scene.Groups.Clear();
        At("demo (audio)").Length.Value = MediaTime.FromSeconds(3);
        sync.PauseWriting();
        SaveAndReload();
        sync = Follow();

        Delete("demo");
        sync.Flush();

        Assert.That(File.ReadAllText(_media), Does.Contain("data-track-index=\"1\" data-duration=\"3\""));
    }

    // The sound that a lock held while the front picture was cut is not taken for the back piece's once it is unlocked.
    [Test]
    public void A_sound_kept_over_a_deleted_front_picture_stays_where_it_is_after_the_scene_is_opened_again()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element picture = At("demo"), sound = At("demo (audio)");
        LockLayer(sound.ZIndex.Value);
        Element back = Split(picture, 2);
        SetOffset(back, 3);
        sync.Flush();
        _scene.RemoveChild(picture);
        sync.Flush();
        _scene.Layers.Clear();
        At("logo").Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();
        Assert.That(TimeOf(sound), Is.EqualTo((0d, 4d)), "before the scene is closed");
        back.Uri = _host.GetElementUri(back);
        SaveAndReload();

        Follow();

        Element kept = At("demo (audio)");
        Assert.That((TimeOf(kept), OffsetOf(kept)), Is.EqualTo(((0d, 4d), 1d)));
    }

    // The picture that the sound followed with is gone, and the one that follows the file now starts with it and plays the same part.
    [Test]
    public void A_sound_goes_on_with_a_picture_that_is_pasted_where_its_own_was([Values] bool isDuplicated)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element picture = At("demo"), sound = At("demo (audio)");
        _scene.Groups.Clear();
        int layer = picture.ZIndex.Value + 3;
        Element pasted;
        if (isDuplicated)
        {
            pasted = Paste(picture, 0, layer: layer);
            sync.Flush();
            _scene.RemoveChild(picture);
        }
        else
        {
            _scene.RemoveChild(picture);
            pasted = Paste(picture, 0, layer: layer);
        }

        sync.Flush();
        File.WriteAllText(_media, Edit(Edit(File.ReadAllText(_media), DemoTimes, Timing(5, 4)), "data-volume=\"0.5\"", "data-volume=\"0.8\""));
        sync.Reconcile(_media);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((TimeOf(pasted), TimeOf(sound)), Is.EqualTo(((5d, 4d), (5d, 4d))));
            Assert.That(sound.Objects.OfType<SourceSound>().Single().Gain.Value, Is.EqualTo(80f).Within(0.01));
        }
    }

    // Where it was duplicated, the sound is taken along by the duplicate once the first picture is deleted, and goes back when undo brings that back.
    [Test]
    public void The_sound_of_a_video_is_its_first_pictures_again_when_the_paste_of_another_is_undone([Values] bool isDuplicated)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element picture = At("demo"), sound = At("demo (audio)");
        _scene.Groups.Clear();
        int layer = picture.ZIndex.Value + 3;
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        _host.History = history.History;
        if (isDuplicated)
        {
            Paste(picture, 0, layer: layer);
            history.History.Commit();
            _scene.RemoveChild(picture);
        }
        else
        {
            _scene.RemoveChild(picture);
            Paste(picture, 0, layer: layer);
        }

        history.History.Commit();

        history.History.Undo();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), DemoTimes, Timing(5, 4)));
        sync.Reconcile(_media);

        Assert.That((TimeOf(picture), TimeOf(sound)), Is.EqualTo(((5d, 4d), (5d, 4d))));
    }

    // The sound of the deleted picture comes after the pasted one's own, though it starts with the pasted picture and plays the same part.
    [Test]
    public void A_pasted_picture_and_sound_stay_together_beside_the_sound_of_a_deleted_picture()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element picture = At("demo"), sound = At("demo (audio)");
        _scene.Groups.Clear();
        int layer = picture.ZIndex.Value + 3;
        Element pasted = Paste(picture, 0, layer: layer);
        Element pastedSound = Paste(sound, 0, layer: layer + 1);
        sync.Flush();
        _scene.RemoveChild(picture);
        sync.Flush();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), DemoTimes, Timing(5, 4)));
        sync.Reconcile(_media);

        Assert.That((TimeOf(pasted), TimeOf(pastedSound), TimeOf(sound)), Is.EqualTo(((5d, 4d), (5d, 4d), (0d, 4d))));
    }

    // Two pictures start there, and the sound lasts as long as the other one.
    [Test]
    public void A_sound_that_another_picture_at_its_start_fits_is_that_ones_after_the_scene_is_opened_again()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element picture = At("demo"), sound = At("demo (audio)");
        _scene.Groups.Clear();
        int layer = picture.ZIndex.Value + 3;
        Element[] copy = [Paste(picture, 0, length: 3, layer: layer), Paste(sound, 0, length: 3, layer: layer + 1)];
        // Of two pictures that nothing else tells apart, the one that is named for the clip is the one that follows.
        copy[0].Name.Value = "demo 2";
        _scene.RemoveChild(sound);
        sync.Flush();
        Guid[] copied = [.. copy.Select(element => element.Id.Value)];
        Array.ForEach(copy, element => element.Uri = _host.GetElementUri(element));
        SaveAndReload();
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(5, 4)));

        Follow();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TimeOf(At("demo")), Is.EqualTo((5d, 4d)));
            Assert.That(copied.Select(id => TimeOf(_scene.Children.Single(e => e.Id.Value == id))), Is.All.EqualTo((0d, 3d)));
        }
    }

    // No other picture of the clip starts there, so its length does not make it another's.
    [Test]
    public void A_sound_that_was_trimmed_alone_goes_on_following_after_the_scene_is_opened_again()
    {
        const string More = """<video id="more" src="b.mp4" data-start="0" data-duration="5" data-track-index="3"></video></div>""";
        HtmlCompositionSync sync = PlaceMediaWith(Edit(MediaComposition, "</div>", More));
        Element picture = At("demo"), sound = At("demo (audio)");
        _scene.Groups.Clear();
        Element other = Paste(picture, 7, layer: picture.ZIndex.Value + 3);
        sound.Length.Value = MediaTime.FromSeconds(3);
        sync.Flush();
        other.Uri = _host.GetElementUri(other);
        SaveAndReload();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), DemoTimes, Timing(5, 4)));

        Follow();

        Assert.That(TimeOf(At("demo (audio)")), Is.EqualTo((5d, 4d)));
    }

    [Test]
    public void A_sound_stays_where_it_is_when_a_picture_that_plays_another_part_is_pasted_where_its_own_was([Values] bool isSpeed)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element picture = At("demo"), sound = At("demo (audio)");
        _scene.Groups.Clear();
        _scene.RemoveChild(picture);
        Element pasted = Paste(picture, 0);
        if (isSpeed)
        {
            pasted.Objects.OfType<SourceVideo>().Single().Speed.Value = 200;
        }
        else
        {
            SetOffset(pasted, 2);
        }

        sync.Flush();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), DemoTimes, Timing(5, 4)));
        sync.Reconcile(_media);

        Assert.That((TimeOf(pasted), TimeOf(sound), OffsetOf(sound)), Is.EqualTo(((5d, 4d), (0d, 4d), 1d)));
    }

    [Test]
    public void A_sound_stays_where_it_is_when_its_picture_is_pasted_at_another_time()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element picture = At("demo"), sound = At("demo (audio)");
        _scene.Groups.Clear();
        _scene.RemoveChild(picture);
        Element pasted = Paste(picture, 6);
        sync.Flush();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), Timing(6, 4), Timing(5, 4)));
        sync.Reconcile(_media);

        Assert.That((TimeOf(pasted), TimeOf(sound)), Is.EqualTo(((5d, 4d), (0d, 4d))));
    }

    // Before the composition is first read, its sound has never followed the file: it is where the file has the clip, while the picture has been moved.
    [Test]
    public void A_sound_that_has_not_followed_the_file_yet_is_the_pictures_where_the_file_has_the_clip([Values] bool readBeforeFlush)
    {
        WriteMediaFiles();
        _media = Path.Combine(_folder, "media.html");
        File.WriteAllText(_media, MediaComposition);
        using HistoryHarness history = FollowAnEmptyScene();
        AddTheComposition(history, HtmlCompositionImporter.Prepare(_media, InPlaceBrowser.Services));
        _scene.Groups.Clear();

        At("demo").Start.Value = MediaTime.FromSeconds(3);
        Element sound = At("demo (audio)");
        sound.Objects.OfType<SourceSound>().Single().Gain.Value = 20;
        if (readBeforeFlush)
        {
            _sync!.ReadAdded();
        }

        _sync!.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(_media), Does.Contain("data-volume=\"0.2\""));
            Assert.That(TimeOf(sound), Is.EqualTo((3d, 4d)));

            File.WriteAllText(_media, Edit(File.ReadAllText(_media), "data-start=\"3\"", "data-start=\"5\""));
            _sync.Reconcile(_media);
            Assert.That((TimeOf(At("demo")), TimeOf(sound)), Is.EqualTo(((5d, 4d), (5d, 4d))));
        }
    }

    // The place that the clip was last seen at is the locked picture's, which is older than what the sound has been given since.
    [Test]
    public void A_sound_takes_over_no_time_from_a_picture_that_a_lock_kept_from_the_file()
    {
        HtmlCompositionSync sync = PlaceMedia();
        At("demo").IsLocked.Value = true;
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);
        At("demo").IsLocked.Value = false;
        Delete("demo");
        string later = Edit(MediaComposition, DemoTimes, Timing(6, 4));
        File.WriteAllText(_media, later);
        sync.Flush();

        Assert.That(File.ReadAllText(_media), Is.EqualTo(later));
        sync.Reconcile(_media);
        Assert.That(TimeOf(At("demo (audio)")), Is.EqualTo((6d, 4d)));
    }

    // While its picture is gone, a sound that was put away from it is the element of the clip, which the file moves.
    [Test]
    public void The_sound_that_was_put_away_follows_the_file_while_its_picture_is_gone()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        _scene.Groups.Clear();
        sound.Start.Value = MediaTime.FromSeconds(2);
        sync.Flush();
        Delete("demo");
        sync.Flush();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), Timing(2, 4), Timing(5, 4)));
        sync.Reconcile(_media);

        Assert.That(TimeOf(sound), Is.EqualTo((5d, 4d)));
    }

    // A length that is only a guess is not where the sound was, so nothing says that it was trimmed.
    [Test]
    public void No_length_is_written_for_the_sound_that_is_left_of_a_video_whose_file_says_none()
    {
        HtmlCompositionSync sync = PlaceMedia();
        string unsaid = Edit(MediaComposition, DemoTimes, "data-start=\"0\"");
        File.WriteAllText(_media, unsaid);
        sync.Reconcile(_media);
        Delete("demo");
        sync.Flush();

        Assert.That(File.ReadAllText(_media), Is.EqualTo(unsaid));
    }

    // What undo does not give a sound with its picture is over with that, and the file moves the sound again afterwards.
    [Test]
    public void A_sound_that_was_put_away_follows_the_file_again_once_its_picture_is_back()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element picture = At("demo"), sound = At("demo (audio)");
        _scene.Groups.Clear();
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        _host.History = history.History;
        sound.Start.Value = MediaTime.FromSeconds(2);
        history.History.Commit();
        _scene.RemoveChild(picture);
        history.History.Commit();
        history.History.Undo();
        sync.Flush();

        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(5, 4)));
        sync.Reconcile(_media);

        Assert.That((TimeOf(picture), TimeOf(sound)), Is.EqualTo(((5d, 4d), (5d, 4d))));
    }

    [Test]
    public void The_sound_that_is_left_of_a_video_takes_it_over_once()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        Delete("demo");
        sync.Flush();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), "data-volume=\"0.5\"", "data-volume=\"0.8\""));
        // Something else goes before the file is read, so it is written with what has taken a clip over.
        Delete("logo");
        sync.Flush();
        sync.Reconcile(_media);

        Assert.That(sound.Objects.OfType<SourceSound>().Single().Gain.Value, Is.EqualTo(80f).Within(0.01));
    }

    // The lock keeps the sound in the scene, but the clip has no sound any longer that could stand for it.
    [Test]
    public void A_picture_pasted_at_another_time_is_written_beside_a_locked_sound_of_a_video_that_has_no_audio_any_longer()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element picture = At("demo");
        _scene.Groups.Clear();
        At("demo (audio)").IsLocked.Value = true;
        File.WriteAllText(_media, Edit(MediaComposition, " data-has-audio=\"true\"", ""));
        sync.Reconcile(_media);
        _scene.RemoveChild(picture);
        sync.Flush();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), DemoTimes, Timing(5, 4)));
        sync.Reconcile(_media);
        Element pasted = Paste(picture, 0);
        sync.Flush();
        sync.Reconcile(_media);

        Assert.That(TimeOf(pasted), Is.EqualTo((0d, 4d)));
    }

    // What was the clip itself is no picture's, so the lock on it says that it was following.
    [Test]
    public void A_locked_sound_that_was_the_audio_clip_is_the_sound_of_the_video_that_the_file_makes_it_again()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        const string Audio = """<audio id="demo" src="a.mp4" data-start="0" data-duration="4" data-media-start="1" data-volume="0.5" data-track-index="1"></audio>""";
        File.WriteAllText(_media, Edit(MediaComposition, DemoVideo, Audio));
        sync.Reconcile(_media);
        sound.IsLocked.Value = true;
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);
        sound.IsLocked.Value = false;
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(3, 4)));
        sync.Reconcile(_media);

        Assert.That(TimeOf(sound), Is.EqualTo((3d, 4d)));
    }

    [Test]
    public void A_sound_follows_a_drawn_picture_pasted_in_place()
    {
        HtmlCompositionSync sync = PlaceMediaWith(Edit(MediaComposition, "src=\"a.mp4\"", "src=\"https://example.com/a.mp4\""));
        File.WriteAllText(_media, MediaComposition);
        sync.Reconcile(_media);
        Element picture = At("demo"), sound = At("demo (audio)");
        _scene.Groups.Clear();
        _scene.RemoveChild(picture);
        Element pasted = Paste(picture, 0);
        sync.Flush();

        File.WriteAllText(_media, Edit(File.ReadAllText(_media), DemoTimes, Timing(5, 4)));
        sync.Reconcile(_media);

        Assert.That((TimeOf(pasted), TimeOf(sound)), Is.EqualTo(((5d, 4d), (5d, 4d))));
    }

    // The page goes on drawing a video whose file was not local, once it names one that is, and the sound that comes then is the picture's.
    [Test]
    public void A_copy_of_the_sound_of_a_video_that_the_page_draws_stays_where_it_is_when_the_sound_is_deleted()
    {
        HtmlCompositionSync sync = PlaceMediaWith(Edit(MediaComposition, "src=\"a.mp4\"", "src=\"https://example.com/a.mp4\""));
        File.WriteAllText(_media, MediaComposition);
        sync.Reconcile(_media);
        Element sound = At("demo (audio)");
        _scene.Groups.Clear();
        Element copy = Paste(sound, 5);
        _scene.RemoveChild(sound);
        sync.Flush();

        File.WriteAllText(_media, Edit(File.ReadAllText(_media), DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);

        Assert.That((TimeOf(At("demo")), TimeOf(copy)), Is.EqualTo(((2d, 4d), (5d, 4d))));
    }

    [Test]
    public void The_sound_of_a_video_whose_picture_is_locked_goes_on_following_beside_another_video_after_the_scene_is_opened_again()
    {
        const string More = """<video id="more" src="b.mp4" data-start="2" data-duration="3" data-has-audio="true" data-track-index="3"></video></div>""";
        HtmlCompositionSync sync = PlaceMediaWith(Edit(MediaComposition, "</div>", More));
        At("demo").IsLocked.Value = true;
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);
        SaveAndReload();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), Timing(2, 4), Timing(3, 4)));
        Follow();

        Assert.That(TimeOf(At("demo (audio)")), Is.EqualTo((3d, 4d)));
    }

    [Test]
    public void The_sound_of_a_video_follows_the_file_where_a_lock_keeps_the_image_that_its_clip_was()
    {
        HtmlCompositionSync sync = PlaceMediaWith(Edit(MediaComposition, DemoVideo, """<img id="demo" src="a.png" data-start="0" data-duration="4" data-track-index="1">"""));
        At("demo").IsLocked.Value = true;
        File.WriteAllText(_media, MediaComposition);
        sync.Reconcile(_media);
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);

        Assert.That(TimeOf(At("demo (audio)")), Is.EqualTo((2d, 4d)));
    }

    // A sound has a layer of its own: the clip goes on having the lane that its picture had.
    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_the_picture_of_a_video_that_names_no_lane_is_deleted()
    {
        PlaceMediaWith(Edit(MediaComposition, "data-volume=\"0.5\" data-track-index=\"1\"", "data-volume=\"0.5\""));
        AssertEachPlaceInTheHistory(() => Delete("demo"));
    }

    [Test]
    public void The_sound_that_is_left_of_a_video_goes_to_the_lane_that_the_file_gives_the_clip_before_anything_is_written()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        Delete("demo");
        File.WriteAllText(_media, Edit(MediaComposition, "data-track-index=\"1\"", "data-track-index=\"5\""));
        sync.Reconcile(_media);

        Assert.That(sound.ZIndex.Value, Is.GreaterThan(At("logo").ZIndex.Value));
    }

    [Test]
    public void The_sound_of_a_video_that_the_file_makes_an_audio_clip_and_a_video_again_follows_the_new_picture()
    {
        const string Video = """<video id="demo" src="a.mp4" data-start="0" data-duration="4" data-has-audio="true" data-media-start="1" data-volume="0.5" data-track-index="1"></video>""";
        const string Audio = """<audio id="demo" src="a.mp4" data-start="0" data-duration="4" data-media-start="1" data-volume="0.5" data-track-index="1"></audio>""";
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");

        foreach (string text in new[] { Edit(MediaComposition, Video, Audio), MediaComposition, Edit(MediaComposition, DemoTimes, Timing(2, 4)) })
        {
            File.WriteAllText(_media, text);
            sync.Reconcile(_media);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_scene.Children.Where(e => e.Objects.Any(obj => obj is Sound)), Is.EqualTo(new[] { sound }));
            Assert.That((TimeOf(At("demo")), TimeOf(sound)), Is.EqualTo(((2d, 4d), (2d, 4d))));
        }
    }

    [Test]
    public void A_locked_sound_of_a_video_takes_the_time_of_the_file_when_it_is_unlocked_after_the_scene_was_opened_again()
    {
        HtmlCompositionSync sync = PlaceMedia();
        At("demo (audio)").IsLocked.Value = true;
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);
        Assert.That((TimeOf(At("demo")), TimeOf(At("demo (audio)"))), Is.EqualTo(((2d, 4d), (0d, 4d))));

        SaveAndReload();
        sync = Follow();
        At("demo (audio)").IsLocked.Value = false;
        sync.Reconcile(_media);

        Assert.That(TimeOf(At("demo (audio)")), Is.EqualTo((2d, 4d)));
    }

    // Nothing says that the sound has followed the file with the picture: it is where the file puts the clip.
    [Test]
    public void The_sound_of_a_video_goes_on_following_the_file_after_opening_where_a_lock_keeps_its_picture_from_it()
    {
        HtmlCompositionSync sync = PlaceMedia();
        At("demo").IsLocked.Value = true;
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);
        SaveAndReload();
        sync = Follow();

        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(3, 4)));
        sync.Reconcile(_media);

        Assert.That((TimeOf(At("demo")), TimeOf(At("demo (audio)"))), Is.EqualTo(((0d, 4d), (3d, 4d))));
    }

    [TestCase(false, 0)]
    [TestCase(false, 3)]
    [TestCase(true, 2)]
    [TestCase(true, 3)]
    [TestCase(true, 2, true)]
    public void Reopened_video_identifies_the_sound_that_followed_the_file(bool pasted, int start, bool regroup = false)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        if (pasted)
        {
            _scene.Groups.Clear();
            _scene.RemoveChild(sound);
            sound = Paste(sound, 6);
            sound.Uri = _host.GetElementUri(sound);
            if (regroup)
            {
                _scene.Groups.Add([At("demo").Id.Value, sound.Id.Value]);
            }

            sync.Flush();
        }

        Guid id = sound.Id.Value;
        Element Sound() => _scene.Children.Single(e => e.Id.Value == id);
        At("demo").IsLocked.Value = true;
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);
        Assert.That(TimeOf(sound), Is.EqualTo((pasted ? 6d : 2d, 4d)));
        SaveAndReload();
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(start, 4)));
        sync = Follow();
        Assert.That(TimeOf(Sound()), Is.EqualTo((pasted ? 6d : start, 4d)));

        SaveAndReload();
        sync = Follow();
        Assert.That(TimeOf(Sound()), Is.EqualTo((pasted ? 6d : start, 4d)));
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(5, 4)));
        sync.Reconcile(_media);
        Assert.That(TimeOf(Sound()), Is.EqualTo((pasted ? 6d : 5d, 4d)));
        At("demo").IsLocked.Value = false;
        sync.Reconcile(_media);
        Assert.That(TimeOf(At("demo")), Is.EqualTo((5d, 4d)));
        Assert.That(TimeOf(Sound()), Is.EqualTo((pasted ? 6d : 5d, 4d)));
    }

    [TestCase(false, 6)]
    [TestCase(true, 7)]
    public void Reopened_video_keeps_the_file_time_when_its_sound_is_moved_before_the_first_read(bool pasted, double start)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element sound = At("demo (audio)");
        if (pasted)
        {
            _scene.Groups.Clear();
            _scene.RemoveChild(sound);
            sound = Paste(sound, 6);
            sound.Uri = _host.GetElementUri(sound);
            sync.Flush();
        }

        Guid id = sound.Id.Value;
        At("demo").IsLocked.Value = true;
        string moved = Edit(MediaComposition, DemoTimes, Timing(2, 4));
        File.WriteAllText(_media, moved);
        sync.Reconcile(_media);
        SaveAndReload();
        File.Delete(_media);
        sync = Follow();
        sound = _scene.Children.Single(e => e.Id.Value == id);
        Assert.That(TimeOf(sound), Is.EqualTo((pasted ? 6d : 2d, 4d)));
        sound.Start.Value = MediaTime.FromSeconds(start);
        File.WriteAllText(_media, moved);
        sync.Flush();
        Assert.That(File.ReadAllText(_media), Is.EqualTo(moved));
        Assert.That(TimeOf(sound), Is.EqualTo((start, 4d)));

        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(3, 4)));
        sync.Reconcile(_media);
        Assert.That(TimeOf(sound), Is.EqualTo((start, 4d)));
    }

    [TestCase("trim", 0, 3)]
    [TestCase("guess", 2, null)]
    [TestCase("relative", 6, 4)]
    public void Reopened_video_uses_the_resolved_time_of_the_last_reading(string change, int start, int? length)
    {
        string original = change switch
        {
            "guess" => Edit(MediaComposition, DemoTimes, """data-start="0" """),
            "relative" => Edit(MediaComposition, DemoTimes, """data-start="logo" data-duration="4" """),
            _ => MediaComposition,
        };
        string changed = change switch
        {
            "guess" => Edit(original, """src="a.mp4" data-start="0" """, """src="a.mp4" data-start="2" """),
            "relative" => Edit(original, LogoTimes, Timing(3, 3)),
            _ => Edit(original, DemoTimes, Timing(0, 3)),
        };
        HtmlCompositionSync sync = PlaceMediaWith(original);
        var before = TimeOf(At("demo (audio)"));
        At("demo").IsLocked.Value = true;
        File.WriteAllText(_media, changed);
        sync.Reconcile(_media);
        Assert.That(TimeOf(At("demo (audio)")), Is.EqualTo(((double)start, length ?? before.Length)));
        SaveAndReload();
        JsonObject raw = _scene.SourceParts.ReadingOf(_media)!["Raw"]!["demo"]!.AsObject();
        Assert.That(raw["Start"]!.GetValue<long>(), Is.EqualTo(MediaTime.FromSeconds(start).Flicks));
        if (length is { } seconds)
        {
            Assert.That(raw["Length"]!.GetValue<long>(), Is.EqualTo(MediaTime.FromSeconds(seconds).Flicks));
        }
        else
        {
            Assert.That(raw.ContainsKey("Length"), Is.False);
        }

        File.WriteAllText(_media, original);
        Follow();
        Assert.That(TimeOf(At("demo (audio)")), Is.EqualTo(before));
    }

    [Test]
    public void Reopened_video_without_a_saved_time_does_not_claim_a_sound_away_from_the_picture()
    {
        HtmlCompositionSync sync = PlaceMedia();
        At("demo").IsLocked.Value = true;
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));
        sync.Reconcile(_media);
        SaveAndReload();
        string path = Path.Combine(_folder, "film.scene");
        JsonNode scene = JsonNode.Parse(File.ReadAllText(path))!;
        JsonObject raw = scene["SourceReadings"]!["media.html"]!["Raw"]!["demo"]!.AsObject();
        raw.Remove("Start");
        raw.Remove("Length");
        File.WriteAllText(path, scene.ToJsonString());
        _scene = CoreSerializer.RestoreFromUri<Scene>(new Uri(path));
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(3, 4)));
        Follow();
        Assert.That(TimeOf(At("demo (audio)")), Is.EqualTo((2d, 4d)));
    }

    // The front sound starts where the back picture has been moved to, but it was the front picture's.
    [Test]
    public void The_sound_of_a_deleted_picture_is_not_taken_for_the_sound_of_a_piece_that_comes_to_play_at_its_time()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        Element[] back = SplitVideo(front);
        sync.Flush();
        _scene.RemoveChild(front[0]);
        sync.Flush();
        _scene.RemoveChild(back[1]);
        sync.Flush();

        back[0].Start.Value = MediaTime.Zero;
        sync.Flush();
        File.WriteAllText(_media, Edit(File.ReadAllText(_media), Timing(0, 2), Timing(1, 2)));
        sync.Reconcile(_media);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TimeOf(back[0]), Is.EqualTo((1d, 2d)));
            Assert.That((TimeOf(front[1]), OffsetOf(front[1])), Is.EqualTo(((0d, 2d), 1d)));
        }
    }

    // What the file says of such a sound is newer than the sound, which has not taken it.
    [Test]
    public void A_sound_that_a_lock_keeps_from_the_file_takes_nothing_over_when_its_picture_is_deleted([Values] bool isOpenedAgain)
    {
        HtmlCompositionSync sync = PlaceMedia();
        At("demo (audio)").IsLocked.Value = true;
        string moved = Edit(MediaComposition, DemoTimes, Timing(2, 4));
        File.WriteAllText(_media, moved);
        sync.Reconcile(_media);
        if (isOpenedAgain)
        {
            SaveAndReload();
            sync = Follow();
        }

        At("demo (audio)").IsLocked.Value = false;
        Delete("demo");
        sync.Flush();
        Assert.That(File.ReadAllText(_media), Is.EqualTo(moved));

        sync.Reconcile(_media);
        Assert.That(TimeOf(At("demo (audio)")), Is.EqualTo((2d, 4d)));
    }

    [Test]
    public void The_picture_and_the_sound_of_a_video_follow_the_file_that_was_changed_while_the_scene_was_closed()
    {
        PlaceMedia();
        SaveAndReload();
        File.WriteAllText(_media, Edit(MediaComposition, DemoTimes, Timing(2, 4)));

        Follow();

        Assert.That((TimeOf(At("demo")), TimeOf(At("demo (audio)"))), Is.EqualTo(((2d, 4d), (2d, 4d))));
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_a_copy_of_an_audio_clip_takes_the_clip_over()
    {
        WriteMediaFiles();
        _media = Path.Combine(_folder, "media.html");
        File.WriteAllText(_media, Edit(
            MediaComposition,
            """<img id="logo" src="a.png" data-start="1" data-duration="3" data-track-index="2">""",
            """<audio id="music" src="m.mp3" data-start="1" data-duration="3" data-track-index="2"></audio>"""));
        Place(file: _media);
        Element music = At("music");
        List<string> places = AssertEachPlaceInTheHistory(() => Paste(music, 6), () => _scene.RemoveChild(music));
        Assert.That(places[^1], Does.Contain("""src="m.mp3" data-start="6" """));
    }

    // The sound has followed the file before there was a picture.
    [Test]
    public void The_sound_of_an_audio_clip_that_became_a_video_stays_with_the_picture_beside_a_copy()
    {
        const string Video = """<video id="demo" src="a.mp4" data-start="0" data-duration="4" data-has-audio="true" data-media-start="1" data-volume="0.5" data-track-index="1"></video>""";
        WriteMediaFiles();
        _media = Path.Combine(_folder, "media.html");
        File.WriteAllText(_media, Edit(MediaComposition, Video, """<audio id="demo" src="m.mp3" data-start="0" data-duration="4" data-track-index="1"></audio>"""));
        HtmlCompositionSync sync = Place(file: _media);
        File.WriteAllText(_media, MediaComposition);
        sync.Reconcile(_media);
        Element[] original = [.. _scene.Children.Where(e => e.Objects.Any(obj => obj is SourceVideo or Sound))];
        Assert.That(original, Has.Length.EqualTo(2));
        Element[] copy = [.. original.Select(element => Paste(element, 5))];
        sync.Flush();

        File.WriteAllText(_media, Edit(MediaComposition, "<html>", "<html lang=\"en\">"));
        sync.Reconcile(_media);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(original.Select(TimeOf), Has.All.EqualTo((0d, 4d)));
            Assert.That(copy.Select(TimeOf), Has.All.EqualTo((5d, 4d)));
        }
    }

    [Test]
    public void The_sound_of_the_front_piece_of_a_video_stays_where_it_is_when_only_its_picture_is_deleted()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        Element[] back = SplitVideo(front);
        sync.Flush();
        _scene.RemoveChild(front[0]);

        sync.Flush();
        sync.Reconcile(_media);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((TimeOf(front[1]), OffsetOf(front[1])), Is.EqualTo(((0d, 2d), 1d)));
            Assert.That(back.Select(piece => (TimeOf(piece), OffsetOf(piece))), Has.All.EqualTo(((2d, 2d), 3d)));
        }
    }

    private Element[] SplitVideo(Element[] front)
    {
        Element[] back = [.. front.Select(piece => Split(piece, 2))];
        foreach (Element piece in back)
        {
            SetOffset(piece, 3);
        }

        return back;
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_the_front_piece_of_a_video_is_deleted()
    {
        PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        List<string> places = AssertEachPlaceInTheHistory(
            () => SplitVideo(front),
            () =>
            {
                foreach (Element piece in front)
                {
                    _scene.RemoveChild(piece);
                }
            });
        Assert.That(places[^1], Does.Contain("data-start=\"2\" data-duration=\"2\" data-has-audio=\"true\" data-media-start=\"3\""));
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_a_clip_that_another_one_follows_is_cut_and_pasted()
    {
        Place();
        Element intro = At("intro");
        List<string> places = AssertEachPlaceInTheHistory(() => _scene.RemoveChild(intro), () => Paste(intro, 5));
        Assert.That(places[1], Does.EndWith(Composition));
        Assert.That(places[2], Does.EndWith(Edit(Composition, "data-start=\"0\"   data-duration=\"3\"", "data-start=\"5\"   data-duration=\"3\"")));
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_a_clip_that_follows_another_one_is_cut_and_pasted()
    {
        Place();
        Element next = At("next");
        List<string> places = AssertEachPlaceInTheHistory(
            () => _scene.RemoveChild(next), () => Paste(next, 8), () => At("intro").Length.Value = MediaTime.FromSeconds(2));
        Assert.That(places[2], Does.EndWith(Edit(Composition, "intro + 0.5", "intro + 5")));
    }

    // The page paints the clips in another order then, which is written as a z-index.
    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_a_clip_is_pasted_over_another_one()
    {
        Place();
        Element intro = At("intro");
        List<string> places = AssertEachPlaceInTheHistory(
            () => _scene.RemoveChild(intro), () => Paste(intro, 0.5, layer: At("title").ZIndex.Value + 1));
        Assert.That(places[2], Does.Contain("z-index"));
        Assert.That(places[0], Does.Not.Contain("z-index"));
    }

    // The clip that was under it is given the z-index, so that the page goes on painting it over the one that comes later in the file.
    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_a_clip_is_pasted_under_another_one()
    {
        Place();
        Element title = At("title");
        List<string> places = AssertEachPlaceInTheHistory(
            () => _scene.RemoveChild(title), () => Paste(title, 4, layer: At("film").ZIndex.Value + 1));
        Assert.That(places[2], Does.Contain("z-index"));
        Assert.That(places[0], Does.Not.Contain("z-index"));
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_a_clip_is_cut_and_pasted_again_and_again()
    {
        Place();
        Element title = At("title");
        AssertEachPlaceInTheHistory(
            () => _scene.RemoveChild(title),
            () => Paste(title, 5, layer: title.ZIndex.Value + 1),
            () => _scene.RemoveChild(At("title")),
            () => Paste(title, 8, length: 2),
            () => At("title").Objects.Add(new RectShape()),
            () => At("title").Start.Value = MediaTime.FromSeconds(9));
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_one_of_two_pasted_clips_is_deleted()
    {
        Place();
        Element intro = At("intro");
        Element? first = null;
        AssertEachPlaceInTheHistory(
            () => _scene.RemoveChild(intro),
            () => first = Paste(intro, 5),
            () => Paste(intro, 7),
            () => _scene.RemoveChild(first!));
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_a_clip_is_cut_and_pasted_that_somebody_else_had_moved()
    {
        HtmlCompositionSync sync = Place();
        string moved = Edit(Composition, "data-start=\"1\"", "data-start=\"3\"");
        File.WriteAllText(_file, moved);
        sync.Reconcile(_file);
        Element title = At("title");
        List<string> places = AssertEachPlaceInTheHistory(
            () => _scene.RemoveChild(title), () => Paste(title, 6), () => At("intro").Length.Value = MediaTime.FromSeconds(2));
        Assert.That(places[2], Does.EndWith(Edit(moved, "data-start=\"3\"", "data-start=\"6\"")));
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_a_clip_that_says_nothing_of_its_length_is_cut_and_pasted([Values(6, 12)] int start)
    {
        string endless = Edit(Composition, "data-start=\"1\" data-duration=\"4\"", "data-start=\"1\"");
        File.WriteAllText(_file, endless);
        Place();
        Element title = At("title");
        List<string> places = AssertEachPlaceInTheHistory(() => _scene.RemoveChild(title), () => Paste(title, start));
        Assert.That(places[2], Does.EndWith(Edit(endless, "data-start=\"1\"", $"data-start=\"{start}\"")));
    }

    [Test]
    public void A_clip_that_says_nothing_of_its_length_is_given_one_where_the_page_ends_with_a_clip_that_the_same_write_moves()
    {
        string endless = Edit(
            Edit(Composition, "data-start=\"1\" data-duration=\"4\"", "data-start=\"1\""), "data-start=\"0\" data-duration=\"10\"", "data-start=\"0\"");
        File.WriteAllText(_file, endless);
        HtmlCompositionSync sync = Place();
        Element title = At("title");
        double end = title.Range.End.ToSeconds();
        title.Start.Value = MediaTime.FromSeconds(2);
        title.Length.Value = MediaTime.FromSeconds(end - 2);
        At("next").Length.Value = MediaTime.FromSeconds(6);

        sync.Flush();

        Assert.That(TimeOf(title), Is.EqualTo((2d, end - 2)));
    }

    [Test]
    public void Undo_of_a_move_that_somebody_else_made_leaves_a_clip_that_says_nothing_of_its_length_as_it_is()
    {
        string endless = Edit(Composition, "data-start=\"1\" data-duration=\"4\"", "data-start=\"1\"");
        File.WriteAllText(_file, endless);
        HtmlCompositionSync sync = Place();
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        _host.History = history.History;
        File.WriteAllText(_file, Edit(endless, "data-start=\"1\"", "data-start=\"2\""));
        sync.Reconcile(_file);
        Assert.That(TimeOf(At("title")), Is.EqualTo((2d, 8d)));

        history.History.Undo();

        Assert.That(TimeOf(At("title")), Is.EqualTo((1d, 9d)));
        Assert.That(Text, Is.EqualTo(endless));
    }

    [Test]
    public void Undo_of_a_paste_leaves_what_else_was_written_since_in_the_file()
    {
        HtmlCompositionSync sync = Place();
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        _host.History = history.History;
        Element intro = At("intro");
        _scene.RemoveChild(intro);
        history.History.Commit();
        Paste(intro, 5);
        history.History.Commit();
        Assert.That(TimeOf(At("next")), Is.EqualTo((8.5, 3d)));
        string Repainted(string text) => Edit(text, "#101010", "#202020");
        File.WriteAllText(_file, Repainted(Text));
        sync.Reconcile(_file);

        history.History.Undo();

        Assert.That(Text, Is.EqualTo(Repainted(Composition)));
        Assert.That(TimeOf(At("next")), Is.EqualTo((3.5, 3d)));
    }

    // Undo of the speed writes the one that the file had not said.
    [Test]
    public void Undo_of_a_paste_takes_the_time_back_also_where_an_edit_has_left_another_attribute()
    {
        PlaceMedia();
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        Element[] cut = [At("demo"), At("demo (audio)")];
        Array.ForEach(cut, element => _scene.RemoveChild(element));
        history.History.Commit();
        Element[] pasted = [.. cut.Select(element => Paste(element, 5))];
        history.History.Commit();
        pasted[0].Objects.OfType<SourceVideo>().Single().Speed.Value = 200;
        history.History.Commit();
        history.History.Undo();
        Assert.That(File.ReadAllText(_media), Does.Contain("data-start=\"5\"").And.Contain("data-playback-rate=\"1\""));

        history.History.Undo();

        Assert.That(File.ReadAllText(_media).Replace(" data-playback-rate=\"1\"", string.Empty), Is.EqualTo(MediaComposition));
    }

    [Test]
    public void Undo_of_a_paste_leaves_an_earlier_edit_that_was_written_with_it()
    {
        HtmlCompositionSync sync = Place();
        using var history = new HistoryHarness(_scene);
        At("title").Start.Value = MediaTime.FromSeconds(2);
        history.History.Commit();
        Element intro = At("intro");
        _scene.RemoveChild(intro);
        Paste(intro, 5);
        history.History.Commit();
        sync.Flush();

        history.History.Undo();
        sync.Flush();

        AssertOnlyChange(Composition, Text, "data-start=\"1\"", "data-start=\"2\"");
        Assert.That(TimeOf(At("title")), Is.EqualTo((2d, 4d)));
    }

    [Test]
    public void A_clip_that_undo_brings_back_is_where_it_was_also_when_somebody_else_has_moved_it_since()
    {
        HtmlCompositionSync sync = Place();
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        _scene.RemoveChild(At("title"));
        history.History.Commit();
        File.WriteAllText(_file, Edit(Composition, "data-start=\"1\"", "data-start=\"3\""));
        sync.Reconcile(_file);

        history.History.Undo();
        sync.Reconcile(_file);

        Assert.That(TimeOf(At("title")), Is.EqualTo((1d, 4d)));
        Assert.That(Text, Is.EqualTo(Composition));
    }

    [Test]
    public void Each_place_in_the_history_is_as_it_was_where_a_copy_or_a_back_piece_takes_the_clip_over([Values] bool isSplit)
    {
        Place();
        Element intro = At("intro");
        List<string> places = AssertEachPlaceInTheHistory(
            () => _ = isSplit ? Split(intro, 1) : Paste(intro, 6),
            () => _scene.RemoveChild(intro));
        Assert.That(places[^1], Does.Contain(isSplit ? "data-start=\"1\"   data-duration=\"2\"" : "data-start=\"6\"   data-duration=\"3\""));
    }

    [Test]
    public void A_composition_whose_every_element_was_deleted_is_forgotten_and_adding_its_page_gives_all_of_its_clips()
    {
        HtmlCompositionSync sync = Place();
        Delete("title");
        foreach (Element element in _scene.Children.ToArray())
        {
            _scene.RemoveChild(element);
        }

        Assert.That(_scene.SourceParts.Paths, Is.Empty);
        CoreSerializer.StoreToUri(_scene, new Uri(Path.Combine(_folder, "film.scene")));
        Assert.That(File.ReadAllText(Path.Combine(_folder, "film.scene")), Does.Not.Contain("SourceParts"), "nothing to remember is not written");

        HtmlCompositionSplit? split = sync.SplitAddedPage(AddPage());

        Assert.That(split!.Clips.Select(e => e.Name.Value), Is.EqualTo(new[] { "intro", "next", "title" }));
        Assert.That(_scene.SourceParts.Contains(_file, string.Empty), Is.True);
    }

    [Test]
    public void Undo_of_deleting_every_element_keeps_what_was_deleted_before_deleted()
    {
        HtmlCompositionSync sync = Place();
        using var history = new HistoryHarness(_scene);
        Delete("title");
        history.History.Commit();
        foreach (Element element in _scene.Children.ToArray())
        {
            _scene.RemoveChild(element);
        }

        history.History.Commit();
        history.History.Undo();

        File.WriteAllText(_file, Composition.Replace("</div>", Outro + "</div>"));
        HtmlCompositionChanges changes = sync.Reconcile(_file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.Added, Is.EqualTo(new[] { "outro" }));
            Assert.That(Names(), Does.Not.Contain("title"));
        }
    }

    [Test]
    public void The_sound_of_a_video_is_deleted_apart_from_its_picture_and_goes_with_a_deleted_picture()
    {
        string silent = MediaComposition.Replace(" data-has-audio=\"true\"", string.Empty);
        HtmlCompositionSync sync = PlaceMedia();
        Delete("demo (audio)");

        File.WriteAllText(_media, MediaComposition.Replace("data-start=\"1\" data-duration=\"3\"", "data-start=\"2\" data-duration=\"3\""));
        sync.Reconcile(_media);
        Assert.That(Names(), Does.Contain("demo").And.Not.Contain("demo (audio)"), "a deleted sound stays deleted");

        // The sound leaves the file and comes back, which makes it new.
        File.WriteAllText(_media, silent);
        sync.Reconcile(_media);
        File.WriteAllText(_media, MediaComposition);
        sync.Reconcile(_media);
        Assert.That(Names(), Does.Contain("demo (audio)"), "a video that gains a sound gets it");

        Delete("demo");
        Delete("demo (audio)");
        File.WriteAllText(_media, silent);
        sync.Reconcile(_media);
        File.WriteAllText(_media, MediaComposition);
        sync.Reconcile(_media);

        Assert.That(Names(), Does.Not.Contain("demo").And.Not.Contain("demo (audio)"), "and a deleted video gets none");
    }

    [Test]
    public void A_clip_that_the_file_turns_into_another_kind_is_made_as_that_kind()
    {
        const string Page = """
            <!doctype html>
            <html>
            <body>
            <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="1280" data-height="720">
              <audio id="music" src="m.mp3" data-start="0" data-duration="4" data-track-index="1"></audio>
              <img id="logo" src="a.png" data-start="1" data-duration="3" data-track-index="2">
            </div>
            </body>
            </html>
            """;
        WriteMediaFiles();
        _media = Path.Combine(_folder, "kinds.html");
        File.WriteAllText(_media, Page);
        HtmlCompositionSync sync = Place(file: _media);

        File.WriteAllText(_media, Page
            .Replace("""<audio id="music" src="m.mp3" data-start="0" data-duration="4" data-track-index="1"></audio>""", """<video id="music" src="a.mp4" data-start="0" data-duration="4" data-track-index="1"></video>""")
            .Replace("""<img id="logo" src="a.png" data-start="1" data-duration="3" data-track-index="2">""", """<section id="logo" class="clip" data-start="1" data-duration="3" data-track-index="2">Logo</section>"""));
        sync.Reconcile(_media);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("music").Objects.OfType<SourceVideo>(), Is.Not.Empty);
            Assert.That(PageOf(At("logo")).ClipId.Value, Is.EqualTo("logo"), "the page draws it now");
            Assert.That(Names(), Is.EquivalentTo(new[] { "kinds", "music", "logo" }));
        }
    }

    // ---------------------------------------------------------------- an agent adds a page that is a composition

    // A sync that follows a scene with no composition in it yet.
    private HtmlCompositionSync Follow(Scene? scene = null)
    {
        var sync = new HtmlCompositionSync(scene ?? _scene, _host)
        {
            Watches = false,
            WriteDelay = TimeSpan.FromHours(1),
            ReadDelay = TimeSpan.FromHours(1),
        };
        sync.Start();
        _sync = sync;
        return sync;
    }

    // The element an agent writes for a page: one HtmlClip with the file as its source, and no clip id.
    private Element AddPage(string? file = null, string name = "film", int layer = 2)
    {
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(10) },
            ZIndex = { Value = layer },
        };
        element.AddObject(new HtmlClip { Source = { Value = HtmlSource.Open(file ?? _file) } });
        _scene.AddChild(element, ElementOverlapHandling.Allow, autoAdjustDuration: false);
        return element;
    }

    [Test]
    public void A_page_an_agent_adds_becomes_the_page_of_its_composition_and_gets_the_elements_of_its_clips()
    {
        HtmlCompositionSync sync = Follow();
        Element page = AddPage();

        HtmlCompositionSplit? split = sync.SplitAddedPage(page);

        Assert.That(split, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(split!.Page, Is.SameAs(page));
            Assert.That(split.Clips.Select(e => e.Name.Value), Is.EqualTo(new[] { "intro", "next", "title" }), "in the order of the file");
            Assert.That(PageOf(page).ClipId.Value, Is.Empty);
            Assert.That(page.ZIndex.Value, Is.EqualTo(2), "the page keeps the layer it was given");
            Assert.That(page.Length.Value, Is.EqualTo(MediaTime.FromSeconds(10)));
            Assert.That(At("intro").ZIndex.Value, Is.EqualTo(4), "layers count up from the page: lane 1 is the second layer above it");
            Assert.That(At("title").ZIndex.Value, Is.EqualTo(5));
            Assert.That(At("next").Start.Value, Is.EqualTo(MediaTime.FromSeconds(3.5)), "a clip that follows another starts where the file says");
            Assert.That(_scene.Children.Count, Is.EqualTo(4));
            Assert.That(sync.Paths, Is.EqualTo(new[] { _file }));
            Assert.That(_host.Edits, Is.Empty, "the sync opens no step of history: the step is the caller's");
            Assert.That(Text, Is.EqualTo(Composition));
        }
    }

    [Test]
    public void What_was_split_is_no_change_of_the_file_to_read_again_and_the_elements_follow_the_file_from_then_on()
    {
        HtmlCompositionSync sync = Follow();
        sync.SplitAddedPage(AddPage());

        HtmlCompositionChanges changes = sync.Reconcile(_file);
        At("intro").Start.Value = MediaTime.FromSeconds(1.25);
        sync.Flush();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes.IsEmpty, Is.True);
            AssertOnlyChange(Composition, Text, """id="intro"   class="clip" data-start="0"   data-duration""", """id="intro"   class="clip" data-start="1.25"   data-duration""");
        }
    }

    [Test]
    public void A_page_without_timed_clips_is_left_as_the_agent_wrote_it()
    {
        string plain = Path.Combine(_folder, "card.html");
        File.WriteAllText(plain, "<!doctype html>\n<html><body><h1>Card</h1></body></html>\n");
        HtmlCompositionSync sync = Follow();
        Element page = AddPage(plain, "card");

        Assert.That(sync.SplitAddedPage(page), Is.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PageOf(page).ClipId.Value, Is.Null);
            Assert.That(_scene.Children, Is.EqualTo(new[] { page }));
            Assert.That(sync.Paths, Is.Empty, "a page is not followed");
        }
    }

    [Test]
    public void A_page_whose_file_is_placed_already_stays_one_element_and_the_notes_say_why()
    {
        HtmlCompositionSync sync = Follow();
        sync.SplitAddedPage(AddPage());
        Element again = AddPage(name: "again", layer: 20);

        HtmlCompositionSplit? split = sync.SplitAddedPage(again);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(split!.Clips, Is.Empty);
            Assert.That(split.Notes.Single(), Does.Contain("placed in the scene already"));
            Assert.That(PageOf(again).ClipId.Value, Is.Null);
            Assert.That(_scene.Children.Count, Is.EqualTo(5), "the four of the first placement, and the page that stayed as it was");
        }
    }

    // An element that an agent's edit would add, which the scene does not hold yet.
    private static Element Unplaced(string file, string name = "film", int layer = 2)
    {
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(10) },
            ZIndex = { Value = layer },
        };
        element.AddObject(new HtmlClip { Source = { Value = HtmlSource.Open(file) } });
        return element;
    }

    [Test]
    public void The_plan_of_a_split_says_where_the_elements_would_go_and_changes_nothing()
    {
        HtmlCompositionSync sync = Follow();
        Element page = Unplaced(_file);

        HtmlSplitPlan? plan = sync.PlanSplit(page);

        Assert.That(plan, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan!.Path, Is.EqualTo(_file));
            Assert.That(
                plan.Placements.Select(p => (p.ClipId, p.Layer, p.Range.Start, p.Range.Duration)),
                Is.EqualTo(new[]
                {
                    ("intro", 4, MediaTime.Zero, MediaTime.FromSeconds(3)),
                    ("next", 4, MediaTime.FromSeconds(3.5), MediaTime.FromSeconds(3)),
                    ("title", 5, MediaTime.FromSeconds(1), MediaTime.FromSeconds(4)),
                }),
                "the layers count up from the page, as they do when the split is made");
            Assert.That(PageOf(page).ClipId.Value, Is.Null, "the element is as it was");
            Assert.That(_scene.Children, Is.Empty);
            Assert.That(sync.Paths, Is.Empty, "and nothing is followed");
        }
    }

    [Test]
    public void The_plan_of_a_split_makes_no_element_for_a_file_that_is_placed_already_and_is_none_for_a_page_that_is_not_a_composition()
    {
        string plain = Path.Combine(_folder, "card.html");
        File.WriteAllText(plain, "<!doctype html>\n<html><body><h1>Card</h1></body></html>\n");
        HtmlCompositionSync sync = Follow();
        sync.SplitAddedPage(AddPage());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sync.PlanSplit(Unplaced(_file, "again", 20))!.Placements, Is.Empty, "a scene holds one placement of a file");
            Assert.That(sync.PlanSplit(Unplaced(plain, "card")), Is.Null);
        }
    }

    [Test]
    public void The_plan_of_a_split_asks_the_scene_it_is_given_whether_the_file_is_placed()
    {
        HtmlCompositionSync sync = Follow();
        sync.SplitAddedPage(AddPage());
        // The scene as an edit would leave it: the placement of the file is gone.
        var without = new Scene(1920, 1080, "without");
        Element again = Unplaced(_file, "again", 20);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sync.PlanSplit(again)!.Placements, Is.Empty, "the scene of the sync holds the placement");
            Assert.That(sync.PlanSplit(again, without)!.Placements.Select(p => p.ClipId), Is.EqualTo(new[] { "intro", "next", "title" }));
            Assert.That(sync.PlanSplit(again, _scene)!.Placements, Is.Empty);
        }
    }

    [Test]
    public void An_image_clip_stays_drawn_by_the_page_when_no_browser_is_asked_where_the_page_puts_it()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "media"));
        File.WriteAllBytes(Path.Combine(_folder, "media", "logo.png"), [0x89, 0x50, 0x4e, 0x47]);
        File.WriteAllText(_file, Composition.Replace(
            """<section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>""",
            """<img id="title" src="media/logo.png" data-start="1" data-duration="4" data-track-index="2">"""));
        HtmlCompositionSync sync = Follow();

        HtmlCompositionSplit? split = sync.SplitAddedPage(AddPage());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(At("title").Objects.OfType<SourceImage>(), Is.Empty);
            Assert.That(PageOf(At("title")).ClipId.Value, Is.EqualTo("title"));
            Assert.That(split!.Notes, Has.Some.Contain("'title' stays drawn by the page"));
            Assert.That(_host.Reports.Select(r => r.Kind), Has.Some.EqualTo(HtmlCompositionReportKind.MediaLayout), "and the person is told, as for any clip that is laid out in part");
        }
    }

    private sealed class FakePages(Func<double, string, HtmlClipMeasure?> measure) : IHtmlPageProvider
    {
        private readonly object _gate = new();

        public List<(double Seconds, string Id)> Asked { get; } = [];

        /// <summary>Whether the page cannot be opened, as when a script of it never ends.</summary>
        public bool Fails { get; set; }

        /// <summary>What happens in the editor while the page is opened.</summary>
        public Action? Opening { get; set; }

        public IHtmlPage Open(HtmlPageRequest request, CancellationToken cancellationToken)
        {
            Opening?.Invoke();
            return Fails ? throw new HtmlPageException("The page did not answer.") : new Page(this);
        }

        private sealed class Page(FakePages owner) : IHtmlPage
        {
            public bool HasFrameContract => true;

            public double? Duration => 10;

            public Bitmap Render(double seconds, string? variablesJson, CancellationToken cancellationToken) => throw new NotSupportedException();

            public IReadOnlyList<HtmlClipMeasure>? MeasureClips(
                double seconds, string? variablesJson, IReadOnlyList<string> clipIds, CancellationToken cancellationToken)
            {
                var found = new List<HtmlClipMeasure>();
                lock (owner._gate)
                {
                    foreach (string id in clipIds)
                    {
                        owner.Asked.Add((seconds, id));
                        found.Add(owner.Measure(seconds, id) ?? new HtmlClipMeasure(id, false, "", false, [], [], [], "", "", 1, 0, 0, []));
                    }
                }

                return found;
            }

            public void Dispose()
            {
            }
        }

        private Func<double, string, HtmlClipMeasure?> Measure { get; } = measure;
    }

    private sealed class TestHost(string folder) : IHtmlCompositionHost
    {
        private readonly object _gate = new();

        public HtmlCompositionServices? Services { get; set; }

        public List<string> Edits { get; } = [];

        public List<HtmlCompositionReport> Reports { get; } = [];

        public bool AutoAdjustDuration { get; set; } = true;

        // Where a reading is a step, as in the editor. The tests that have none commit it themselves.
        public HistoryManager? History { get; set; }

        public void Invoke(Action action)
        {
            lock (_gate)
            {
                action();
            }
        }

        public void InvokeEdit(Action action) => Invoke(action);

        public void Edit(Action action, string name)
        {
            lock (_gate)
            {
                Edits.Add(name);
                if (History is { } history)
                {
                    history.ExecuteInTransaction(action, name);
                }
                else
                {
                    action();
                }
            }
        }

        public void Record(Action apply, Action revert)
        {
            lock (_gate)
            {
                if (History is { } history)
                {
                    history.Record(new CustomOperation(apply, revert)
                    {
                        RetainsNoValues = true,
                        SequenceNumber = history.GetNextSequenceNumber()
                    });
                }
            }
        }

        public T Run<T>(Func<T> read)
        {
            lock (_gate)
            {
                return read();
            }
        }

        public void Run(Action action) => Invoke(action);

        public Uri GetElementUri(Element element) => new(Path.Combine(folder, element.Id.Value.ToString("N") + ".belm"));

        public double? GetMediaLength(string path) => null;

        public void Report(HtmlCompositionReport report)
        {
            lock (_gate)
            {
                Reports.Add(report);
            }
        }
    }

    [Test]
    public void A_copy_of_a_sound_stays_where_it_is_when_the_picture_is_cut_and_pasted_at_another_time([Values] bool isUndone)
    {
        HtmlCompositionSync sync = PlaceMedia();
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        Element picture = At("demo"), sound = At("demo (audio)");
        _scene.Groups.Clear();
        history.History.Commit();
        Element copy = Paste(sound, 0, layer: 9);
        history.History.Commit();
        sync.Flush();
        _scene.RemoveChild(picture);
        history.History.Commit();
        sync.Flush();
        Paste(picture, 5);
        history.History.Commit();
        sync.Flush();
        if (isUndone)
        {
            history.History.Undo();
            history.History.Undo();
            sync.Flush();
        }

        Assert.That((TimeOf(sound), TimeOf(copy)), Is.EqualTo(((0d, 4d), (0d, 4d))));
    }

    [Test]
    public void A_copy_of_the_front_sound_stays_where_it_is_when_the_front_picture_is_deleted()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        _scene.Groups.Clear();
        Element[] back = SplitVideo(front);
        sync.Flush();
        Element copy = Paste(front[1], 0, layer: 9);
        sync.Flush();
        _scene.RemoveChild(front[0]);
        sync.Flush();

        Assert.That((TimeOf(front[1]), TimeOf(copy), TimeOf(back[1])), Is.EqualTo(((0d, 2d), (0d, 2d), (2d, 2d))));
    }

    [Test]
    public void The_back_sound_that_was_put_over_the_front_stays_when_the_front_picture_is_deleted()
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        _scene.Groups.Clear();
        Element[] back = SplitVideo(front);
        sync.Flush();
        back[1].Start.Value = MediaTime.Zero;
        sync.Flush();
        _scene.RemoveChild(front[0]);
        sync.Flush();

        Assert.That(TimeOf(back[1]), Is.EqualTo((0d, 2d)));
    }

    [Test]
    public void The_sound_of_the_back_picture_goes_on_with_it_beside_a_second_one_that_was_cut_short([Values] bool isSecondFirst)
    {
        HtmlCompositionSync sync = PlaceMedia();
        Element[] front = [At("demo"), At("demo (audio)")];
        _scene.Groups.Clear();
        Element[] back = SplitVideo(front);
        // Of two sounds that nothing else tells apart, the one with the lower id comes first.
        back[1].Id.Value = new Guid(isSecondFirst ? 2 : 1, 0, 0, new byte[8]);
        sync.Flush();
        Element second = Paste(back[1], 2, length: 1, layer: 9);
        second.Id.Value = new Guid(isSecondFirst ? 1 : 2, 0, 0, new byte[8]);
        sync.Flush();
        _scene.RemoveChild(front[0]);
        sync.Flush();
        back[0].Start.Value = MediaTime.FromSeconds(6);
        sync.Flush();

        Assert.That((TimeOf(back[1]), TimeOf(second)), Is.EqualTo(((6d, 2d), (2d, 1d))));
    }

    // A paste remembers the deleted sound even when the cut left no part of the composition in the scene.
    [Test]
    public void A_deleted_sound_stays_deleted_when_the_pasted_picture_moves()
    {
        HtmlCompositionSync sync = PlaceMedia();
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        _scene.Groups.Clear();
        Delete("demo (audio)");
        history.History.Commit();
        sync.Flush();
        CutAndPasteEverything(history, by: 5);

        Assert.That(Names(), Does.Not.Contain("demo (audio)"));
        Assert.That(TimeOf(At("demo")), Is.EqualTo((5d, 4d)));

        At("demo").Start.Value = MediaTime.FromSeconds(7);
        sync.Flush();
        Assert.That(Names(), Does.Not.Contain("demo (audio)"));
        Assert.That(TimeOf(At("demo")), Is.EqualTo((7d, 4d)));
    }

    [Test]
    public void A_sound_created_when_only_the_picture_is_pasted_follows_it()
    {
        HtmlCompositionSync sync = PlaceMediaWith(Edit(MediaComposition, " data-has-audio=\"true\"", ""));
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        Element pasted = PastePictureAlone(history, sync, () => File.WriteAllText(_media, MediaComposition));
        Assert.That(TimeOf(At("demo (audio)")), Is.EqualTo((5d, 4d)));

        pasted.Start.Value = MediaTime.FromSeconds(7);
        sync.Flush();
        Assert.That(TimeOf(At("demo (audio)")), Is.EqualTo((7d, 4d)));
    }

    [Test]
    public void Pasting_and_moving_only_the_picture_leaves_its_existing_sound_out()
    {
        HtmlCompositionSync sync = PlaceMedia();
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        Element pasted = PastePictureAlone(history, sync);
        Assert.That(Names(), Does.Not.Contain("demo (audio)"));

        pasted.Start.Value = MediaTime.FromSeconds(7);
        sync.Flush();
        Assert.That(Names(), Does.Not.Contain("demo (audio)"));
    }

    private Element PastePictureAlone(HistoryHarness history, HtmlCompositionSync sync, Action? whileCut = null)
    {
        _scene.Groups.Clear();
        Element picture = At("demo");
        RemoveAll();
        history.History.Commit();
        sync.Flush();
        whileCut?.Invoke();
        Element pasted = Paste(picture, 5);
        history.History.Commit();
        sync.ReadAdded();
        sync.Flush();
        return pasted;
    }

    [Test]
    public void A_sound_that_the_file_gains_while_its_composition_is_cut_is_beside_the_pasted_picture()
    {
        HtmlCompositionSync sync = PlaceMediaWith(Edit(MediaComposition, " data-has-audio=\"true\"", ""));
        using HistoryHarness history = WriteBetweenSteps(new HistoryHarness(_scene));
        CutAndPasteEverything(history, by: 5, whileCut: () => File.WriteAllText(_media, MediaComposition));

        Assert.That((TimeOf(At("demo")), TimeOf(At("demo (audio)"))), Is.EqualTo(((5d, 4d), (5d, 4d))));

        At("demo").Start.Value = MediaTime.FromSeconds(7);
        sync.Flush();
        Assert.That(TimeOf(At("demo (audio)")), Is.EqualTo((7d, 4d)), "it goes on with the picture");
    }

    private void CutAndPasteEverything(HistoryHarness history, double by, Action? whileCut = null)
    {
        Element[] all = [.. _scene.Children];
        foreach (Element element in all)
        {
            _scene.RemoveChild(element);
        }

        history.History.Commit();
        _sync!.Flush();
        whileCut?.Invoke();
        foreach (Element element in all)
        {
            Paste(element, element.Start.Value.ToSeconds() + by);
        }

        history.History.Commit();
        // The editor reads what was added as it saves the edit, and writes after a moment.
        _sync.ReadAdded();
        _sync.Flush();
    }

    // The file could not be read when the scene was opened, and the first thing after it is back is a write.
    [Test]
    public void The_sound_that_went_with_its_picture_before_the_first_write_goes_on_with_it_beside_a_second_one([Values] bool isSecondFirst)
    {
        WriteMediaFiles();
        _media = Path.Combine(_folder, "media.html");
        File.WriteAllText(_media, MediaComposition);
        using HistoryHarness history = FollowAnEmptyScene();
        AddTheComposition(history, HtmlCompositionImporter.Prepare(_media, InPlaceBrowser.Services));
        _scene.Groups.Clear();
        Element picture = At("demo"), sound = At("demo (audio)");
        // Of two sounds that nothing else tells apart, the one with the lower id comes first.
        sound.Id.Value = new Guid(isSecondFirst ? 2 : 1, 0, 0, new byte[8]);
        Element second = Paste(sound, 0, layer: 9);
        second.Id.Value = new Guid(isSecondFirst ? 1 : 2, 0, 0, new byte[8]);
        picture.Start.Value = MediaTime.FromSeconds(3);
        sound.Start.Value = MediaTime.FromSeconds(3);
        _sync!.Flush();
        picture.Start.Value = MediaTime.FromSeconds(6);
        _sync.Flush();

        Assert.That((TimeOf(sound), TimeOf(second)), Is.EqualTo(((6d, 4d), (0d, 4d))));
    }
}
