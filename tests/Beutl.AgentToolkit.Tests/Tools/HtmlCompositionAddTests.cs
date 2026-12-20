using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Tools;

/// <summary>
/// An agent adds a page that has timed clips as it adds any page: one Element whose HtmlClip has the file as Source. The scene holds the
/// Elements that a person gets by adding the file to the timeline when the call returns, with no save and no reload.
/// </summary>
[TestFixture]
public sealed class HtmlCompositionAddTests
{
    private const string Composition = """
        <!doctype html>
        <html data-composition-variables='[{"id":"title","type":"string","default":"Hello"}]'>
        <head>
        <style>#root { position: relative; width: 640px; height: 360px; } .clip { position: absolute; inset: 0; }</style>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="640" data-height="360">
          <section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>
          <section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>
          <section id="logo" class="clip" data-start="2" data-duration="5" data-track-index="3">Logo</section>
          <section id="caption" class="clip" data-start="3" data-duration="6" data-track-index="4">Caption</section>
        </div>
        </body>
        </html>
        """;

    private static readonly string[] s_clips = ["intro", "title", "logo", "caption"];
    private static readonly string[] s_all = ["film", .. s_clips];

    // The layer of the page Element that the agent chooses; the clips take the layers above it, which their tracks ask for.
    private const int PageLayer = 2;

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
        File.WriteAllText(_file, Composition);
        _source = new FileSessionSource(TestFonts.Manager);
        _session = TestWorkspace.CreateFileSession(_source, new ProjectCreateOptions(
            Path.Combine(_root, "demo.bep"), 640, 360, new Rational(30), TimeSpan.FromSeconds(10)));
        _manager = new AgentSessionManager();
        _manager.UseSource(_source);
    }

    [TearDown]
    public void TearDown() => _source.Dispose();

    private Element Named(string name) => _session.Scene.Children.Single(e => e.Name.Value == name);

    private static HtmlClip PageOf(Element element) => element.Objects.OfType<HtmlClip>().Single(c => c.IsEnabled.Value);

    private string[] Names => [.. _session.Scene.Children.Select(e => e.Name.Value)];

    // What an agent writes to place a page: no Id, no ClipId.
    private static JsonObject PageElement(string file, string name = "film", int layer = PageLayer, double length = 10, JsonArray? variables = null)
    {
        var clip = new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(HtmlClip)),
            ["Name"] = "page",
            [nameof(HtmlClip.Source)] = file,
        };
        if (variables is not null)
        {
            clip[nameof(HtmlClip.Variables)] = variables;
        }

        return new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
            ["Name"] = name,
            [nameof(Element.Start)] = 0,
            [nameof(Element.Length)] = length,
            [nameof(Element.ZIndex)] = layer,
            [nameof(Element.Objects)] = new JsonArray(clip),
        };
    }

    private ToolResult<ApplyEditResponse> Add(JsonObject? element = null, bool? quiet = null)
        => new EditTools(_manager).ApplyEdit(
            patch: new JsonObject { ["Elements"] = new JsonArray(element ?? PageElement(_file)) },
            schemaVersion: SchemaVersion.Current,
            quiet: quiet);

    [Test]
    public void Adding_a_page_with_timed_clips_gives_the_elements_of_its_clips_before_the_call_returns()
    {
        ToolResult<ApplyEditResponse> result = Add();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        HtmlClip page = PageOf(Named("film"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Names, Is.EquivalentTo(s_all));
            Assert.That(page.ClipId.Value, Is.Empty, "the Element the agent added is the page without its clips");
            Assert.That(Named("film").ZIndex.Value, Is.EqualTo(PageLayer), "and it keeps the layer the agent gave it");
            Assert.That(Named("film").Length.Value, Is.EqualTo(MediaTime.FromSeconds(10)));

            // The times of the file, and the layers that the tracks ask for, counted up from the page.
            (string Name, double Start, double Length, int Layer)[] expected =
            [
                ("intro", 0, 3, PageLayer + 2),
                ("title", 1, 4, PageLayer + 3),
                ("logo", 2, 5, PageLayer + 4),
                ("caption", 3, 6, PageLayer + 5),
            ];
            foreach ((string name, double start, double length, int layer) in expected)
            {
                Element element = Named(name);
                Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(start)), name);
                Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(length)), name);
                Assert.That(element.ZIndex.Value, Is.EqualTo(layer), name);
                Assert.That(PageOf(element).ClipId.Value, Is.EqualTo(name), name);
                Assert.That(element.Uri, Is.Not.Null, $"{name} is saved to a file of its own");
            }

            Assert.That(PageOf(Named("intro")).Source.Value!.Uri.LocalPath, Is.EqualTo(_file));
            Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition), "nothing was written to the page, and nothing was saved or reloaded");
        }
    }

    [Test]
    public void A_full_desired_document_that_inserts_the_page_gets_the_same_elements()
    {
        JsonObject desired = _session.Documents.Read(_session.Scene);
        ((JsonArray)desired["Elements"]!).Add(PageElement(_file));

        ToolResult<ApplyEditResponse> result = new EditTools(_manager).ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(Names, Is.EquivalentTo(s_all));
        Assert.That(PageOf(Named("film")).ClipId.Value, Is.Empty);
    }

    [Test]
    public void The_call_names_the_elements_it_made_beside_the_one_that_was_added()
    {
        ToolResult<ApplyEditResponse> result = Add(quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ApplyEditResponse response = result.Value!;
        AppliedEntityId[] elements = [.. response.CreatedIds.Where(created => created.Path == $"$/Elements[Id={created.Id}]")];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(elements.Select(created => created.Name), Is.EquivalentTo(s_all));
            foreach (AppliedEntityId created in elements)
            {
                Assert.That(_session.Scene.Children.Select(e => e.Id.Value.ToString()), Does.Contain(created.Id), created.Name);
            }

            Assert.That(response.Operations["insert-child"], Is.EqualTo(5), "the page and one for each clip");
            Assert.That(response.Changes!.Where(c => c.Operation == "set-property").Select(c => c.Path),
                Has.Some.EndsWith("/ClipId"), "the page Element's own change is told too");
            Assert.That(response.Valid, Is.True);
        }
    }

    [Test]
    public void The_quiet_answer_names_them_too()
    {
        ToolResult<ApplyEditResponse> result = Add(quiet: true);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(
            result.Value!.CreatedIds.Where(created => created.Path == $"$/Elements[Id={created.Id}]").Select(created => created.Name),
            Is.EquivalentTo(s_all));
    }

    [Test]
    public void A_composition_of_many_clips_gets_the_summary_of_a_large_edit_which_names_every_element_it_made()
    {
        string[] ids = [.. Enumerable.Range(1, 12).Select(index => $"scene-{index}")];
        File.WriteAllText(_file, Composition.Replace(
            """<section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>""",
            string.Join('\n', ids.Select((id, index) => $"""<section id="{id}" class="clip" data-start="{index * 0.5}" data-duration="1" data-track-index="{index % 4}">{id}</section>"""))));

        string[] expected = ["film", .. ids, "title", "logo", "caption"];

        ToolResult<ApplyEditResponse> result = Add();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ApplyEditResponse response = result.Value!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Hint, Is.Not.Null, "the answer is the summary of a large edit");
            Assert.That(response.Changes, Is.Null);
            Assert.That(
                response.CreatedIds.Where(created => created.Path == $"$/Elements[Id={created.Id}]").Select(created => created.Name),
                Is.EquivalentTo(expected),
                "the Elements the call made are named, as the one it was given is");
            Assert.That(response.Operations["insert-child"], Is.EqualTo(1 + ids.Length + 3));
        }
    }

    [Test]
    public void The_whole_add_is_one_step_of_history_that_undo_takes_back_and_redo_brings_back()
    {
        int steps = _session.History.UndoCount;
        Add();
        Guid[] ids = [.. _session.Scene.Children.Select(e => e.Id.Value)];

        Assert.That(_session.History.UndoCount, Is.EqualTo(steps + 1), "one step for the page with its clips");
        Assert.That(_session.History.Undo(), Is.True);
        Assert.That(_session.Scene.Children, Is.Empty, "one undo takes the clips away with the page");
        Assert.That(_session.History.Redo(), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_session.Scene.Children.Select(e => e.Id.Value), Is.EquivalentTo(ids));
            Assert.That(Names, Is.EquivalentTo(s_all));
            Assert.That(PageOf(Named("film")).ClipId.Value, Is.Empty);
            Assert.That(PageOf(Named("title")).ClipId.Value, Is.EqualTo("title"));
            Assert.That(Named("caption").Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_move_after_the_add_is_written_to_the_page_as_a_move_of_a_person_is(bool afterUndoAndRedo)
    {
        Add();
        if (afterUndoAndRedo)
        {
            Assert.That(_session.History.Undo(), Is.True);
            Assert.That(_session.History.Redo(), Is.True);
        }

        ToolResult<ApplyEditResponse> moved = new EditTools(_manager).ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject { ["Id"] = Named("title").Id.Value.ToString(), [nameof(Element.Start)] = 2 }),
            },
            schemaVersion: SchemaVersion.Current);

        Assert.That(moved.IsSuccess, Is.True, moved.Error?.Message);
        Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition.Replace(
            """<section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">""",
            """<section id="title" class="clip" data-start="2" data-duration="4" data-track-index="2">""")));
    }

    [Test]
    public void A_page_without_timed_clips_stays_one_element()
    {
        string plain = Path.Combine(_root, "card.html");
        File.WriteAllText(plain, "<!doctype html>\n<html><body><h1>Card</h1></body></html>\n");

        ToolResult<ApplyEditResponse> result = Add(PageElement(plain, "card"));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Names, Is.EqualTo(new[] { "card" }));
            Assert.That(PageOf(Named("card")).ClipId.Value, Is.Null, "a page is drawn whole, from the start of its Element");
            Assert.That(
                result.Value!.CreatedIds.Count(created => created.Path == $"$/Elements[Id={created.Id}]"),
                Is.EqualTo(1),
                "the call made the Element that was added, and no other");
        }
    }

    [Test]
    public void A_file_that_is_not_there_yet_leaves_the_page_one_element()
    {
        ToolResult<ApplyEditResponse> result = Add(PageElement(Path.Combine(_root, "later.html"), "later"));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(Names, Is.EqualTo(new[] { "later" }));
    }

    [Test]
    public void A_project_that_holds_a_page_with_timed_clips_as_one_element_opens_with_it_as_one_element()
    {
        // As an earlier session left it: one Element, saved with the project.
        var page = new Element
        {
            Name = { Value = "film" },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(10) },
            ZIndex = { Value = PageLayer },
        };
        page.AddObject(new HtmlClip { Source = { Value = HtmlSource.Open(_file) } });
        _session.Invoke(() => _session.Scene.AddChild(page, ElementOverlapHandling.Allow, autoAdjustDuration: false));
        _session.Save(skipConflictCheck: false);

        FileEditingSession opened = _source.OpenProject(_session.Project.Uri!.LocalPath);

        // Looked at before anything reads the files again: reading them puts the scene back to what they hold, whatever opening made.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(opened.Scene.Children.Select(e => e.Name.Value), Is.EqualTo(new[] { "film" }), "it is not split when the project opens");
            Assert.That(opened.Scene.Children.Single().Objects.OfType<HtmlClip>().Single().ClipId.Value, Is.Null);
        }

        ToolResult<ReloadFromDiskResponse> reloaded = new EditTools(_manager).ReloadFromDisk();

        Assert.That(reloaded.IsSuccess, Is.True, reloaded.Error?.Message);
        Assert.That(reloaded.Value!.Compositions, Is.Null, "nor when it is read again from its files");
    }

    [Test]
    public void A_page_that_reload_from_disk_brings_in_from_the_files_is_one_element_as_the_files_have_it()
    {
        // Another tool writes the scene's files with a page that has timed clips, as one Element: reading them is not adding the page.
        _session.Save(skipConflictCheck: false);
        Scene written = CoreSerializer.RestoreFromUri<Scene>(_session.Scene.Uri!);
        var page = new Element
        {
            Name = { Value = "film" },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(10) },
            ZIndex = { Value = PageLayer },
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(written.Uri!.LocalPath)!, "film.belm")),
        };
        page.AddObject(new HtmlClip { Source = { Value = HtmlSource.Open(_file) } });
        written.Children.Add(page);
        CoreSerializer.StoreToUri(written, written.Uri!);

        ToolResult<ReloadFromDiskResponse> reloaded = new EditTools(_manager).ReloadFromDisk();

        Assert.That(reloaded.IsSuccess, Is.True, reloaded.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Names, Is.EqualTo(new[] { "film" }));
            Assert.That(PageOf(Named("film")).ClipId.Value, Is.Null);
        }
    }

    [Test]
    public void Two_pages_with_timed_clips_in_one_call_are_both_split()
    {
        string second = Path.Combine(_root, "credits.html");
        File.WriteAllText(second, Composition
            .Replace("id=\"intro\"", "id=\"credits-a\"").Replace("id=\"title\"", "id=\"credits-b\"")
            .Replace("id=\"logo\"", "id=\"credits-c\"").Replace("id=\"caption\"", "id=\"credits-d\""));

        ToolResult<ApplyEditResponse> result = new EditTools(_manager).ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(PageElement(_file), PageElement(second, "credits", layer: 20)),
            },
            schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            string[] expected = [.. s_all, "credits", "credits-a", "credits-b", "credits-c", "credits-d"];
            Assert.That(Names, Is.EquivalentTo(expected));
            Assert.That(Named("credits-a").ZIndex.Value, Is.EqualTo(22), "each page's clips count up from its own layer");
            Assert.That(PageOf(Named("credits-c")).Source.Value!.Uri.LocalPath, Is.EqualTo(second));
        }
    }

    [Test]
    public void The_elements_show_in_the_document_summary_with_their_ids_and_rows()
    {
        Add();
        using Beutl.Services.LibraryService library = TypeRegistration.CreateLibraryService();
        var query = new QueryTools(_manager, new SchemaGenerator(library), TestFonts.Manager);

        ToolResult<DocumentSummaryResponse> summary = query.ReadDocumentSummary();

        Assert.That(summary.IsSuccess, Is.True, summary.Error?.Message);
        Assert.That(
            summary.Value!.Elements.Select(e => (e.Name, e.Id, e.ZIndex)),
            Is.EquivalentTo(_session.Scene.Children.Select(e => (e.Name.Value, e.Id.Value.ToString(), e.ZIndex.Value))));
    }

    [Test]
    public void An_element_that_the_model_adds_by_itself_is_not_split()
    {
        // As a duplicate, a paste or a reload adds one: the scene is given the Element, and no agent's edit inserted it.
        var element = new Element { Name = { Value = "copy" }, Start = { Value = MediaTime.Zero }, Length = { Value = MediaTime.FromSeconds(2) } };
        element.AddObject(new HtmlClip { Source = { Value = HtmlSource.Open(_file) } });

        _session.Invoke(() => _session.Scene.AddChild(element, ElementOverlapHandling.Allow, autoAdjustDuration: false));

        Assert.That(Names, Is.EqualTo(new[] { "copy" }), "only what an agent's edit inserts is split");
        Assert.That(PageOf(element).ClipId.Value, Is.Null);
    }

    [Test]
    public void The_file_edited_afterwards_and_read_again_with_reload_from_disk_keeps_working()
    {
        Add();
        _session.Save(skipConflictCheck: false);
        File.WriteAllText(_file, Composition
            .Replace("""<section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>""", string.Empty)
            .Replace("</div>", """<section id="outro" class="clip" data-start="6" data-duration="2" data-track-index="2">Outro</section></div>"""));

        ToolResult<ReloadFromDiskResponse> result = new EditTools(_manager).ReloadFromDisk();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ReloadedComposition composition = result.Value!.Compositions!.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(composition.Added, Is.EqualTo(new[] { "outro" }));
            Assert.That(composition.Removed, Is.EqualTo(new[] { "title" }));
            Assert.That(Names, Is.EquivalentTo(new[] { "film", "intro", "logo", "caption", "outro" }), "nothing is made twice");
            Assert.That(Named("outro").Start.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
        }
    }

    [Test]
    public void Reading_the_page_again_straight_after_the_add_changes_nothing()
    {
        Add();
        _session.Save(skipConflictCheck: false);

        ToolResult<ReloadFromDiskResponse> result = new EditTools(_manager).ReloadFromDisk();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Value!.Compositions, Is.Null, "the file has not changed since the add");
            Assert.That(Names, Is.EquivalentTo(s_all));
        }
    }

    [Test]
    public void A_file_that_is_placed_in_the_scene_already_is_not_split_a_second_time()
    {
        Add();

        ToolResult<ApplyEditResponse> again = Add(PageElement(_file, "again", layer: 20), quiet: false);

        Assert.That(again.IsSuccess, Is.True, again.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Names, Is.EquivalentTo([.. s_all, "again"]));
            Assert.That(PageOf(Named("again")).ClipId.Value, Is.Null, "a scene holds one placement of a file");
            Assert.That(again.Value!.Validation!.Select(v => v.Message).OfType<string>(), Has.Some.Contain("placed in the scene already"));
        }
    }

    [Test]
    public void The_values_the_agent_gave_the_page_are_the_ones_the_elements_of_the_clips_show()
    {
        JsonArray variables =
        [
            new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(HtmlTextVariable)),
                ["Name"] = "title",
                ["Value"] = "Brand teaser",
            },
        ];

        Add(PageElement(_file, variables: variables));

        using (Assert.EnterMultipleScope())
        {
            foreach (string name in s_all)
            {
                var variable = (HtmlTextVariable)PageOf(Named(name)).Variables.Single(v => v.Name.Value == "title");
                Assert.That(variable.Value.Value, Is.EqualTo("Brand teaser"), name);
            }

            Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition), "the file is not written for a value that was given at the add");
        }
    }

    [Test]
    public void The_page_takes_the_size_the_composition_declares_when_the_agent_gave_none()
    {
        Add();

        using (Assert.EnterMultipleScope())
        {
            foreach (string name in s_all)
            {
                HtmlClip clip = PageOf(Named(name));
                Assert.That((clip.Width.Value, clip.Height.Value), Is.EqualTo((640f, 360f)), name);
            }
        }
    }

    [Test]
    public void An_image_clip_stays_drawn_by_the_page_and_the_call_says_so()
    {
        Directory.CreateDirectory(Path.Combine(_root, "media"));
        File.WriteAllBytes(Path.Combine(_root, "media", "logo.png"), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="));
        File.WriteAllText(_file, Composition.Replace(
            """<section id="logo" class="clip" data-start="2" data-duration="5" data-track-index="3">Logo</section>""",
            """<img id="logo" src="media/logo.png" data-start="2" data-duration="5" data-track-index="3">"""));

        ToolResult<ApplyEditResponse> result = Add(quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Element logo = Named("logo");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(logo.Objects.OfType<SourceImage>(), Is.Empty, "Beutl's own image would be drawn without the layout the page gives it");
            Assert.That(PageOf(logo).ClipId.Value, Is.EqualTo("logo"));
            Assert.That(
                result.Value!.Validation!.Any(v => v.Message is { } message && message.Contains("'logo'") && message.Contains("drawn by the page")),
                Is.True);
        }
    }

    [Test]
    public void A_composition_that_runs_past_the_scene_makes_the_scene_longer_and_the_call_says_so()
    {
        File.WriteAllText(_file, Composition.Replace("""data-start="3" data-duration="6" data-track-index="4">Caption""", """data-start="3" data-duration="9" data-track-index="4">Caption"""));

        ToolResult<ApplyEditResponse> result = Add(PageElement(_file, length: 12), quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_session.Scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(12)), "as when a person adds the file");
            Assert.That(result.Value!.Changes!.Where(c => c.Path == "$/Duration").Select(c => c.NewValue!.ToString()), Is.EqualTo(new[] { "00:00:12" }));
        }
    }
}
