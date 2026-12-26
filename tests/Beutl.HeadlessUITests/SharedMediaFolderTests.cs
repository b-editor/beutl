using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class SharedMediaFolderTests
{
    private static readonly byte[] s_png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII="
    );

    [AvaloniaTest]
    public async Task A_project_created_and_opened_with_the_service_folders_keeps_its_media_in_them()
    {
        await TestReset.ResetShellAsync();
        string work = Directory.CreateTempSubdirectory("beutl-shared-create-").FullName;
        string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        string media = Path.Combine(footage, "logo.png");
        File.WriteAllBytes(media, s_png);
        GlobalConfiguration config = TestShell.Configuration;
        config.EditorConfig.SharedMediaFolders["footage"] = footage;
        try
        {
            (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
                "SharedCreate",
                reset: false
            );
            ElementAddResult added = await TestShell.AddElementAsync(
                editor,
                () => new SourceImage { Source = { Value = ImageSource.Open(media) } },
                MediaTime.Zero,
                MediaTime.FromSeconds(1)
            );
            Element element = added.Elements.Single();
            Assert.That(await editor.SaveAsync(), Is.True);
            await TestShell.WaitForAutoSavesAsync(editor);
            await editor.WaitForMediaFingerprintsAsync();
            string projectPath = project.Uri!.LocalPath;
            string elementPath = element.Uri!.LocalPath;
            string scenePath = scene.Uri!.LocalPath;
            Assert.That(File.ReadAllText(elementPath), Does.Contain("beutl-media:footage/logo.png"));

            EditViewModel reopened = await TestShell.ReopenAsync(projectPath);

            SourceImage image = reopened.Scene.Children.Single().Objects.OfType<SourceImage>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(image.Source.Value!.Uri.LocalPath, Is.EqualTo(media));
                Assert.That(File.ReadAllText(scenePath), Does.Not.Contain("beutl-media:"));
            });
        }
        finally
        {
            config.EditorConfig.SharedMediaFolders.Remove("footage");
            await TestReset.ResetShellAsync();
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task Moving_the_folder_with_SetLocation_moves_loaded_references_and_leaves_the_saved_files()
    {
        await TestReset.ResetShellAsync();
        string work = Directory.CreateTempSubdirectory("beutl-shared-move-").FullName;
        string folderA = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        string media = Path.Combine(folderA, "logo.png");
        File.WriteAllBytes(media, s_png);
        GlobalConfiguration config = TestShell.Configuration;
        config.EditorConfig.SharedMediaFolders["footage"] = folderA;
        try
        {
            (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
                "SharedMove",
                reset: false
            );
            ElementAddResult added = await TestShell.AddElementAsync(
                editor,
                () => new SourceImage { Source = { Value = ImageSource.Open(media) } },
                MediaTime.Zero,
                MediaTime.FromSeconds(1)
            );
            Assert.That(added.IsSuccess, Is.True);
            Assert.That(await editor.SaveAsync(), Is.True);
            await TestShell.WaitForAutoSavesAsync(editor);
            await editor.WaitForMediaFingerprintsAsync();
            string root = Path.GetDirectoryName(project.Uri!.LocalPath)!;
            Dictionary<string, byte[]> saved = Directory
                .EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(path =>
                    !path.Contains(
                        $"{Path.DirectorySeparatorChar}.beutl{Path.DirectorySeparatorChar}",
                        StringComparison.Ordinal
                    )
                )
                .ToDictionary(path => path, File.ReadAllBytes, StringComparer.Ordinal);
            string folderB = Path.Combine(work, "moved-footage");
            Directory.Move(folderA, folderB);

            var service = (SharedMediaFolderService)
                TestShell.MainViewModel.AppServices.GetService(typeof(SharedMediaFolderService))!;
            service.SetLocation("footage", folderB);
            await editor.WaitForMissingMediaAsync();

            SourceImage live = scene.Children.Single().Objects.OfType<SourceImage>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(live.Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(folderB, "logo.png")));
                Assert.That(
                    project.SharedMediaFolders.GetLocation("footage"),
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(folderB))
                );
                Assert.That(
                    config.EditorConfig.SharedMediaFolders["footage"],
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(folderB))
                );
                foreach ((string path, byte[] bytes) in saved)
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes), path);
            });
        }
        finally
        {
            config.EditorConfig.SharedMediaFolders.Remove("footage");
            await TestReset.ResetShellAsync();
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task A_new_project_gets_the_current_shared_media_folders_before_its_first_save()
    {
        await TestReset.ResetShellAsync();
        string work = Directory.CreateTempSubdirectory("beutl-shared-new-").FullName;
        string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        GlobalConfiguration config = TestShell.Configuration;
        config.EditorConfig.SharedMediaFolders["footage"] = footage;
        try
        {
            Project project = (
                await TestShell.Project.CreateProject(
                    640,
                    480,
                    new Rational(30),
                    44100,
                    "NewShared",
                    TestShell.NewWorkspace("new-shared")
                )
            )!;
            var service = (SharedMediaFolderService)
                TestShell.MainViewModel.AppServices.GetService(typeof(SharedMediaFolderService))!;

            Assert.Multiple(() =>
            {
                Assert.That(project.SharedMediaFolders, Is.SameAs(service.Current));
                Assert.That(
                    project.SharedMediaFolders.Locations["footage"],
                    Is.EqualTo(Path.TrimEndingDirectorySeparator(footage))
                );
            });
        }
        finally
        {
            config.EditorConfig.SharedMediaFolders.Remove("footage");
            await TestReset.ResetShellAsync();
            Directory.Delete(work, recursive: true);
        }
    }
}
