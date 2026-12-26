using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Editor.Html;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Tools;

[TestFixture]
public sealed class HtmlCompositionToolsTests
{
    private const string Composition = """
        <!doctype html>
        <html>
        <head>
        <style>#root { position: relative; width: 640px; height: 360px; } .clip { position: absolute; inset: 0; }</style>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="10" data-width="640" data-height="360">
          <section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">Intro</section>
          <section id="title" class="clip" data-start="1" data-duration="4" data-track-index="2">Title</section>
        </div>
        </body>
        </html>
        """;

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

    private void Place()
    {
        HtmlCompositionImport import = HtmlCompositionImporter.Prepare(_file);
        _session.Invoke(() =>
            HtmlCompositionImporter.Add(
                _session.Scene,
                import,
                e => ElementFileNaming.GetUri(_session.Scene.Uri!, e.Id.Value),
                autoAdjustDuration: true
            )
        );
    }

    private Element Named(string name) => _session.Scene.Children.Single(e => e.Name.Value == name);

    [Test]
    public void A_tool_that_moves_an_element_writes_the_start_of_its_clip_to_the_composition_by_the_time_it_returns()
    {
        Place();

        _session.Invoke(() => Named("intro").Start.Value = MediaTime.FromSeconds(1.5));

        string written = File.ReadAllText(_file);
        Assert.That(
            written,
            Is.EqualTo(
                Composition.Replace(
                    """<section id="intro" class="clip" data-start="0" data-duration="3" data-track-index="1">""",
                    """<section id="intro" class="clip" data-start="1.5" data-duration="3" data-track-index="1">"""
                )
            )
        );
    }

