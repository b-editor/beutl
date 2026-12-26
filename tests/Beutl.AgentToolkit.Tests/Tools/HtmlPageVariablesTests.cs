using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;

namespace Beutl.AgentToolkit.Tests.Tools;

/// <summary>
/// A page that an agent places has a variable for each declaration in its data-composition-variables, as a page that a person adds has:
/// the HtmlClip that apply_edit adds, or gives another Source, gets the ones that it has none for, in the step of history of the edit.
/// </summary>
[TestFixture]
public sealed class HtmlPageVariablesTests
{
    private const string Page = """
        <!doctype html>
        <html data-composition-variables='[
          {"id":"title","type":"string","label":"Title","default":"Hello"},
          {"id":"size","type":"number","label":"Size","default":48},
          {"id":"accent","type":"color","label":"Accent","default":"#112233"},
          {"id":"show","type":"boolean","label":"Show","default":true},
          {"id":"theme","type":"enum","label":"Theme","default":"dark"}
        ]'>
        <body><h1>Card</h1></body>
        </html>
        """;

    // Another page: it declares title and size (with another type) and headline, and not the rest.
    private const string SecondPage = """
        <!doctype html>
        <html data-composition-variables='[
          {"id":"title","type":"string","default":"Second"},
          {"id":"size","type":"string","default":"large"},
          {"id":"headline","type":"string","default":"News"}
        ]'>
        <body></body>
        </html>
        """;

    private static readonly string[] s_declared = ["title", "size", "accent", "show", "theme"];

    private static readonly string[] s_defaults =
    [
        "title=text Hello",
        "size=number 48",
        "accent=color #ff112233",
        "show=boolean True",
        "theme=text dark",
    ];

    private string _root = null!;
    private string _page = null!;
    private string _second = null!;
    private FileSessionSource _source = null!;
    private AgentSessionManager _manager = null!;
    private FileEditingSession _session = null!;

    [SetUp]
    public void SetUp()
    {
        _root = TestWorkspace.CreateDirectory();
        _page = Path.Combine(_root, "card.html");
        _second = Path.Combine(_root, "second.html");
        File.WriteAllText(_page, Page);
        File.WriteAllText(_second, SecondPage);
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

    [Test]
    public void An_added_page_has_a_variable_for_each_declaration_at_its_default()
    {
        ToolResult<ApplyEditResponse> result = Add(_page);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(Describe(Clip()), Is.EqualTo(s_defaults));
    }

    [Test]
    public void The_answer_names_the_variables_it_made_and_stays_in_full()
    {
        ToolResult<ApplyEditResponse> result = Add(_page);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ApplyEditResponse response = result.Value!;
        HtmlClip clip = Clip();
        AppliedEntityId[] variables =
        [
            .. response.CreatedIds.Where(created => created.Path.Contains("/Variables[", StringComparison.Ordinal)),
        ];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(variables.Select(created => created.Name), Is.EqualTo(s_declared));
            Assert.That(
                variables.Select(created => created.Id),
                Is.EqualTo(clip.Variables.Select(v => v.Id.Value.ToString()))
            );
            Assert.That(
                variables[0].Path,
                Is.EqualTo(
                    $"$/Elements[Id={PlacedElement().Id.Value}]/Objects[Id={clip.Id.Value}]/Variables[Id={variables[0].Id}]"
                )
            );
            Assert.That(variables[0].Type, Does.EndWith(":HtmlTextVariable"));
            // Told as what the edit inserted: no change of its own, and the Element it wrote is the one that holds them.
            Assert.That(response.Operations, Is.EquivalentTo(new Dictionary<string, int> { ["insert-child"] = 1 }));
            JsonObject written = InsertedClip(response);
            Assert.That(
                ((JsonArray)written[nameof(HtmlClip.Variables)]!).Select(v => v!["Name"]!.GetValue<string>()),
                Is.EqualTo(s_declared)
            );
            Assert.That(response.Hint, Is.Null, "the answer to adding one page is still the full one");
        }
    }

