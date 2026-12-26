using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Models;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using static Beutl.HeadlessUITests.GitTestSupport;
using static Beutl.HeadlessUITests.SharedMediaRepositoryServiceTests;

namespace Beutl.HeadlessUITests;

internal sealed record SharedMediaFolderCloneFixture(
    Project Project,
    Scene Scene,
    EditViewModel Editor,
    string ProjectPath,
    string Footage
);

// Builds a project that references a file in the absent shared media folder "footage" and lists a remote for it.
internal static class SharedMediaFolderCloneTestSupport
{
    public static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII="
    );

    public const string Obj = "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n";

    public static SharedMediaFolderService Service =>
        (SharedMediaFolderService)TestShell.MainViewModel.AppServices.GetService(typeof(SharedMediaFolderService))!;

    public static async Task<SharedMediaFolderCloneFixture> PrepareAsync(
        string gitPath,
        string work,
        string projectName,
        (string RelativePath, byte[] Contents)[] files,
        Action<Scene, EditViewModel, string> addMedia,
        string? gitOrigin,
        string listedRemote,
        bool keepFolder = false
    )
    {
        string footage = Path.Combine(work, "footage");
        if (gitOrigin is null)
            Directory.CreateDirectory(footage);
        else
            await InitializeRepositoryAsync(gitPath, footage, gitOrigin);

        foreach ((string relativePath, byte[] contents) in files)
        {
            string path = Path.Combine(footage, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, contents);
        }

        if (gitOrigin is not null)
        {
            await RunGitAsync(gitPath, footage, "add", "-A");
            await RunGitAsync(gitPath, footage, "commit", "-m", "initial media");
            await RunGitAsync(gitPath, footage, "push", "-u", "origin", "main");
        }

        GlobalConfiguration configuration = TestShell.Configuration;
        configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
        SharedMediaFolderService service = Service;
        await service.RefreshRemotesAsync(CancellationToken.None);

        (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            projectName,
            reset: false
        );
        addMedia(scene, editor, footage);
        Assert.That(await editor.SaveAsync(), Is.True);
        await TestShell.WaitForAutoSavesAsync(editor);
        await editor.WaitForMediaFingerprintsAsync();
        await TestShell.WaitForProjectWritesAsync();
        string projectPath = project.Uri!.LocalPath;
        await TestReset.ResetShellAsync();

        JsonObject json = JsonNode.Parse(File.ReadAllText(projectPath))!.AsObject();
        JsonObject folders = json["sharedMediaFolders"] as JsonObject ?? new JsonObject();
        folders["footage"] = listedRemote;
        json["sharedMediaFolders"] = folders;
        File.WriteAllText(projectPath, json.ToJsonString());

        if (!keepFolder)
            TestFolders.Delete(footage);
        await service.RefreshRemotesAsync(CancellationToken.None);

        await TestShell.Project.OpenProject(projectPath);
        HeadlessTestHelpers.Settle();
        Project reopened = TestShell.Project.CurrentProject.Value!;
        Scene reopenedScene = reopened.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(reopenedScene);
        HeadlessTestHelpers.Settle();
        EditViewModel reopenedEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        return new SharedMediaFolderCloneFixture(reopened, reopenedScene, reopenedEditor, projectPath, footage);
    }

    public static Element AddImageElement(Scene scene, string path)
    {
        var element = new Element { Length = { Value = MediaTime.FromSeconds(3) } };
        if (scene.Uri != null)
            element.Uri = UriHelper.CreateFromPath(
                Path.Combine(Path.GetDirectoryName(scene.Uri.LocalPath)!, $"{element.Id.Value}.belm")
            );
        element.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(path) } });
        scene.Children.Add(element);
        return element;
    }

    public static Element AddModelElement(Scene scene, string path)
    {
        var source = new ModelSource();
        source.ReadFrom(UriHelper.CreateFromPath(path));
        var model = new Model3D { Source = { Value = source } };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(3) } };
        if (scene.Uri != null)
            element.Uri = UriHelper.CreateFromPath(
                Path.Combine(Path.GetDirectoryName(scene.Uri.LocalPath)!, $"{element.Id.Value}.belm")
            );
        element.Objects.Add(model);
        scene.Children.Add(element);
        return element;
    }

    public static async Task CleanupAsync(string work)
    {
        await TestReset.ResetShellAsync();
        TestShell.Configuration.EditorConfig.SharedMediaFolders.Remove("footage");
        await Service.RefreshRemotesAsync(CancellationToken.None);
        if (Directory.Exists(work))
            TestFolders.Delete(work);
    }
}
