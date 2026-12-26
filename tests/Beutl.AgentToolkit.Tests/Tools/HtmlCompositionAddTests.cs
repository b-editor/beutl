using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Media;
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
        _session = TestWorkspace.CreateFileSession(
            _source,
            new ProjectCreateOptions(
                Path.Combine(_root, "demo.bep"),
                640,
                360,
                new Rational(30),
                TimeSpan.FromSeconds(10)
            )
        );
        _manager = new AgentSessionManager();
        _manager.UseSource(_source);
    }

    [TearDown]
    public void TearDown() => _source.Dispose();

    private Element Named(string name) => _session.Scene.Children.Single(e => e.Name.Value == name);

    private static HtmlClip PageOf(Element element) =>
        element.Objects.OfType<HtmlClip>().Single(c => c.IsEnabled.Value);

    private string[] Names => [.. _session.Scene.Children.Select(e => e.Name.Value)];

    // What an agent writes to place a page: no Id, no ClipId.
    private static JsonObject PageElement(
        string file,
        string name = "film",
        int layer = PageLayer,
        double length = 10,
        JsonArray? variables = null
    )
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

    private ToolResult<ApplyEditResponse> Add(JsonObject? element = null, bool? quiet = null) =>
        new EditTools(_manager).ApplyEdit(
            patch: new JsonObject { ["Elements"] = new JsonArray(element ?? PageElement(_file)) },
            schemaVersion: SchemaVersion.Current,
            quiet: quiet
        );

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
            Assert.That(
                File.ReadAllText(_file),
                Is.EqualTo(Composition),
                "nothing was written to the page, and nothing was saved or reloaded"
            );
        }
    }

    [Test]
    public void A_full_desired_document_that_inserts_the_page_gets_the_same_elements()
    {
        JsonObject desired = _session.Documents.Read(_session.Scene);
        ((JsonArray)desired["Elements"]!).Add(PageElement(_file));

        ToolResult<ApplyEditResponse> result = new EditTools(_manager).ApplyEdit(
            desired: desired,
            schemaVersion: SchemaVersion.Current
        );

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
        AppliedEntityId[] elements =
        [
            .. response.CreatedIds.Where(created => created.Path == $"$/Elements[Id={created.Id}]"),
        ];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(elements.Select(created => created.Name), Is.EquivalentTo(s_all));
            foreach (AppliedEntityId created in elements)
            {
                Assert.That(
                    _session.Scene.Children.Select(e => e.Id.Value.ToString()),
                    Does.Contain(created.Id),
                    created.Name
                );
            }

            Assert.That(response.Operations["insert-child"], Is.EqualTo(5), "the page and one for each clip");

            // The Element the agent inserted is told as the page of the composition, which is what the scene holds: no clip id of its
            // own is told beside it.
            ChangeSetEntry page = response.Changes!.Single(c =>
                c.Operation == "insert-child" && c.TargetId == Named("film").Id.Value.ToString()
            );
            JsonObject pageClip = ((JsonArray)page.NewValue!["Objects"]!).OfType<JsonObject>().Single();
            Assert.That(pageClip[nameof(HtmlClip.ClipId)]!.GetValue<string>(), Is.Empty, "the page without its clips");
            Assert.That(
                pageClip[nameof(HtmlClip.Width)]!.ToJsonString(),
                Is.EqualTo("640"),
                "and the size that the composition gives it"
            );
            Assert.That(response.Changes!.Select(c => c.Path), Has.None.EndsWith("/ClipId"));
            Assert.That(response.Valid, Is.True);
        }
    }

    [Test]
    public void The_quiet_answer_names_them_too()
    {
        ToolResult<ApplyEditResponse> result = Add(quiet: true);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(
            result
                .Value!.CreatedIds.Where(created => created.Path == $"$/Elements[Id={created.Id}]")
                .Select(created => created.Name),
            Is.EquivalentTo(s_all)
        );
    }

    [Test]
    public void A_composition_of_many_clips_gets_the_summary_of_a_large_edit_which_names_every_element_it_made()
    {
        string[] ids = [.. Enumerable.Range(1, 12).Select(index => $"scene-{index}")];
        File.WriteAllText(
            _file,
            Composition.Replace(
                """<section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>""",
                string.Join(
                    '\n',
                    ids.Select(
                        (id, index) =>
                            $"""<section id="{id}" class="clip" data-start="{index * 0.5}" data-duration="1" data-track-index="{index % 4}">{id}</section>"""
                    )
                )
            )
        );

        string[] expected = ["film", .. ids, "title", "logo", "caption"];

        ToolResult<ApplyEditResponse> result = Add();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ApplyEditResponse response = result.Value!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Hint, Is.Not.Null, "the answer is the summary of a large edit");
            Assert.That(response.Changes, Is.Null);
            Assert.That(
                response
                    .CreatedIds.Where(created => created.Path == $"$/Elements[Id={created.Id}]")
                    .Select(created => created.Name),
                Is.EquivalentTo(expected),
                "the Elements the call made are named, as the one it was given is"
            );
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
                ["Elements"] = new JsonArray(
                    new JsonObject { ["Id"] = Named("title").Id.Value.ToString(), [nameof(Element.Start)] = 2 }
                ),
            },
            schemaVersion: SchemaVersion.Current
        );

        Assert.That(moved.IsSuccess, Is.True, moved.Error?.Message);
        Assert.That(
            File.ReadAllText(_file),
            Is.EqualTo(
                Composition.Replace(
                    """<section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">""",
                    """<section id="title" class="clip" data-start="2" data-duration="4" data-track-index="2">"""
                )
            )
        );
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
            Assert.That(
                PageOf(Named("card")).ClipId.Value,
                Is.Null,
                "a page is drawn whole, from the start of its Element"
            );
            Assert.That(
                result.Value!.CreatedIds.Count(created => created.Path == $"$/Elements[Id={created.Id}]"),
                Is.EqualTo(1),
                "the call made the Element that was added, and no other"
            );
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
            Assert.That(
                opened.Scene.Children.Select(e => e.Name.Value),
                Is.EqualTo(new[] { "film" }),
                "it is not split when the project opens"
            );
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
        File.WriteAllText(
            second,
            Composition
                .Replace("id=\"intro\"", "id=\"credits-a\"")
                .Replace("id=\"title\"", "id=\"credits-b\"")
                .Replace("id=\"logo\"", "id=\"credits-c\"")
                .Replace("id=\"caption\"", "id=\"credits-d\"")
        );

        ToolResult<ApplyEditResponse> result = new EditTools(_manager).ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(PageElement(_file), PageElement(second, "credits", layer: 20)),
            },
            schemaVersion: SchemaVersion.Current
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            string[] expected = [.. s_all, "credits", "credits-a", "credits-b", "credits-c", "credits-d"];
            Assert.That(Names, Is.EquivalentTo(expected));
            Assert.That(
                Named("credits-a").ZIndex.Value,
                Is.EqualTo(22),
                "each page's clips count up from its own layer"
            );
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
            Is.EquivalentTo(_session.Scene.Children.Select(e => (e.Name.Value, e.Id.Value.ToString(), e.ZIndex.Value)))
        );
    }

    [Test]
    public void An_element_that_the_model_adds_by_itself_is_not_split()
    {
        // As a duplicate, a paste or a reload adds one: the scene is given the Element, and no agent's edit inserted it.
        var element = new Element
        {
            Name = { Value = "copy" },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(2) },
        };
        element.AddObject(new HtmlClip { Source = { Value = HtmlSource.Open(_file) } });

        _session.Invoke(() =>
            _session.Scene.AddChild(element, ElementOverlapHandling.Allow, autoAdjustDuration: false)
        );

        Assert.That(Names, Is.EqualTo(new[] { "copy" }), "only what an agent's edit inserts is split");
        Assert.That(PageOf(element).ClipId.Value, Is.Null);
    }

    [Test]
    public void The_file_edited_afterwards_and_read_again_with_reload_from_disk_keeps_working()
    {
        Add();
        _session.Save(skipConflictCheck: false);
        File.WriteAllText(
            _file,
            Composition
                .Replace(
                    """<section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>""",
                    string.Empty
                )
                .Replace(
                    "</div>",
                    """<section id="outro" class="clip" data-start="6" data-duration="2" data-track-index="2">Outro</section></div>"""
                )
        );

        ToolResult<ReloadFromDiskResponse> result = new EditTools(_manager).ReloadFromDisk();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ReloadedComposition composition = result.Value!.Compositions!.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(composition.Added, Is.EqualTo(new[] { "outro" }));
            Assert.That(composition.Removed, Is.EqualTo(new[] { "title" }));
            Assert.That(
                Names,
                Is.EquivalentTo(new[] { "film", "intro", "logo", "caption", "outro" }),
                "nothing is made twice"
            );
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
            Assert.That(
                again.Value!.Validation!.Select(v => v.Message).OfType<string>(),
                Has.Some.Contain("placed in the scene already")
            );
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

            Assert.That(
                File.ReadAllText(_file),
                Is.EqualTo(Composition),
                "the file is not written for a value that was given at the add"
            );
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
        File.WriteAllBytes(
            Path.Combine(_root, "media", "logo.png"),
            Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="
            )
        );
        File.WriteAllText(
            _file,
            Composition.Replace(
                """<section id="logo" class="clip" data-start="2" data-duration="5" data-track-index="3">Logo</section>""",
                """<img id="logo" src="media/logo.png" data-start="2" data-duration="5" data-track-index="3">"""
            )
        );

        ToolResult<ApplyEditResponse> result = Add(quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Element logo = Named("logo");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                logo.Objects.OfType<SourceImage>(),
                Is.Empty,
                "Beutl's own image would be drawn without the layout the page gives it"
            );
            Assert.That(PageOf(logo).ClipId.Value, Is.EqualTo("logo"));
            Assert.That(
                result.Value!.Validation!.Any(v =>
                    v.Message is { } message && message.Contains("'logo'") && message.Contains("drawn by the page")
                ),
                Is.True
            );
        }
    }

    [Test]
    public void A_composition_that_runs_past_the_scene_makes_the_scene_longer_and_the_call_says_so()
    {
        File.WriteAllText(
            _file,
            Composition.Replace(
                """data-start="3" data-duration="6" data-track-index="4">Caption""",
                """data-start="3" data-duration="9" data-track-index="4">Caption"""
            )
        );

        ToolResult<ApplyEditResponse> result = Add(PageElement(_file, length: 12), quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                _session.Scene.Duration.Value,
                Is.EqualTo(MediaTime.FromSeconds(12)),
                "as when a person adds the file"
            );
            Assert.That(
                result.Value!.Changes!.Where(c => c.Path == "$/Duration").Select(c => c.NewValue!.ToString()),
                Is.EqualTo(new[] { "00:00:12" })
            );
        }
    }

    // --- get_examples: the composition that its description holds adds the Elements that the description promises ---

    [Test]
    public void The_composition_example_adds_the_elements_its_description_promises()
    {
        using Beutl.Services.LibraryService library = TypeRegistration.CreateLibraryService();
        DeclarativeExample example = new SchemaGenerator(library)
            .GenerateExamples(nameFilter: "insert-html-composition")
            .Single();
        string html = HtmlPageVariablesTests.SamplePage(example);
        File.WriteAllText(_file, html);
        var patch = (JsonObject)example.Patch.DeepClone();
        patch["Elements"]![0]!["Objects"]![0]![nameof(HtmlClip.Source)] = _file;
        int pageLayer = patch["Elements"]![0]![nameof(Element.ZIndex)]!.GetValue<int>();

        ToolResult<ApplyEditResponse> result = new EditTools(_manager).ApplyEdit(
            patch: patch,
            schemaVersion: SchemaVersion.Current
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        // What the file says of each clip, and the row its track asks for, counted up from the page.
        (string Id, double Start, double Length, int Row)[] clips =
        [
            .. Regex
                .Matches(
                    html,
                    @"id=""(?<id>\w+)""[^>]*data-start=""(?<start>[\d.]+)"" data-duration=""(?<length>[\d.]+)"" data-track-index=""(?<track>\d+)"""
                )
                .Select(match =>
                    (
                        match.Groups["id"].Value,
                        double.Parse(match.Groups["start"].Value, System.Globalization.CultureInfo.InvariantCulture),
                        double.Parse(match.Groups["length"].Value, System.Globalization.CultureInfo.InvariantCulture),
                        pageLayer
                            + int.Parse(match.Groups["track"].Value, System.Globalization.CultureInfo.InvariantCulture)
                            + 1
                    )
                ),
        ];
        string[] expectedNames = ["film", .. clips.Select(clip => clip.Id)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clips.Select(clip => clip.Id), Is.EqualTo(new[] { "backdrop", "title", "logo", "caption" }));
            Assert.That(Names, Is.EquivalentTo(expectedNames));
            Assert.That(Named("film").ZIndex.Value, Is.EqualTo(pageLayer), "the page keeps its row");
            Assert.That(PageOf(Named("film")).ClipId.Value, Is.Empty);
            foreach ((string id, double clipStart, double length, int row) in clips)
            {
                Element element = Named(id);
                Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(clipStart)), id);
                Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(length)), id);
                Assert.That(element.ZIndex.Value, Is.EqualTo(row), id);
                Assert.That(
                    example.Description,
                    Does.Contain($"{id} on row {row}"),
                    $"the description says where {id} goes"
                );
            }

            Assert.That(example.Description, Does.Contain($"on row {pageLayer} "), "and where the page stays");

            foreach (string name in expectedNames)
            {
                Assert.That(
                    PageOf(Named(name)).Variables.Select(variable => (variable.Name.Value, variable.GetType().Name)),
                    Is.EqualTo(
                        new[]
                        {
                            ("title", nameof(HtmlTextVariable)),
                            ("titleSize", nameof(HtmlNumberVariable)),
                            ("caption", nameof(HtmlTextVariable)),
                            ("background", nameof(HtmlColorVariable)),
                            ("logoColor", nameof(HtmlColorVariable)),
                            ("showLogo", nameof(HtmlBooleanVariable)),
                        }
                    ),
                    name
                );
            }
        }
    }

    // --- Locks: no clip lands on a locked layer or over a locked Element, as no Element that an agent writes does ---

    // The layer that the clip "title" takes (track 2, counted up from the page).
    private const int TitleLayer = PageLayer + 3;

    private void LockLayer(int zIndex) =>
        _session.Invoke(() =>
            _session.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = zIndex }, IsLocked = { Value = true } })
        );

    // An Element that the scene holds already, as the person made it.
    private Element Place(string name, int layer, double start, double length, bool locked = false)
    {
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(length) },
            ZIndex = { Value = layer },
        };
        _session.Invoke(() =>
        {
            _session.Scene.AddChild(element, ElementOverlapHandling.Allow, autoAdjustDuration: false);
            element.IsLocked.Value = locked;
        });
        return element;
    }

    private void AssertNothingWasChanged(ToolResult<ApplyEditResponse> result, int steps, string[] elements)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(Names, Is.EqualTo(elements), "not even the page was added");
            Assert.That(_session.History.UndoCount, Is.EqualTo(steps), "and no step of history was made");
            Assert.That(File.ReadAllText(_file), Is.EqualTo(Composition), "the file was not written");
        }
    }

    [Test]
    public void A_locked_layer_that_a_clip_would_land_on_refuses_the_edit_and_changes_nothing()
    {
        LockLayer(TitleLayer);
        int steps = _session.History.UndoCount;

        ToolResult<ApplyEditResponse> result = Add();

        AssertNothingWasChanged(result, steps, []);
        Assert.That(
            result.Error!.Message,
            Does.Contain($"Layer {TitleLayer} is locked").And.Contain("'title'").And.Contain("film.html"),
            "the answer says which layer, and which clip of the file wanted it"
        );
        Assert.That(result.Error.Hint, Does.Contain("ZIndex"), "and what to change");
    }

    [Test]
    public void A_locked_element_that_a_clip_would_overlap_refuses_the_edit_and_changes_nothing()
    {
        // On the layer of the clip "title", which plays from 1 s to 5 s.
        Place("locked", TitleLayer, start: 3, length: 1, locked: true);
        int steps = _session.History.UndoCount;

        ToolResult<ApplyEditResponse> result = Add();

        AssertNothingWasChanged(result, steps, ["locked"]);
        Assert.That(
            result.Error!.Message,
            Does.Contain("would overlap locked element").And.Contain("'locked'").And.Contain("'title'")
        );
    }

    [Test]
    public void A_clip_whose_row_is_locked_only_where_it_does_not_play_is_placed_as_the_file_says()
    {
        LockLayer(PageLayer + 1);
        LockLayer(PageLayer + 8);
        // On the row of "title", after the clip has ended: nothing of the clip is over it.
        Place("locked", TitleLayer, start: 6, length: 2, locked: true);

        ToolResult<ApplyEditResponse> result = Add();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Names, Is.EquivalentTo([.. s_all, "locked"]));
            Assert.That(Named("title").ZIndex.Value, Is.EqualTo(TitleLayer), "on the layer that its track asks for");
        }
    }

    [Test]
    public void A_clip_may_share_its_row_and_its_time_with_an_unlocked_element_as_any_element_an_agent_inserts_may()
    {
        // Under the clip "title", on its layer and during its time.
        Element other = Place("other", TitleLayer, start: 2, length: 2);

        ToolResult<ApplyEditResponse> result = Add();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Names, Is.EquivalentTo([.. s_all, "other"]));
            Assert.That(Named("title").ZIndex.Value, Is.EqualTo(TitleLayer), "the clip is where the file puts it");
            Assert.That(other.ZIndex.Value, Is.EqualTo(TitleLayer), "and the Element that was there is where it was");
            Assert.That(other.Range, Is.EqualTo(new TimeRange(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2))));
        }
    }

    [Test]
    public void An_element_an_agent_inserts_over_an_unlocked_one_stays_where_it_is_written()
    {
        // The rule that the clips follow: nothing moves an Element that an agent inserted onto a row that another Element holds.
        Element other = Place("other", PageLayer, start: 0, length: 10);
        string plain = Path.Combine(_root, "card.html");
        File.WriteAllText(plain, "<!doctype html>\n<html><body><h1>Card</h1></body></html>\n");

        ToolResult<ApplyEditResponse> result = Add(PageElement(plain, "card"));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Named("card").ZIndex.Value, Is.EqualTo(PageLayer));
            Assert.That(other.ZIndex.Value, Is.EqualTo(PageLayer));
            Assert.That(Named("card").Range, Is.EqualTo(other.Range), "over it, as written");
        }
    }

    [Test]
    public void A_page_that_stays_one_element_is_not_refused_for_the_rows_its_clips_would_have_taken()
    {
        Add();
        // The first add put "title" on this layer. The second page is the same file, on the same layer as the first, so its clips would
        // take the rows of the first ones, which the lock covers; but a scene holds one placement of a file, so it makes no clips.
        LockLayer(TitleLayer);

        ToolResult<ApplyEditResponse> again = Add(PageElement(_file, "again", layer: PageLayer));

        Assert.That(again.IsSuccess, Is.True, again.Error?.Message);
        Assert.That(Names, Is.EquivalentTo([.. s_all, "again"]));
    }

    // An edit that takes the placement of a file away (the page and the clips) and inserts a page of the same file.
    private ToolResult<ApplyEditResponse> ReplacePlacement(JsonObject newPage)
    {
        var elements = new JsonArray();
        foreach (Element element in _session.Scene.Children)
        {
            elements.Add(new JsonObject { ["Id"] = element.Id.Value.ToString(), ["$delete"] = true });
        }

        elements.Add(newPage);
        return new EditTools(_manager).ApplyEdit(
            patch: new JsonObject { ["Elements"] = elements },
            schemaVersion: SchemaVersion.Current
        );
    }

    [Test]
    public void An_edit_that_replaces_the_placement_of_a_file_makes_the_clips_of_the_new_page()
    {
        Add();

        ToolResult<ApplyEditResponse> result = ReplacePlacement(PageElement(_file, "replaced", layer: 20));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                Names,
                Is.EquivalentTo(new[] { "replaced", "intro", "title", "logo", "caption" }),
                "the old page and its clips are gone"
            );
            Assert.That(PageOf(Named("replaced")).ClipId.Value, Is.Empty);
            Assert.That(Named("title").ZIndex.Value, Is.EqualTo(23), "counted up from the layer of the new page");
        }
    }

    [Test]
    public void An_edit_that_replaces_the_placement_of_a_file_is_checked_against_the_locks_for_the_clips_of_the_new_page()
    {
        Add();
        // The row of "title" for a page on layer 20. Nothing holds it, so the edit may delete what it deletes.
        LockLayer(23);
        int steps = _session.History.UndoCount;
        string[] before = Names;

        ToolResult<ApplyEditResponse> result = ReplacePlacement(PageElement(_file, "replaced", layer: 20));

        AssertNothingWasChanged(result, steps, before);
        Assert.That(result.Error!.Message, Does.Contain("Layer 23 is locked").And.Contain("'title'"));
    }

    [Test]
    public void Of_two_new_pages_of_one_file_only_the_first_makes_clips_so_only_its_rows_are_checked()
    {
        // The second page would take rows 42 to 45 if it made clips. It makes none, since the first has the clips of the file.
        LockLayer(43);

        ToolResult<ApplyEditResponse> result = new EditTools(_manager).ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(
                    PageElement(_file, "first", layer: 20),
                    PageElement(_file, "second", layer: 40)
                ),
            },
            schemaVersion: SchemaVersion.Current
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Names, Is.EquivalentTo(new[] { "first", "second", "intro", "title", "logo", "caption" }));
            Assert.That(PageOf(Named("first")).ClipId.Value, Is.Empty);
            Assert.That(PageOf(Named("second")).ClipId.Value, Is.Null, "it stays one page");
            Assert.That(Named("title").ZIndex.Value, Is.EqualTo(23), "the clips are those of the first page");
        }
    }

    // --- What the clips are drawn with, and what the call tells of it ---

    private static string WithNumberVariables =>
        Composition.Replace(
            """[{"id":"title","type":"string","default":"Hello"}]""",
            """[{"id":"title","type":"string","default":"Hello"},{"id":"size","type":"number","default":10},{"id":"scale","type":"number","default":1}]"""
        );

    [Test]
    public void A_variable_that_the_agent_animated_or_drove_by_an_expression_is_given_to_each_clip_whole_and_as_a_copy()
    {
        File.WriteAllText(_file, WithNumberVariables);
        JsonArray variables =
        [
            new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(HtmlNumberVariable)),
                ["Name"] = "size",
                ["Value"] = 12,
                ["Animations"] = new JsonObject
                {
                    ["Value"] = new JsonObject { ["$kf"] = new JsonArray(new JsonArray(0, 10), new JsonArray(2, 50)) },
                },
            },
            new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(HtmlNumberVariable)),
                ["Name"] = "scale",
                ["Value"] = 1,
                ["Expressions"] = new JsonObject { ["Value"] = "2.5f" },
            },
        ];

        ToolResult<ApplyEditResponse> result = Add(PageElement(_file, variables: variables));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        HtmlNumberVariable Variable(string element, string name) =>
            (HtmlNumberVariable)PageOf(Named(element)).Variables.Single(v => v.Name.Value == name);
        HtmlNumberVariable pageSize = Variable("film", "size");
        HtmlNumberVariable pageScale = Variable("film", "scale");
        using (Assert.EnterMultipleScope())
        {
            foreach (string name in s_all)
            {
                HtmlNumberVariable size = Variable(name, "size");
                HtmlNumberVariable scale = Variable(name, "scale");
                // Each clip shows at each scene time what the page showed (see the tests of the clock below).
                MediaTime start = Named(name).Start.Value;
                Assert.That(
                    size.Value.Expression,
                    Is.InstanceOf<IPropertyAnimation<float>>(),
                    $"{name}: the animation"
                );
                foreach (double offset in new[] { 0.0, 1.0, 2.0 })
                {
                    var at = new EvaluationContext(start + MediaTime.FromSeconds(offset));
                    Assert.That(
                        size.Value.Evaluate(at),
                        Is.EqualTo(pageSize.Value.Evaluate(at)).Within(1e-4f),
                        $"{name} at +{offset} s"
                    );
                }

                Assert.That(
                    scale.Value.Expression,
                    Is.InstanceOf<StringExpression<float>>(),
                    $"{name}: the expression"
                );
                Assert.That(scale.Value.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo(2.5f), name);
                if (name == "film")
                {
                    continue;
                }

                Assert.That(size, Is.Not.SameAs(pageSize), $"{name}: a variable is not shared by two Elements");
                Assert.That(size.Id.Value, Is.Not.EqualTo(pageSize.Id.Value), name);
                Assert.That(
                    size.Value.Expression,
                    Is.Not.SameAs(pageSize.Value.Expression),
                    $"{name}: nor is its animation"
                );
                Assert.That(scale, Is.Not.SameAs(pageScale), name);
                Assert.That(
                    scale.Value.Expression,
                    Is.Not.SameAs(pageScale.Value.Expression),
                    $"{name}: nor is its expression"
                );
            }

            Assert.That(
                File.ReadAllText(_file),
                Is.EqualTo(WithNumberVariables),
                "the file is not written for what was given at the add"
            );
        }
    }

    private static JsonObject NumberVariable(
        string name,
        double value,
        JsonObject? animations = null,
        JsonObject? expressions = null
    )
    {
        var variable = new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(HtmlNumberVariable)),
            ["Name"] = name,
            ["Value"] = value,
        };
        if (animations is not null)
        {
            variable["Animations"] = animations;
        }

        if (expressions is not null)
        {
            variable["Expressions"] = expressions;
        }

        return variable;
    }

    // 0 at the start, 1 at 4 s: a keyframe animation of the Value of a variable.
    private static JsonObject ZeroToOneOverFourSeconds(bool globalClock = false)
    {
        var value = new JsonObject { ["$kf"] = new JsonArray(new JsonArray(0, 0), new JsonArray(4, 1)) };
        if (globalClock)
        {
            value["UseGlobalClock"] = true;
        }

        return new JsonObject { ["Value"] = value };
    }

    private HtmlNumberVariable NumberVariableOf(string element, string name) =>
        (HtmlNumberVariable)PageOf(Named(element)).Variables.Single(v => v.Name.Value == name);

    // What the variable of an Element is, at a time of the scene.
    private float ShownAt(string element, string name, double seconds) =>
        NumberVariableOf(element, name).Value.Evaluate(new EvaluationContext(MediaTime.FromSeconds(seconds)));

    private double[] KeyTimesOf(string element, string name) =>
        [
            .. ((IKeyFrameAnimation)NumberVariableOf(element, name).Value.Expression!).KeyFrames.Select(k =>
                k.KeyTime.Value.ToSeconds()
            ),
        ];

    private static bool Says(ToolResult<ApplyEditResponse> result, params string[] parts) =>
        result.Value!.Validation!.Any(v => v.Message is { } message && parts.All(message.Contains));

    [Test]
    public void A_keyframed_variable_shows_in_each_clip_at_each_scene_time_what_the_page_showed()
    {
        File.WriteAllText(_file, WithNumberVariables);
        JsonArray variables = [NumberVariable("size", 0, animations: ZeroToOneOverFourSeconds())];

        ToolResult<ApplyEditResponse> result = Add(PageElement(_file, variables: variables), quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            // "logo" starts 2 s into the page: at 2 s of the scene the page showed 0.5, and so does the clip.
            Assert.That(ShownAt("logo", "size", 2), Is.EqualTo(0.5f).Within(1e-4f));
            Assert.That(ShownAt("logo", "size", 4), Is.EqualTo(1f).Within(1e-4f));
            foreach (string name in s_clips)
            {
                double start = Named(name).Start.Value.ToSeconds();
                foreach (double offset in new[] { 0.0, 0.5, 1.0, 2.0 })
                {
                    Assert.That(
                        ShownAt(name, "size", start + offset),
                        Is.EqualTo(ShownAt("film", "size", start + offset)).Within(1e-4f),
                        $"{name} at {start + offset} s"
                    );
                }
            }

            // The keyframes count from the start of the Element, so a clip holds them moved by the start of the page minus its own,
            // which puts the first one before the start of a clip that begins later than the page. The page keeps what the agent wrote.
            Assert.That(KeyTimesOf("film", "size"), Is.EqualTo(new[] { 0d, 4d }));
            Assert.That(KeyTimesOf("intro", "size"), Is.EqualTo(new[] { 0d, 4d }), "it starts with the page");
            Assert.That(KeyTimesOf("title", "size"), Is.EqualTo(new[] { -1d, 3d }));
            Assert.That(KeyTimesOf("logo", "size"), Is.EqualTo(new[] { -2d, 2d }));
            Assert.That(KeyTimesOf("caption", "size"), Is.EqualTo(new[] { -3d, 1d }));
            Assert.That(Says(result, "'size'", "keyframes", "moved"), Is.True, "and the call says so");
        }
    }

    [Test]
    public void A_keyframed_variable_on_the_global_clock_and_a_plain_value_are_copied_as_they_are()
    {
        File.WriteAllText(_file, WithNumberVariables);
        JsonArray variables =
        [
            NumberVariable("size", 0, animations: ZeroToOneOverFourSeconds(globalClock: true)),
            NumberVariable("scale", 3),
        ];

        ToolResult<ApplyEditResponse> result = Add(PageElement(_file, variables: variables), quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            foreach (string name in s_all)
            {
                Assert.That(
                    KeyTimesOf(name, "size"),
                    Is.EqualTo(new[] { 0d, 4d }),
                    $"{name}: the global clock counts from the start of the scene"
                );
                Assert.That(ShownAt(name, "size", 2), Is.EqualTo(0.5f).Within(1e-4f), name);
                Assert.That(NumberVariableOf(name, "scale").Value.Value, Is.EqualTo(3f), $"{name}: a plain value");
            }

            Assert.That(result.Value!.Validation!.Select(v => v.Message).OfType<string>(), Has.None.Contain("'size'"));
            Assert.That(result.Value.Validation!.Select(v => v.Message).OfType<string>(), Has.None.Contain("'scale'"));
        }
    }

    [Test]
    public void An_expression_is_copied_as_it_is_and_the_call_says_that_a_time_in_it_cannot_be_moved()
    {
        File.WriteAllText(_file, WithNumberVariables);
        JsonArray variables = [NumberVariable("scale", 1, expressions: new JsonObject { ["Value"] = "2.5f" })];

        ToolResult<ApplyEditResponse> result = Add(PageElement(_file, variables: variables), quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            foreach (string name in s_all)
            {
                var expression = NumberVariableOf(name, "scale").Value.Expression as StringExpression<float>;
                Assert.That(expression?.ExpressionString, Is.EqualTo("2.5f"), name);
            }

            Assert.That(Says(result, "'scale'", "expression", "as it is", "cannot be moved"), Is.True);
        }
    }

    [Test]
    public void A_variable_needs_no_note_when_every_clip_starts_with_the_page()
    {
        // One clip, which starts where the page does: nothing is moved, and no expression is shown at another time than the page's.
        File.WriteAllText(
            _file,
            WithNumberVariables
                .Replace(
                    """<section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>""",
                    string.Empty
                )
                .Replace(
                    """<section id="logo" class="clip" data-start="2" data-duration="5" data-track-index="3">Logo</section>""",
                    string.Empty
                )
                .Replace(
                    """<section id="caption" class="clip" data-start="3" data-duration="6" data-track-index="4">Caption</section>""",
                    string.Empty
                )
        );
        JsonArray variables =
        [
            NumberVariable("size", 0, animations: ZeroToOneOverFourSeconds()),
            NumberVariable("scale", 1, expressions: new JsonObject { ["Value"] = "2.5f" }),
        ];

        ToolResult<ApplyEditResponse> result = Add(PageElement(_file, variables: variables), quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Names, Is.EquivalentTo(new[] { "film", "intro" }));
            Assert.That(KeyTimesOf("intro", "size"), Is.EqualTo(new[] { 0d, 4d }));
            Assert.That(result.Value!.Validation!.Select(v => v.Message).OfType<string>(), Has.None.Contain("'size'"));
            Assert.That(result.Value.Validation!.Select(v => v.Message).OfType<string>(), Has.None.Contain("'scale'"));
        }
    }

    [Test]
    public void A_variable_that_the_file_does_not_declare_is_taken_off_the_page_and_the_call_says_so()
    {
        JsonArray variables =
        [
            new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(HtmlTextVariable)),
                ["Name"] = "ghost",
                ["Value"] = "boo",
            },
        ];

        ToolResult<ApplyEditResponse> result = Add(PageElement(_file, variables: variables), quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                PageOf(Named("film")).Variables.Select(v => v.Name.Value),
                Is.EqualTo(new[] { "title" }),
                "what the file declares"
            );
            Assert.That(
                result.Value!.Validation!.Any(v =>
                    v.Message is { } message && message.Contains("'ghost'") && message.Contains("taken off")
                ),
                Is.True
            );
        }
    }

    [Test]
    public void The_picture_of_a_video_and_its_sound_are_grouped_and_the_call_tells_the_group()
    {
        File.WriteAllText(
            _file,
            Composition.Replace(
                """<section id="logo" class="clip" data-start="2" data-duration="5" data-track-index="3">Logo</section>""",
                """<video id="demo" src="media/demo.mp4" data-start="2" data-duration="2" data-track-index="3" data-has-audio="true"></video>"""
            )
        );

        ToolResult<ApplyEditResponse> result = Add(quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Guid picture = Named("demo").Id.Value;
        Guid sound = Named("demo (audio)").Id.Value;
        ChangeSetEntry told = result.Value!.Changes!.Single(c => c.Path == "$/Groups");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_session.Scene.Groups.Single(), Is.EquivalentTo(new[] { picture, sound }));
            Assert.That(((JsonArray)told.OldValue!).Count, Is.EqualTo(0), "the scene had no group");
            string[] after = [.. ((JsonArray)told.NewValue!).Select(node => node!.GetValue<string>())];
            Assert.That(after, Has.Length.EqualTo(1));
            Assert.That(after[0].Split(':').Select(Guid.Parse), Is.EquivalentTo(new[] { picture, sound }));
        }
    }
}