    [Test]
    public void The_quiet_answer_names_them_too()
    {
        ToolResult<ApplyEditResponse> result = Add(_page, quiet: true);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(
            result
                .Value!.CreatedIds.Where(created => created.Path.Contains("/Variables[", StringComparison.Ordinal))
                .Select(created => created.Name),
            Is.EqualTo(s_declared)
        );
    }

    [Test]
    public void A_variable_that_the_edit_gives_keeps_its_value_animation_expression_and_link()
    {
        Guid holder = Guid.NewGuid();
        var patch = new JsonObject
        {
            [nameof(Scene.Inputs)] = new JsonArray(
                new JsonObject
                {
                    ["Name"] = "Accent",
                    [nameof(SceneInput.Holder)] = new JsonObject
                    {
                        ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TextBlock)),
                        ["Id"] = holder.ToString(),
                        [nameof(TextBlock.Text)] = "From the input",
                    },
                    [nameof(SceneInput.PropertyNames)] = new JsonArray(nameof(TextBlock.Text)),
                }
            ),
            ["Elements"] = new JsonArray(
                PageElement(
                    _page,
                    variables:
                    [
                        Variable(
                            typeof(HtmlTextVariable),
                            "title",
                            extra: new JsonObject
                            {
                                ["Expressions"] = new JsonObject
                                {
                                    [nameof(HtmlTextVariable.Value)] = new JsonObject
                                    {
                                        ["ObjectId"] = holder.ToString(),
                                        ["PropertyPath"] = nameof(TextBlock.Text),
                                    },
                                },
                            }
                        ),
                        Variable(
                            typeof(HtmlNumberVariable),
                            "size",
                            12,
                            new JsonObject
                            {
                                ["Animations"] = new JsonObject
                                {
                                    [nameof(HtmlNumberVariable.Value)] = new JsonObject
                                    {
                                        ["$kf"] = new JsonArray(new JsonArray(0, 10), new JsonArray(2, 50)),
                                    },
                                },
                            }
                        ),
                        Variable(typeof(HtmlColorVariable), "accent", "#ff445566"),
                        Variable(
                            typeof(HtmlBooleanVariable),
                            "show",
                            true,
                            new JsonObject
                            {
                                ["Expressions"] = new JsonObject { [nameof(HtmlBooleanVariable.Value)] = "false" },
                            }
                        ),
                    ]
                )
            ),
        };

        ToolResult<ApplyEditResponse> result = Apply(patch);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        HtmlClip clip = Clip();
        var title = (HtmlTextVariable)clip.Variables.Single(v => v.Name.Value == "title");
        var size = (HtmlNumberVariable)clip.Variables.Single(v => v.Name.Value == "size");
        var accent = (HtmlColorVariable)clip.Variables.Single(v => v.Name.Value == "accent");
        var show = (HtmlBooleanVariable)clip.Variables.Single(v => v.Name.Value == "show");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                clip.Variables.Select(v => v.Name.Value),
                Is.EquivalentTo(s_declared),
                "no second one for a name that was given"
            );
            Assert.That(title.Value.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo("From the input"));
            Assert.That(title.Value.Expression, Is.InstanceOf<IReferenceExpression>());
            Assert.That(size.Value.Expression, Is.InstanceOf<IPropertyAnimation<float>>());
            Assert.That(
                size.Value.Evaluate(new EvaluationContext(MediaTime.FromSeconds(2))),
                Is.EqualTo(50f).Within(1e-3f)
            );
            Assert.That(accent.Value.Value.ToString(), Is.EqualTo("#ff445566"));
            Assert.That(show.Value.Expression, Is.InstanceOf<StringExpression<bool>>());
            Assert.That(
                clip.Variables.Single(v => v.Name.Value == "theme"),
                Is.InstanceOf<HtmlTextVariable>(),
                "the rest are made"
            );
        }
    }

    [Test]
    public void A_variable_given_with_another_type_than_the_declared_one_is_kept_as_given()
    {
        ToolResult<ApplyEditResponse> result = Add(_page, [Variable(typeof(HtmlTextVariable), "size", "big")]);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        HtmlClip clip = Clip();
        Assert.That(
            Describe(clip),
            Is.EquivalentTo(
                new[]
                {
                    "size=text big",
                    "title=text Hello",
                    "accent=color #ff112233",
                    "show=boolean True",
                    "theme=text dark",
                }
            )
        );
    }

    [Test]
    public void A_variable_that_the_page_does_not_declare_stays()
    {
        ToolResult<ApplyEditResponse> result = Add(_page, [Variable(typeof(HtmlTextVariable), "ghost", "boo")]);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(Describe(Clip()), Is.EquivalentTo(s_defaults.Append("ghost=text boo")));
    }

    [TestCase("missing.html")]
    [TestCase("folder-without-a-page")]
    [TestCase("folder-whose-page-is-a-folder")]
    public void A_page_that_is_missing_or_cannot_be_read_changes_nothing_and_fails_nothing(string name)
    {
        string path = Path.Combine(_root, name);
        if (name == "folder-without-a-page")
        {
            Directory.CreateDirectory(path);
        }
        else if (name == "folder-whose-page-is-a-folder")
        {
            Directory.CreateDirectory(Path.Combine(path, "index.html"));
        }

        ToolResult<ApplyEditResponse> result = Add(path, [Variable(typeof(HtmlTextVariable), "title", "Mine")]);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(Describe(Clip()), Is.EqualTo(new[] { "title=text Mine" }));
    }

    [Test]
    public void A_file_that_cannot_be_read_changes_nothing_and_fails_nothing()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("A file mode takes reading away on Unix only.");
            return;
        }

        File.SetUnixFileMode(_page, UnixFileMode.None);
        try
        {
            try
            {
                _ = File.ReadAllText(_page);
                Assert.Ignore("This user reads a file whose mode forbids it, as root does.");
            }
            catch (UnauthorizedAccessException) { }

            ToolResult<ApplyEditResponse> result = Add(_page);

            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(Clip().Variables, Is.Empty);
        }
        finally
        {
            File.SetUnixFileMode(_page, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Test]
    public void Adding_the_page_is_one_step_of_history_with_its_variables()
    {
        int steps = _session.History.UndoCount;
        Add(_page);
        Guid[] ids = [.. Clip().Variables.Select(v => v.Id.Value)];

        Assert.That(_session.History.UndoCount, Is.EqualTo(steps + 1), "one step for the page and its variables");
        Assert.That(_session.History.Undo(), Is.True);
        Assert.That(_session.Scene.Children, Is.Empty);
        Assert.That(_session.History.Redo(), Is.True);
        Assert.That(Clip().Variables.Select(v => v.Id.Value), Is.EqualTo(ids));
        Assert.That(Describe(Clip()), Is.EqualTo(s_defaults));
    }

    [Test]
    public void Giving_another_source_adds_the_declarations_of_the_new_page_and_keeps_the_rest()
    {
        Add(_page);
        HtmlClip clip = Clip();
        Dictionary<string, Guid> before = clip.Variables.ToDictionary(v => v.Name.Value, v => v.Id.Value);

        ToolResult<ApplyEditResponse> result = SetSource(clip, _second);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            // "title" keeps its value, "size" gives way to the type that the new page declares, "headline" is new, and what the new page
            // does not declare stays.
            Assert.That(
                Describe(clip),
                Is.EquivalentTo(
                    new[]
                    {
                        "title=text Hello",
                        "size=text large",
                        "headline=text News",
                        "accent=color #ff112233",
                        "show=boolean True",
                        "theme=text dark",
                    }
                )
            );
            foreach (string name in new[] { "title", "accent", "show", "theme" })
            {
                Assert.That(clip.Variables.Single(v => v.Name.Value == name).Id.Value, Is.EqualTo(before[name]), name);
            }
        }
    }

    [Test]
    public void The_answer_to_another_source_tells_what_became_of_the_variables()
    {
        Add(_page);
        HtmlClip clip = Clip();
        string oldSize = clip.Variables.Single(v => v.Name.Value == "size").Id.Value.ToString();

        ToolResult<ApplyEditResponse> result = SetSource(clip, _second, quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ApplyEditResponse response = result.Value!;
        string list = $"$/Elements[Id={PlacedElement().Id.Value}]/Objects[Id={clip.Id.Value}]/Variables";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                response.CreatedIds.Select(created => (created.Name, created.Path)),
                Is.EquivalentTo(
                    clip.Variables.Where(v => v.Name.Value is "size" or "headline")
                        .Select(v => (v.Name.Value, $"{list}[Id={v.Id.Value}]"))
                )
            );
            Assert.That(
                response.Operations,
                Is.EquivalentTo(
                    new Dictionary<string, int>
                    {
                        ["set-property"] = 1,
                        ["insert-child"] = 2,
                        ["remove-child"] = 1,
                    }
                )
            );
            ChangeSetEntry removed = response.Changes!.Single(c => c.Operation == "remove-child");
            Assert.That((removed.Path, removed.TargetId), Is.EqualTo((list, oldSize)));
            Assert.That(removed.OldValue!["Name"]!.GetValue<string>(), Is.EqualTo("size"));
            Assert.That(
                response.Changes!.Where(c => c.Operation == "insert-child").Select(c => (c.Path, c.Index)),
                Is.All.Matches<(string Path, int? Index)>(change => change.Path == list && change.Index >= 0)
            );
        }
    }

    [Test]
    public void One_undo_takes_back_the_new_source_and_the_variables_that_came_with_it()
    {
        Add(_page);
        HtmlClip clip = Clip();
        (string, Guid)[] before = [.. clip.Variables.Select(v => (v.Name.Value, v.Id.Value))];
        SetSource(clip, _second);
        (string, Guid)[] after = [.. clip.Variables.Select(v => (v.Name.Value, v.Id.Value))];

        Assert.That(_session.History.Undo(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clip.Source.Value!.Uri.LocalPath, Is.EqualTo(_page));
            Assert.That(clip.Variables.Select(v => (v.Name.Value, v.Id.Value)), Is.EquivalentTo(before));
            Assert.That(Describe(clip), Is.EquivalentTo(s_defaults));
        }

        Assert.That(_session.History.Redo(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clip.Source.Value!.Uri.LocalPath, Is.EqualTo(_second));
            Assert.That(clip.Variables.Select(v => (v.Name.Value, v.Id.Value)), Is.EquivalentTo(after));
        }
    }

    [Test]
    public void A_variable_that_the_edit_changes_with_the_source_keeps_its_value_whatever_its_type()
    {
        Add(_page);
        HtmlClip clip = Clip();
        Guid size = clip.Variables.Single(v => v.Name.Value == "size").Id.Value;

        ToolResult<ApplyEditResponse> result = SetSource(
            clip,
            _second,
            variables:
            [
                new JsonObject { ["Id"] = size.ToString(), [nameof(HtmlNumberVariable.Value)] = 72 },
                Variable(typeof(HtmlTextVariable), "headline", "Mine"),
            ]
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Describe(clip), Does.Contain("size=number 72").And.Contain("headline=text Mine"));
            Assert.That(clip.Variables.Select(v => v.Name.Value), Is.Unique);
        }
    }

    [Test]
    public void A_variable_given_with_a_new_source_takes_the_place_of_the_one_of_its_name()
    {
        Add(_page);
        HtmlClip clip = Clip();
        string title = clip.Variables.Single(v => v.Name.Value == "title").Id.Value.ToString();

        // Given without an Id: a second one of the name would be one that the page never reads.
        ToolResult<ApplyEditResponse> result = SetSource(
            clip,
            _second,
            variables: [Variable(typeof(HtmlTextVariable), "title", "Mine")],
            quiet: false
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clip.Variables.Select(v => v.Name.Value), Is.Unique);
            Assert.That(Describe(clip), Does.Contain("title=text Mine").And.Contain("size=text large"));
            Assert.That(
                result.Value!.Changes!.Where(c => c.Operation == "remove-child").Select(c => c.TargetId),
                Does.Contain(title)
            );
        }

        // A name that the new page does not declare is the agent's own, so both of them stay.
        ToolResult<ApplyEditResponse> undeclared = SetSource(
            clip,
            _page,
            variables: [Variable(typeof(HtmlTextVariable), "headline", "Again")]
        );

        Assert.That(undeclared.IsSuccess, Is.True, undeclared.Error?.Message);
        Assert.That(clip.Variables.Count(v => v.Name.Value == "headline"), Is.EqualTo(2));
    }

    [Test]
    public void The_same_source_or_an_edit_of_something_else_brings_no_variable_back()
    {
        Add(_page);
        HtmlClip clip = Clip();
        Guid removed = clip.Variables.Single(v => v.Name.Value == "theme").Id.Value;
        ToolResult<ApplyEditResponse> delete = SetObject(
            clip,
            new JsonObject
            {
                [nameof(HtmlClip.Variables)] = new JsonArray(
                    new JsonObject { ["Id"] = removed.ToString(), ["$delete"] = true }
                ),
            }
        );
        Assert.That(delete.IsSuccess, Is.True, delete.Error?.Message);

        ToolResult<ApplyEditResponse> same = SetSource(clip, _page);
        ToolResult<ApplyEditResponse> moved = Apply(
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject { ["Id"] = PlacedElement().Id.Value.ToString(), [nameof(Element.Start)] = 1 }
                ),
            }
        );

        Assert.That(same.IsSuccess, Is.True, same.Error?.Message);
        Assert.That(moved.IsSuccess, Is.True, moved.Error?.Message);
        Assert.That(clip.Variables.Select(v => v.Name.Value), Is.EqualTo(new[] { "title", "size", "accent", "show" }));
    }

    [Test]
    public void A_clip_added_to_an_element_that_is_there_gets_them()
    {
        ToolResult<ApplyEditResponse> first = Apply(
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                        [nameof(Element.Start)] = 0,
                        [nameof(Element.Length)] = 2,
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject { ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TextBlock)) }
                        ),
                    }
                ),
            }
        );
        Assert.That(first.IsSuccess, Is.True, first.Error?.Message);
        Element element = _session.Scene.Children.Single();

        ToolResult<ApplyEditResponse> result = Apply(
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        ["Id"] = element.Id.Value.ToString(),
                        [nameof(Element.Objects)] = new JsonArray(Clip(_page)),
                    }
                ),
            }
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        HtmlClip clip = element.Objects.OfType<HtmlClip>().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Describe(clip), Is.EqualTo(s_defaults));
            Assert.That(
                result
                    .Value!.CreatedIds.Where(c => c.Path.Contains("/Variables[", StringComparison.Ordinal))
                    .Select(c => c.Name),
                Is.EqualTo(s_declared)
            );
        }
    }

    [Test]
    public void A_clip_inside_a_group_gets_them()
    {
        ToolResult<ApplyEditResponse> result = Apply(
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                        [nameof(Element.Start)] = 0,
                        [nameof(Element.Length)] = 2,
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject { ["$type"] = IdentityHelper.WriteDiscriminator(typeof(PortalObject)) },
                            new JsonObject
                            {
                                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(DrawableGroup)),
                                [nameof(DrawableGroup.Children)] = new JsonArray(Clip(_page)),
                            }
                        ),
                    }
                ),
            }
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        HtmlClip clip = _session
            .Scene.Children.Single()
            .Objects.OfType<DrawableGroup>()
            .Single()
            .Children.OfType<HtmlClip>()
            .Single();
        Assert.That(Describe(clip), Is.EqualTo(s_defaults));
    }

    [Test]
    public void A_rejected_edit_leaves_nothing_behind()
    {
        int steps = _session.History.UndoCount;
        JsonObject broken = PageElement(_page);
        broken[nameof(Element.Length)] = -1;

        ToolResult<ApplyEditResponse> result = Apply(
            new JsonObject { ["Elements"] = new JsonArray(PageElement(_page), broken) }
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(_session.Scene.Children, Is.Empty);
            Assert.That(_session.History.UndoCount, Is.EqualTo(steps));
            Assert.That(File.ReadAllText(_page), Is.EqualTo(Page), "the page is not written");
        }
    }

    [Test]
    public void A_project_that_holds_a_page_without_variables_opens_and_reloads_as_it_was_saved()
    {
        var element = new Element { Start = { Value = MediaTime.Zero }, Length = { Value = MediaTime.FromSeconds(2) } };
        element.AddObject(new HtmlClip { Source = { Value = HtmlSource.Open(_page) } });
        _session.Invoke(() =>
            _session.Scene.AddChild(element, ElementOverlapHandling.Allow, autoAdjustDuration: false)
        );
        _session.Save(skipConflictCheck: false);

        FileEditingSession opened = _source.OpenProject(_session.Project.Uri!.LocalPath);

        Assert.That(opened.Scene.Children.Single().Objects.OfType<HtmlClip>().Single().Variables, Is.Empty);
        ToolResult<ReloadFromDiskResponse> reloaded = new EditTools(_manager).ReloadFromDisk();
        Assert.That(reloaded.IsSuccess, Is.True, reloaded.Error?.Message);
        Assert.That(opened.Scene.Children.Single().Objects.OfType<HtmlClip>().Single().Variables, Is.Empty);
    }

    [Test]
    public void A_live_session_behaves_the_same()
    {
        Scene scene = TestWorkspace.CreateScene();
        using RecordingPipeline recording = RecordingPipeline.Create(scene);
        AgentSessionManager manager = TestSessions.CreateManager(
            LiveEditingSession.Create(new FakeLiveBinding(scene, recording.History), TestFonts.Manager)
        );

        ToolResult<ApplyEditResponse> result = new EditTools(manager).ApplyEdit(
            patch: new JsonObject { ["Elements"] = new JsonArray(PageElement(_page)) },
            schemaVersion: SchemaVersion.Current
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        HtmlClip clip = scene.Children.Single().Objects.OfType<HtmlClip>().Single();
        Assert.That(Describe(clip), Is.EqualTo(s_defaults));
        Assert.That(recording.History.Undo(), Is.True);
        Assert.That(scene.Children, Is.Empty);
    }

    [Test]
    public void A_composition_gets_the_variables_it_got_before_and_no_more()
    {
        string film = Path.Combine(_root, "film.html");
        File.WriteAllText(
            film,
            """
            <!doctype html>
            <html data-composition-variables='[{"id":"title","type":"string","default":"Hello"}]'>
            <body>
            <div data-composition-id="main" data-start="0" data-duration="8" data-width="640" data-height="360">
              <h1 id="heading" data-start="0" data-duration="3" data-track-index="1">Heading</h1>
              <video id="demo" src="media/demo.mp4" data-start="2" data-duration="2" data-track-index="2"></video>
            </div>
            </body>
            </html>
            """
        );

        ToolResult<ApplyEditResponse> result = Add(film, quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Element[] elements = [.. _session.Scene.Children];
        Assert.That(elements, Has.Length.EqualTo(3), "the page, the heading and the video");
        using (Assert.EnterMultipleScope())
        {
            foreach (Element element in elements)
            {
                HtmlClip clip = element.Objects.OfType<HtmlClip>().Single();
                // A media clip is Beutl's own media Element, whose disabled HtmlClip has no variables.
                Assert.That(
                    clip.Variables.Select(v => v.Name.Value),
                    Is.EqualTo(clip.IsEnabled.Value ? ["title"] : Array.Empty<string>())
                );
            }

            Assert.That(
                result.Value!.CreatedIds.Count(created =>
                    created.Path.Contains("/Variables[", StringComparison.Ordinal)
                ),
                Is.EqualTo(elements.Sum(e => e.Objects.OfType<HtmlClip>().Sum(c => c.Variables.Count)))
            );
        }

        // A file that is placed already stays one page, which is a page as any other.
        ToolResult<ApplyEditResponse> again = Add(film);
        Assert.That(again.IsSuccess, Is.True, again.Error?.Message);
        HtmlClip page = _session.Scene.Children.Except(elements).Single().Objects.OfType<HtmlClip>().Single();
        Assert.That(page.ClipId.Value, Is.Null);
        Assert.That(page.Variables.Select(v => v.Name.Value), Is.EqualTo(new[] { "title" }));
    }

    [TestCase("insert-html-clip")]
    [TestCase("insert-html-composition")]
    public void The_sample_page_declares_variables_of_several_types_and_reads_each_of_them(string exampleName)
    {
        string html = SamplePageOf(exampleName);

        IReadOnlyList<HtmlVariableDeclaration> declarations = HtmlVariableDeclaration.ReadMarkup(html);
        string style = Content(html, "style");
        string script = Content(html, "script");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                html,
                Does.Contain("<html data-composition-variables='"),
                "declared on the root element, as HyperFrames documents"
            );
            Assert.That(
                declarations.Select(d => d.Type).Distinct(),
                Is.EquivalentTo(new[] { "string", "number", "color", "boolean" })
            );
            Assert.That(declarations.Select(d => d.Label), Is.All.Not.Null.And.All.Not.Empty);
            // The page binds its text and its styles as HyperFrames documents, which Beutl applies, so its script reads only what
            // the markup cannot say.
            Assert.That(
                script,
                Does.Contain("window.__hyperframes.getVariables()")
                    .And.Not.Contain("setProperty")
                    .And.Not.Contain("data-var-text")
            );
            foreach (HtmlVariableDeclaration declaration in declarations)
            {
                bool read = declaration.Type switch
                {
                    // The element holds the default as its own text.
                    "string" => Regex.IsMatch(
                        html,
                        $@"data-var-text=""{declaration.Id}""[^>]*>{Regex.Escape(declaration.Default!.Value.GetString()!)}<"
                    ),
                    "boolean" => Regex.IsMatch(script, $@"\bv\.{declaration.Id}\b"),
                    _ => style.Contains($"var(--{declaration.Id})", StringComparison.Ordinal),
                };
                Assert.That(read, Is.True, $"the page reads {declaration.Id}");
            }
        }
    }

    // A clip uses a variable where its id is the whole value of an attribute of the clip, or where a style of the clip reads var(--id).
    [Test]
    public void Each_text_color_and_size_variable_of_the_sample_composition_is_tied_to_one_clip()
    {
        string html = SamplePageOf("insert-html-composition");
        // The clips of the sample hold nothing but text, so their tags hold all their attributes.
        (string Id, string Tag)[] clips =
        [
            .. Regex
                .Matches(html, @"<\w+ id=""(?<id>\w+)"" class=""clip""[^>]*>")
                .Select(m => (m.Groups["id"].Value, m.Value)),
        ];
        (string Selector, string Body)[] rules =
        [
            .. Regex
                .Matches(Content(html, "style"), @"(?<selector>[^{}]+)\{(?<body>[^{}]*)\}")
                .Select(m => (m.Groups["selector"].Value.Trim(), m.Groups["body"].Value)),
        ];

        HtmlVariableDeclaration[] shown = [.. HtmlVariableDeclaration.ReadMarkup(html).Where(d => d.Type != "boolean")];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(clips.Select(clip => clip.Id), Is.EqualTo(new[] { "backdrop", "title", "logo", "caption" }));
            Assert.That(
                shown.Select(d => d.Id),
                Is.EquivalentTo(new[] { "title", "titleSize", "caption", "background", "logoColor" })
            );
            foreach (HtmlVariableDeclaration declaration in shown)
            {
                string[] styled =
                [
                    .. rules
                        .Where(rule => rule.Body.Contains($"var(--{declaration.Id})", StringComparison.Ordinal))
                        .Select(rule => rule.Selector),
                ];
                string[] tied =
                [
                    .. clips
                        .Where(clip =>
                            clip.Tag.Contains($"=\"{declaration.Id}\"", StringComparison.Ordinal)
                            || styled.Contains($"#{clip.Id}")
                        )
                        .Select(clip => clip.Id),
                ];
                Assert.That(tied, Has.Length.EqualTo(1), declaration.Id);
                Assert.That(
                    styled,
                    Is.SubsetOf(clips.Select(clip => $"#{clip.Id}")),
                    $"{declaration.Id} is styled by no rule of the page"
                );
            }
        }
    }

    // What the description of an example holds as the page to save.
    internal static string SamplePage(DeclarativeExample example)
    {
        int start = example.Description.IndexOf("<!doctype html>", StringComparison.Ordinal);
        int end = example.Description.IndexOf("</html>", StringComparison.Ordinal) + "</html>".Length;
        Assert.That(start, Is.GreaterThan(0), "the description holds the page");
        return example.Description[start..end];
    }

    private static string SamplePageOf(string exampleName)
    {
        using LibraryService library = TypeRegistration.CreateLibraryService();
        return SamplePage(new SchemaGenerator(library).GenerateExamples(nameFilter: exampleName).Single());
    }

    // What is between the tags of the one element of this name.
    private static string Content(string html, string element) =>
        Regex.Match(html, $"<{element}>(?<content>.*)</{element}>", RegexOptions.Singleline).Groups["content"].Value;

    private Element PlacedElement() => _session.Scene.Children.Single();

    private HtmlClip Clip() => PlacedElement().Objects.OfType<HtmlClip>().Single();

    private static string[] Describe(HtmlClip clip) =>
        [
            .. clip.Variables.Select(variable =>
                $"{variable.Name.Value}={variable switch
    {
        HtmlTextVariable text => $"text {text.Value.Value}",
        HtmlNumberVariable number => $"number {number.Value.Value.ToString(CultureInfo.InvariantCulture)}",
        HtmlColorVariable color => $"color {color.Value.Value}",
        HtmlBooleanVariable boolean => $"boolean {boolean.Value.Value}",
        _ => "unknown",
    }}"
            ),
        ];

    private static JsonObject Variable(Type type, string name, JsonNode? value = null, JsonObject? extra = null)
    {
        var variable = new JsonObject { ["$type"] = IdentityHelper.WriteDiscriminator(type), ["Name"] = name };
        if (value is not null)
        {
            variable["Value"] = value;
        }

        foreach (KeyValuePair<string, JsonNode?> pair in extra ?? [])
        {
            variable[pair.Key] = pair.Value?.DeepClone();
        }

        return variable;
    }

    // What an agent writes to place a page: no Id.
    private static JsonObject Clip(string file, JsonArray? variables = null)
    {
        var clip = new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(HtmlClip)),
            [nameof(HtmlClip.Source)] = file,
        };
        if (variables is not null)
        {
            clip[nameof(HtmlClip.Variables)] = variables;
        }

        return clip;
    }

    private static JsonObject PageElement(string file, JsonArray? variables = null) =>
        new()
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
            [nameof(Element.Start)] = 0,
            [nameof(Element.Length)] = 4,
            [nameof(Element.Objects)] = new JsonArray(Clip(file, variables)),
        };

    private ToolResult<ApplyEditResponse> Apply(JsonObject patch, bool? quiet = null) =>
        new EditTools(_manager).ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current, quiet: quiet);

    private ToolResult<ApplyEditResponse> Add(string file, JsonArray? variables = null, bool? quiet = null) =>
        Apply(new JsonObject { ["Elements"] = new JsonArray(PageElement(file, variables)) }, quiet);

    private ToolResult<ApplyEditResponse> SetObject(HtmlClip clip, JsonObject changes, bool? quiet = null)
    {
        changes["Id"] = clip.Id.Value.ToString();
        return Apply(
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        ["Id"] = PlacedElement().Id.Value.ToString(),
                        [nameof(Element.Objects)] = new JsonArray(changes),
                    }
                ),
            },
            quiet
        );
    }

    private ToolResult<ApplyEditResponse> SetSource(
        HtmlClip clip,
        string file,
        JsonArray? variables = null,
        bool? quiet = null
    )
    {
        var changes = new JsonObject { [nameof(HtmlClip.Source)] = file };
        if (variables is not null)
        {
            changes[nameof(HtmlClip.Variables)] = variables;
        }

        return SetObject(clip, changes, quiet);
    }

    // The clip that the change of an added Element holds.
    private static JsonObject InsertedClip(ApplyEditResponse response) =>
        (JsonObject)
            response.Changes!.Single(change => change.Operation == "insert-child").NewValue![nameof(Element.Objects)]![
                0
            ]!;
}
