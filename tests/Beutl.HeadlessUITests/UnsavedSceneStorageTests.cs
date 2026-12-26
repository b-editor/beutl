using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// A scene without a file keeps what it owns in a temporary directory until its first save.
[TestFixture]
public sealed class UnsavedSceneStorageTests
{
    [AvaloniaTest]
    public async Task First_save_keeps_a_shared_unsaved_resource_for_an_undo_owned_source()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("undo-owned-unsaved-resource");
        Scene scene = editor.Scene;
        Uri savedUri = scene.Uri!;
        scene.Uri = null;
        ElementAddResult added = await AddPictureAsync(editor, WriteUnsavedResource(scene), "Shared resource");
        Assert.That(added.IsSuccess, Is.True);
        Element element = added.Elements.Single();
        Uri original = element.Objects.OfType<Beutl.Graphics.SourceImage>().Single().Source.Value!.Uri;
        var historySource = new Beutl.Media.Source.ImageSource();
        historySource.ReadFrom(original);
        var historyObject = new Beutl.Graphics.SourceImage();
        historyObject.Source.Value = historySource;
        element.AddObject(historyObject);
        editor.HistoryManager.Commit("Add history source");
        element.Objects.Remove(historyObject);
        editor.HistoryManager.Commit("Remove history source");
        scene.Uri = savedUri;
        Assert.That(await editor.SaveAsync(), Is.True);
        Assert.That(editor.HistoryManager.Undo(), Is.True);
        Assert.That(element.Objects, Does.Contain(historyObject));
        Assert.That(historySource.Uri, Is.EqualTo(original));
        Assert.That(File.Exists(historySource.Uri.LocalPath), Is.True);
        await TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!);
        Assert.That(File.Exists(original.LocalPath), Is.False);
    }

    [AvaloniaTest]
    public async Task ClosingUnsavedScene_RemovesOnlyItsOwnedTemporaryDirectory()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("unsaved-resource-cleanup");
        var tab = TestShell.Editor.SelectedTabItem.Value!;
        Scene scene = editor.Scene;
        scene.Uri = null;
        string unrelatedDirectory = UnsavedSceneStorage.GetDirectory(Guid.NewGuid());
        string unrelatedFile = Path.Combine(unrelatedDirectory, "keep.txt");
        Directory.CreateDirectory(unrelatedDirectory);
        await File.WriteAllTextAsync(unrelatedFile, "unrelated");

        try
        {
            string resourcePath = WriteUnsavedResource(scene);
            string ownedDirectory = UnsavedSceneStorage.GetDirectory(scene.Id.Value);
            Assert.That(File.Exists(resourcePath), Is.True);

            await TestShell.Editor.CloseTabItem(tab);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Directory.Exists(ownedDirectory), Is.False);
                Assert.That(File.Exists(unrelatedFile), Is.True);
            }
        }
        finally
        {
            if (Directory.Exists(unrelatedDirectory))
                Directory.Delete(unrelatedDirectory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task ClosingSavedScene_RemovesTemporaryResourcesAfterHistoryIsDiscarded()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("saved-resource-preservation");
        var tab = TestShell.Editor.SelectedTabItem.Value!;
        Scene scene = editor.Scene;
        Uri savedUri = scene.Uri!;
        scene.Uri = null;
        string ownedDirectory = UnsavedSceneStorage.GetDirectory(scene.Id.Value);

        try
        {
            string resourcePath = WriteUnsavedResource(scene);
            scene.Uri = savedUri;

            await TestShell.Editor.CloseTabItem(tab);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Directory.Exists(ownedDirectory), Is.False);
                Assert.That(File.Exists(resourcePath), Is.False);
            }
        }
        finally
        {
            if (Directory.Exists(ownedDirectory))
                Directory.Delete(ownedDirectory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task First_save_rehomes_the_sidecar_and_resource_of_an_unsaved_scene()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("unsaved-real-adder");
        EditorTabItem tab = TestShell.Editor.SelectedTabItem.Value!;
        Scene scene = editor.Scene;
        Uri savedSceneUri = scene.Uri!;
        scene.Uri = null;
        string ownedDirectory = UnsavedSceneStorage.GetDirectory(scene.Id.Value);

        try
        {
            ElementAddResult result = await AddPictureAsync(editor, WriteUnsavedResource(scene), "Unsaved picture");
            HeadlessTestHelpers.Settle();
            // The auto-save writes the new element's sidecar off the UI thread.
            await TestShell.WaitForProjectWritesAsync();

            Assert.That(result.IsSuccess, Is.True, $"{result.Failure?.Message} {result.Failure?.Exception}");
            Element element = result.Elements.Single();
            Uri unsavedSidecar = element.Uri!;
            string resourcePath = element
                .Objects.OfType<Beutl.Graphics.SourceImage>()
                .Single()
                .Source.Value!.Uri.LocalPath;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    FilePathComparison.IsSameOrDescendant(
                        UnsavedSceneStorage.GetDirectory(scene.Id.Value),
                        unsavedSidecar.LocalPath
                    ),
                    Is.True
                );
                Assert.That(File.Exists(unsavedSidecar.LocalPath), Is.True);
                Assert.That(File.Exists(resourcePath), Is.True);
            }

            Assert.That(editor.HistoryManager.Undo(), Is.True);
            Assert.That(scene.Children, Is.Empty);
            scene.Uri = savedSceneUri;
            // As a save command holds it, so the auto-save of the undo waits for this check.
            using (await TestShell.Editor.BeginProjectFileWriteAsync(CancellationToken.None))
            {
                Assert.That(await editor.SaveInReservedWorkspaceAsync(), Is.True);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(
                        File.Exists(unsavedSidecar.LocalPath),
                        Is.True,
                        "The redo stack still owns the unsaved element sidecar."
                    );
                    Assert.That(File.Exists(resourcePath), Is.True, "The redo stack still owns the imported resource.");
                }
            }

            Assert.That(editor.HistoryManager.Redo(), Is.True);
            Assert.That(scene.Children.Single(), Is.SameAs(element));
            Assert.That(await editor.SaveAsync(), Is.True);

            Uri savedSidecar = element.Uri!;
            string savedResourcePath = element
                .Objects.OfType<Beutl.Graphics.SourceImage>()
                .Single()
                .Source.Value!.Uri.LocalPath;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(savedSidecar, Is.Not.EqualTo(unsavedSidecar));
                Assert.That(
                    Path.GetDirectoryName(savedSidecar.LocalPath),
                    Is.EqualTo(Path.GetDirectoryName(savedSceneUri.LocalPath))
                );
                Assert.That(File.Exists(savedSidecar.LocalPath), Is.True);
                Assert.That(File.Exists(unsavedSidecar.LocalPath), Is.False);
                Assert.That(savedResourcePath, Is.Not.EqualTo(resourcePath));
                Assert.That(
                    savedResourcePath,
                    Does.StartWith(
                        Path.Combine(Path.GetDirectoryName(savedSceneUri.LocalPath)!, "resources", "storage")
                    )
                );
                Assert.That(File.Exists(savedResourcePath), Is.True);
                Assert.That(
                    File.Exists(resourcePath),
                    Is.True,
                    "Distinct sources retained by undo history may still use the original URI."
                );
                Assert.That(Directory.Exists(ownedDirectory), Is.True);
            }

            await TestShell.Editor.CloseTabItem(tab);
            Scene restored = CoreSerializer.RestoreFromUri<Scene>(savedSceneUri);
            Element restoredElement = restored.Children.Single();
            string restoredResource = restoredElement
                .Objects.OfType<Beutl.Graphics.SourceImage>()
                .Single()
                .Source.Value!.Uri.LocalPath;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(restoredElement.Uri, Is.EqualTo(savedSidecar));
                Assert.That(File.Exists(restoredElement.Uri!.LocalPath), Is.True);
                Assert.That(restoredResource, Is.EqualTo(savedResourcePath));
                Assert.That(File.Exists(restoredResource), Is.True);
                Assert.That(Directory.Exists(ownedDirectory), Is.False);
            }
        }
        finally
        {
            if (Directory.Exists(ownedDirectory))
                Directory.Delete(ownedDirectory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task FirstSaveFailureRestoresUnsavedElementAndResourceUris()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("unsaved-save-rollback");
        Scene scene = editor.Scene;
        Uri eventualSceneUri = scene.Uri!;
        scene.Uri = null;
        string ownedDirectory = UnsavedSceneStorage.GetDirectory(scene.Id.Value);
        string failureRoot = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"blocked-save-{Guid.NewGuid():N}");
        string directoryAtScenePath = Path.Combine(failureRoot, "Scene.scene");
        Directory.CreateDirectory(directoryAtScenePath);

        try
        {
            ElementAddResult result = await AddPictureAsync(editor, WriteUnsavedResource(scene), "Unsaved picture");
            Assert.That(result.IsSuccess, Is.True, result.Failure?.Message);
            Element element = result.Elements.Single();
            Uri originalSidecar = element.Uri!;
            var source = element.Objects.OfType<Beutl.Graphics.SourceImage>().Single().Source.Value!;
            Uri originalResource = source.Uri;
            scene.Uri = new Uri(Path.GetFullPath(directoryAtScenePath));

            await Assert.CatchAsync<Exception>(async () => await editor.SaveAsync());

            using (Assert.EnterMultipleScope())
            {
                Assert.That(element.Uri, Is.EqualTo(originalSidecar));
                Assert.That(source.Uri, Is.EqualTo(originalResource));
                Assert.That(File.Exists(originalResource.LocalPath), Is.True);
                Assert.That(Directory.GetFiles(failureRoot, "*.belm"), Is.Empty);
                Assert.That(
                    Directory.Exists(Path.Combine(failureRoot, "resources", "storage"))
                        ? Directory.GetFiles(Path.Combine(failureRoot, "resources", "storage"))
                        : [],
                    Is.Empty
                );
            }

            scene.Uri = eventualSceneUri;
            Assert.That(await editor.SaveAsync(), Is.True);
        }
        finally
        {
            if (Directory.Exists(ownedDirectory))
                Directory.Delete(ownedDirectory, recursive: true);
            if (Directory.Exists(failureRoot))
                Directory.Delete(failureRoot, recursive: true);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task FirstSaveFailureRemovesTheRelocatedResourceAndSidecar(bool failSceneWrite)
    {
        // Each case needs its own workspace: the retry below leaves a saved sidecar and resource behind.
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            failSceneWrite ? "unsaved-save-scene-failure" : "unsaved-save-sidecar-failure"
        );
        Scene scene = editor.Scene;
        Uri sceneUri = scene.Uri!;
        string sceneFile = Path.GetFullPath(sceneUri.LocalPath);
        string sceneDirectory = Path.GetDirectoryName(sceneFile)!;
        string resourceDirectory = Path.Combine(sceneDirectory, "resources", "storage");
        byte[] sceneBefore = File.ReadAllBytes(sceneFile);
        scene.Uri = null;
        string ownedDirectory = UnsavedSceneStorage.GetDirectory(scene.Id.Value);

        try
        {
            ElementAddResult result = await AddPictureAsync(editor, WriteUnsavedResource(scene), "Unsaved picture");
            Assert.That(result.IsSuccess, Is.True, result.Failure?.Message);
            Element element = result.Elements.Single();
            Uri originalSidecar = element.Uri!;
            var source = element.Objects.OfType<Beutl.Graphics.SourceImage>().Single().Source.Value!;
            Uri originalResource = source.Uri;
            scene.Uri = sceneUri;
            bool resourceCopiedBeforeFailure = false;
            // Saving skips files whose bytes are unchanged, and the relocated sidecar alone leaves the
            // scene's as they were. Give the scene a change of its own so its write runs and can fail.
            using (editor.HistoryManager.SuppressRecording())
                scene.Duration.Value += MediaTime.FromSeconds(1);

            // As a save command holds it, so the auto-save of the import waits for these checks.
            using (await TestShell.Editor.BeginProjectFileWriteAsync(CancellationToken.None))
            {
                // Fails either the relocated sidecar, written right after the resource copy, or the scene,
                // written after every sidecar.
                using (
                    StorageWriteTransaction.InjectFaultsForTesting(
                        (step, path) =>
                        {
                            bool failing = failSceneWrite
                                ? path == sceneFile
                                : Path.GetDirectoryName(path) == sceneDirectory && Path.GetExtension(path) == ".belm";
                            if (step == StorageWriteStep.Replace && failing)
                            {
                                resourceCopiedBeforeFailure = Directory.GetFiles(resourceDirectory).Length > 0;
                                throw new IOException("Injected save failure.");
                            }
                        }
                    )
                )
                {
                    await Assert.CatchAsync<Exception>(async () => await editor.SaveInReservedWorkspaceAsync());
                }

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(resourceCopiedBeforeFailure, Is.True);
                    Assert.That(element.Uri, Is.EqualTo(originalSidecar));
                    Assert.That(source.Uri, Is.EqualTo(originalResource));
                    Assert.That(File.Exists(originalResource.LocalPath), Is.True);
                    Assert.That(Directory.GetFiles(sceneDirectory, "*.belm"), Is.Empty);
                    Assert.That(Directory.GetFiles(resourceDirectory), Is.Empty);
                    Assert.That(File.ReadAllBytes(sceneFile), Is.EqualTo(sceneBefore));
                }

                Assert.That(await editor.SaveInReservedWorkspaceAsync(), Is.True);
                Assert.That(Directory.GetFiles(sceneDirectory, "*.belm"), Has.Length.EqualTo(1));
            }
        }
        finally
        {
            if (Directory.Exists(ownedDirectory))
                Directory.Delete(ownedDirectory, recursive: true);
        }
    }

    // Where a cloud storage drop puts its files while the scene has no file (StorageDragData).
    private static string WriteUnsavedResource(Scene scene)
    {
        string directory = Path.Combine(
            UnsavedSceneStorage.GetDirectory(scene.Id.Value),
            "resources",
            "storage",
            Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "picture.png");
        using var bitmap = new Bitmap(2, 2);
        using FileStream stream = File.Create(path);
        Assert.That(bitmap.Save(stream, EncodedImageFormat.Png), Is.True);
        return path;
    }

    private static ValueTask<ElementAddResult> AddPictureAsync(EditViewModel editor, string path, string name) =>
        editor
            .GetRequiredService<IElementAdder>()
            .AddAsync(
                [
                    new ElementDescription(
                        MediaTime.Zero,
                        MediaTime.FromSeconds(2),
                        0,
                        new ElementSource.File(path),
                        name
                    ),
                ],
                CancellationToken.None
            );
}