    [Test]
    public void Reload_from_disk_leaves_a_copy_of_the_element_of_a_clip_alone_and_lists_it_once()
    {
        Place();
        HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(_file, File.ReadAllText(_file));
        Element copy = HtmlCompositionElements.Create(
            plan,
            plan.Elements.Single(e => e.ClipId == "intro" && e.Role == HtmlElementRole.Clip)
        );
        copy.Name.Value = "intro copy";
        _session.Invoke(() => _session.Scene.Children.Add(copy));
        // The scene is saved with the copy, as the files that reload_from_disk reads again.
        _session.Save(skipConflictCheck: false);
        File.WriteAllText(
            _file,
            Composition.Replace(
                """data-start="1" data-duration="4" data-track-index="2">Title""",
                """data-start="2" data-duration="4" data-track-index="2">Title"""
            )
        );

        ToolResult<ReloadFromDiskResponse> result = new EditTools(_manager).ReloadFromDisk();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ReloadedComposition composition = result.Value!.Compositions!.Single();
        using (Assert.EnterMultipleScope())
        {
            // Of the two elements of the clip, one follows the file and the other is left as it is; the files of the scene give the order.
            Assert.That(composition.Copies!.Single().ClipId, Is.EqualTo("intro"));
            Assert.That(composition.Removed, Is.Empty);
            Assert.That(
                _session
                    .Scene.Children.Select(e => e.Name.Value)
                    .Where(n => n.StartsWith("intro", StringComparison.Ordinal)),
                Is.EquivalentTo(new[] { "intro", "intro copy" })
            );
            Assert.That(
                Named("title").Start.Value,
                Is.EqualTo(MediaTime.FromSeconds(2)),
                "the clip that was not copied follows the file"
            );
        }

        File.WriteAllText(
            _file,
            Composition.Replace(
                """data-start="1" data-duration="4" data-track-index="2">Title""",
                """data-start="3" data-duration="4" data-track-index="2">Title"""
            )
        );
        ToolResult<ReloadFromDiskResponse> again = new EditTools(_manager).ReloadFromDisk();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(again.Value!.Compositions!.Single().Copies, Is.Null, "what has been told is not told twice");
            Assert.That(
                _session.Scene.Children.Count(e => e.Name.Value.StartsWith("intro", StringComparison.Ordinal)),
                Is.EqualTo(2)
            );
        }
    }

    [Test]
    public void A_copy_of_the_element_of_a_clip_that_a_project_has_when_it_opens_is_listed_by_the_first_reload_from_disk()
    {
        Place();
        HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(_file, File.ReadAllText(_file));
        Element copy = HtmlCompositionElements.Create(
            plan,
            plan.Elements.Single(e => e.ClipId == "intro" && e.Role == HtmlElementRole.Clip)
        );
        copy.Name.Value = "intro copy";
        _session.Invoke(() => _session.Scene.Children.Add(copy));
        _session.Save(skipConflictCheck: false);

        // The project is opened again, as another session does: the composition is read as it opens, and the copy is found then.
        FileEditingSession opened = _source.OpenProject(_session.Project.Uri!.LocalPath);
        ToolResult<ReloadFromDiskResponse> result = new EditTools(_manager).ReloadFromDisk();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                opened.Scene.Children.Select(e => e.Name.Value),
                Does.Contain("intro copy"),
                "the copy is not taken away when the project opens"
            );
            Assert.That(result.Value!.Compositions!.Single().Copies!.Single().ClipId, Is.EqualTo("intro"));
            Assert.That(new EditTools(_manager).ReloadFromDisk().Value!.Compositions, Is.Null, "and it is told once");
        }
    }

    [Test]
    public void Reload_from_disk_does_not_write_the_times_it_puts_back_over_what_an_agent_wrote_to_the_composition()
    {
        Place();
        // The scene is saved with the clip where the composition has it. The clip is moved in the session, which writes the move to the
        // composition, and the scene is not saved again, so its files hold the old time.
        _session.Save(skipConflictCheck: false);
        _session.Invoke(() => Named("intro").Start.Value = MediaTime.FromSeconds(1.5));
        // An agent then writes the composition itself.
        string agentsEdit = File.ReadAllText(_file).Replace("data-start=\"1.5\"", "data-start=\"2\"");
        File.WriteAllText(_file, agentsEdit);

        ToolResult<ReloadFromDiskResponse> result = new EditTools(_manager).ReloadFromDisk();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                File.ReadAllText(_file),
                Is.EqualTo(agentsEdit),
                "what the files of the scene hold is not written over what the agent wrote"
            );
            Assert.That(
                Named("intro").Start.Value,
                Is.EqualTo(MediaTime.FromSeconds(2)),
                "the element follows the composition"
            );
            Assert.That(result.Value!.Compositions!.Single().Updated, Does.Contain("intro"));
        }
    }

    private static Dictionary<string, int> Layers(FileEditingSession session) =>
        session.Scene.Children.ToDictionary(e => e.Name.Value, e => e.ZIndex.Value);

    [TestCase("""data-track-index="2">Title""", """data-track-index="5">Title""", "title", 6)]
    [TestCase("""data-track-index="1">Intro""", """data-track-index="1" style="z-index: 1">Intro""", "intro", 4)]
    public void An_opened_project_keeps_its_layers_and_reload_from_disk_moves_the_element_whose_layer_the_composition_changes(
        string before,
        string after,
        string clip,
        int above
    )
    {
        Place();
        // A move of the page element writes nothing to the composition, so the lanes of the clips are the ones from before it.
        _session.Invoke(() => Named("film").ZIndex.Value++);
        _session.Save(skipConflictCheck: false);
        Dictionary<string, int> saved = Layers(_session);

        FileEditingSession opened = _source.OpenProject(_session.Project.Uri!.LocalPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Layers(opened), Is.EqualTo(saved), "opening the project moves nothing");
            Assert.That(opened.IsDirty, Is.False, "and leaves nothing to save");
        }

        File.WriteAllText(_file, Composition.Replace(before, after, StringComparison.Ordinal));
        ToolResult<ReloadFromDiskResponse> result = new EditTools(_manager).ReloadFromDisk();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        saved[clip] = saved["film"] + above;
        Assert.That(Layers(opened), Is.EqualTo(saved));
        Assert.That(result.Value!.Compositions!.Single().Updated, Is.EqualTo(new[] { clip }));
    }

    [Test]
    public void A_clip_deleted_in_a_file_session_stays_deleted_when_the_project_is_opened_again()
    {
        Place();
        _session.Invoke(() => _session.Scene.RemoveChild(Named("title")));
        _session.Save(skipConflictCheck: false);

        FileEditingSession opened = _source.OpenProject(_session.Project.Uri!.LocalPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(opened.Scene.Children.Select(e => e.Name.Value), Is.EquivalentTo(new[] { "film", "intro" }));
            Assert.That(
                File.ReadAllText(opened.Scene.Uri!.LocalPath),
                Does.Contain("\"SourceParts\""),
                "the scene file remembers it"
            );
            Assert.That(
                opened.Documents.Read(opened.Scene).ContainsKey("SourceParts"),
                Is.False,
                "which is no part of the agent's document"
            );
        }
    }

    [Test]
    public void Reload_from_disk_leaves_deleted_what_another_writer_deleted()
    {
        Place();
        _session.Save(skipConflictCheck: false);
        // Another writer reads a clip that the composition gained, deletes its element and saves the scene.
        File.WriteAllText(
            _file,
            Composition.Replace(
                "</div>",
                """<section id="outro" class="clip" data-start="6" data-duration="2" data-track-index="1">Outro</section></div>"""
            )
        );
        using var otherSource = new FileSessionSource(TestFonts.Manager);
        FileEditingSession other = otherSource.OpenProject(_session.Project.Uri!.LocalPath);
        other.Invoke(() => other.Scene.RemoveChild(other.Scene.Children.Single(e => e.Name.Value == "outro")));
        other.Save(skipConflictCheck: false);

        ToolResult<ReloadFromDiskResponse> result = new EditTools(_manager).ReloadFromDisk();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(
            _session.Scene.Children.Select(e => e.Name.Value),
            Is.EquivalentTo(new[] { "film", "intro", "title" })
        );
    }

    [Test]
    public void Reload_from_disk_reads_the_compositions_again_and_says_what_was_lost_with_the_clips_that_went()
    {
        Place();
        // Something of Beutl's own on a clip, saved with the scene as the files that reload_from_disk compares with.
        _session.Invoke(() =>
            ((FilterEffectGroup)Named("title").Objects.OfType<HtmlClip>().Single().FilterEffect.Value!).Children.Add(
                new Blur()
            )
        );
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
                    """<section id="outro" class="clip" data-start="6" data-duration="2" data-track-index="1">Outro</section></div>"""
                )
        );

        ToolResult<ReloadFromDiskResponse> result = new EditTools(_manager).ReloadFromDisk();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ReloadedComposition composition = result.Value!.Compositions!.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(composition.Path, Is.EqualTo(_file));
            Assert.That(composition.Added, Is.EqualTo(new[] { "outro" }));
            Assert.That(composition.Removed, Is.EqualTo(new[] { "title" }));
            LostClipAdditions lost = composition.Lost.Single();
            Assert.That(lost.ClipId, Is.EqualTo("title"));
            Assert.That(lost.Additions, Has.Some.Contain("FilterEffect"));
            Assert.That(
                _session.Scene.Children.Select(e => e.Name.Value),
                Is.EquivalentTo(new[] { "film", "intro", "outro" })
            );
            Assert.That(Named("outro").Start.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
        }

        // The scene is saved, so that its files hold what was read and the next call finds nothing to put back.
        _session.Save(skipConflictCheck: false);
        ToolResult<ReloadFromDiskResponse> again = new EditTools(_manager).ReloadFromDisk();
        Assert.That(
            _session.Scene.Children.Select(e => e.Name.Value),
            Is.EquivalentTo(new[] { "film", "intro", "outro" })
        );
        Assert.That(again.Value!.Compositions, Is.Null, "what has been told is not told twice");
    }

    [Test]
    public void Reload_from_disk_leaves_an_image_the_composition_gains_drawn_by_the_page_and_says_so()
    {
        Place();
        _session.Save(skipConflictCheck: false);
        File.WriteAllBytes(Path.Combine(_root, "owl.png"), []);
        File.WriteAllText(
            _file,
            Composition.Replace(
                "</div>",
                """<img id="owl" class="clip" src="owl.png" data-start="1" data-duration="3" data-track-index="3"></div>"""
            )
        );

        ToolResult<ReloadFromDiskResponse> result = new EditTools(_manager).ReloadFromDisk();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ReloadedComposition composition = result.Value!.Compositions!.Single();
        Element owl = Named("owl");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(composition.Added, Is.EqualTo(new[] { "owl" }));
            Assert.That(
                owl.Objects.OfType<SourceImage>(),
                Is.Empty,
                "Beutl's own image would be drawn in the middle of the scene"
            );
            Assert.That(owl.Objects.OfType<HtmlClip>().Single().ClipId.Value, Is.EqualTo("owl"));
            Assert.That(composition.Notes, Has.Some.Contain("'owl' stays drawn by the page"));
        }
    }
}
