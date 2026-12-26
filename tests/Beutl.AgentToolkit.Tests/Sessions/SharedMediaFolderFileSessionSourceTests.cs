using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Configuration;
using Beutl.Graphics;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Sessions;

[TestFixture]
public sealed class SharedMediaFolderFileSessionSourceTests
{
    [Test]
    public void FileSessionSource_with_configuration_opens_a_project_with_this_computers_shared_folders()
    {
        (GlobalConfiguration configuration, string footage, string projectPath, string media, Element element) =
            CreateSavedProject();
        using var opener = new FileSessionSource(TestFonts.Manager, configuration);

        FileEditingSession opened = opener.OpenProject(projectPath);

        SourceImage image = opened.Scene.Children.Single().Objects.OfType<SourceImage>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(element.Uri!.LocalPath), Does.Contain("beutl-media:footage/logo.png"));
            Assert.That(
                opened.Project.SharedMediaFolders.GetLocation("footage"),
                Is.EqualTo(Path.TrimEndingDirectorySeparator(footage))
            );
            Assert.That(image.Source.Value!.Uri.LocalPath, Is.EqualTo(media));
        });
    }

    [Test]
    public void Reconciler_resolves_shared_media_references_copied_from_saved_files_in_every_entry_point()
    {
        (GlobalConfiguration configuration, string footage, string projectPath, string media, _) = CreateSavedProject();
        using var opener = new FileSessionSource(TestFonts.Manager, configuration);
        FileEditingSession session = opener.OpenProject(projectPath);
        var reconciler = new Reconciler(TestFonts.Manager);
        SourceImage image = session.Scene.Children.Single().Objects.OfType<SourceImage>().Single();
        const string reference = "beutl-media:footage/logo.png";
        int version = 0;

        JsonObject Desired()
        {
            JsonObject document = session.Documents.Read(session.Root);
            JsonObject element = document["Elements"]![0]!.AsObject();
            element["Name"] = $"Edited {++version}";
            JsonObject obj = element["Objects"]![0]!.AsObject();
            obj["Source"] = reference;
            return document;
        }

        ReconcileResult applied = reconciler.Apply(session, Desired());
        Assert.That(image.Source.Value!.Uri.LocalPath, Is.EqualTo(media));
        Assert.That(applied.Document.ToJsonString(), Does.Not.Contain("beutl-media:"));
        Assert.That(session.Documents.Read(session.Root).ToJsonString(), Does.Not.Contain("beutl-media:"));

        ReconcileResult fromCurrent = reconciler.ApplyFromCurrent(session, _ => (Desired(), null));
        Assert.That(image.Source.Value.Uri.LocalPath, Is.EqualTo(media));

        ReconcileResult fromCurrentInternal = reconciler.ApplyFromCurrent(
            session,
            () => (Desired(), null),
            "test",
            CancellationToken.None
        );
        Assert.That(image.Source.Value.Uri.LocalPath, Is.EqualTo(media));

        ReconcileResult validated = reconciler.ApplyValidated(session, _ => (Desired(), null), _ => null);
        Assert.That(image.Source.Value.Uri.LocalPath, Is.EqualTo(media));

        ReconcilePlan plan = reconciler.PlanFromCurrent(session, _ => (Desired(), null));
        Assert.Multiple(() =>
        {
            Assert.That(
                session.Project.SharedMediaFolders.GetLocation("footage"),
                Is.EqualTo(Path.TrimEndingDirectorySeparator(footage))
            );
            Assert.That(fromCurrent.Document.ToJsonString(), Does.Not.Contain("beutl-media:"));
            Assert.That(fromCurrentInternal.Document.ToJsonString(), Does.Not.Contain("beutl-media:"));
            Assert.That(validated.Document.ToJsonString(), Does.Not.Contain("beutl-media:"));
            Assert.That(plan.Changes, Is.Not.Empty);
        });
    }

    // An agent reads documents with file paths and sends them back. The reconciler's own reading of the current scene,
    // inside the scope that resolves shared references, must keep paths too, or every media reference reads as changed.
    [Test]
    public void Reconciler_finds_no_change_in_a_document_sent_back_unchanged()
    {
        (GlobalConfiguration configuration, _, string projectPath, _, _) = CreateSavedProject();
        using var opener = new FileSessionSource(TestFonts.Manager, configuration);
        FileEditingSession session = opener.OpenProject(projectPath);
        var reconciler = new Reconciler(TestFonts.Manager);
        JsonObject document = session.Documents.Read(session.Root);

        ReconcileResult applied = reconciler.Apply(session, document);
        ReconcilePlan planned = reconciler.PlanFromCurrent(session, _ => (session.Documents.Read(session.Root), null));

        Assert.Multiple(() =>
        {
            Assert.That(document.ToJsonString(), Does.Not.Contain("beutl-media:"));
            Assert.That(applied.Plan.Changes, Is.Empty);
            Assert.That(planned.Changes, Is.Empty);
        });
    }

    private static (
        GlobalConfiguration Configuration,
        string Footage,
        string ProjectPath,
        string Media,
        Element Element
    ) CreateSavedProject()
    {
        string work = TestWorkspace.CreateDirectory();
        string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        string projectDir = TestWorkspace.CreateDirectory();
        string media = Path.Combine(footage, "logo.png");
        File.WriteAllBytes(media, []);
        var configuration = new GlobalConfiguration();
        configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
        string projectPath = Path.Combine(projectDir, "Video.bep");
        using var creator = new FileSessionSource(TestFonts.Manager, configuration);
        FileEditingSession created = creator.CreateProjectSession(
            new ProjectCreateOptions(projectPath, 64, 64, new Rational(30), TimeSpan.FromSeconds(1))
        );
        string elementPath = Path.Combine(Path.GetDirectoryName(created.Scene.Uri!.LocalPath)!, "clip.belm");
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.GetFullPath(elementPath)),
        };
        element.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(media) } });
        created.Scene.Children.Add(element);
        created.History.Commit("Add clip");
        created.Save(skipConflictCheck: true);
        return (configuration, footage, projectPath, media, element);
    }
}
