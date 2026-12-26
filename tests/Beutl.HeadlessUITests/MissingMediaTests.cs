using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.MissingMediaTab.ViewModels;
using Beutl.Editor.Components.MissingMediaTab.Views;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D.Models;
using Beutl.IO;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

public partial class MissingMediaTests
{
    [AvaloniaTest]
    public async Task Opening_missing_media_shows_a_persistent_notification_that_opens_one_repair_tab()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory();
        string original = Path.Combine(directory, "image.png");
        File.WriteAllBytes(original, s_png);
        using (editor.HistoryManager.SuppressRecording())
            AddImage(editor.Scene, original);
        await editor.SaveAsync();
        await editor.WaitForMediaFingerprintsAsync();
        string projectPath = editor.Scene.FindHierarchicalParent<Project>()!.Uri!.LocalPath;
        string moved = Path.Combine(directory, "renamed.png");
        File.Move(original, moved);
        var handler = new CaptureNotificationHandler();

        using var notifications = new NotificationCapture(TestShell.Notifications, handler.Show);
        try
        {
            editor = await TestShell.ReopenAsync(projectPath);
            editor.NotifyMissingMedia();
            await editor.WaitForMissingMediaAsync();
            Notification notification = handler.Notifications.Single();
            Assert.Multiple(() =>
            {
                Assert.That(notification.Expiration, Is.EqualTo(Timeout.InfiniteTimeSpan));
                Assert.That(notification.Type, Is.EqualTo(NotificationType.Warning));
                Assert.That(notification.Message, Does.Contain(editor.Scene.Name.Value));
                Assert.That(notification.Actions, Has.Count.EqualTo(1));
                Assert.That(editor.FindToolTab<MissingMediaViewModel>(), Is.Null);
            });
            notification.Actions![0].Callback();
            await HeadlessTestHelpers.WaitUntilAsync(
                () => editor.FindToolTab<MissingMediaViewModel>() != null,
                pump: false
            );
            var tool = editor.FindToolTab<MissingMediaViewModel>()!;
            Assert.That(tool, Is.Not.Null);
            notification.Actions[0].Callback();
            Assert.That(editor.FindToolTab<MissingMediaViewModel>(), Is.SameAs(tool));
            Assert.That(
                editor.DockHost.Factory.EnumerateTools().Count(item => item.ToolContext is MissingMediaViewModel),
                Is.EqualTo(1)
            );
            Assert.That(
                editor.DockHost.Factory.EnumerateTools().Single(item => item.ToolContext == tool).Owner,
                Is.SameAs(editor.DockHost.Factory.GetAnchoredDock(Beutl.Extensibility.DockAnchor.Right))
            );
            Assert.That(notification.Actions[0].DismissOnInvoke, Is.False);
            Assert.That(notification.CancellationToken.IsCancellationRequested, Is.False);
            var editView = new EditView { DataContext = editor };
            var window = new Window
            {
                Content = editView,
                Width = 1280,
                Height = 900,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                var toolView = editView.GetVisualDescendants().OfType<MissingMediaView>().Single();
                Assert.That(toolView.DataContext, Is.SameAs(tool));
                Assert.That(window.OwnedWindows, Is.Empty);
            }
            finally
            {
                window.Close();
            }
            await tool.SetReplacementAsync(tool.Rows.Single(), moved);
            await tool.WaitForCandidatesAsync();
            Assert.That(await tool.ApplyAsync(), Is.True, tool.Error.Value);
            Assert.That(tool.Rows, Is.Empty);
            Assert.That(notification.CancellationToken.IsCancellationRequested, Is.True);
            var saved = CoreSerializer.RestoreFromUri<Scene>(editor.Scene.Uri!);
            Assert.That(
                ((SourceImage)saved.Children.Single().Objects.Single()).Source.Value!.Uri.LocalPath,
                Is.EqualTo(moved)
            );
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Repair_tab_keeps_unresolved_rows_and_notifications_until_the_editor_closes()
    {
        await TestReset.ResetShellAsync();

        var handler = new CaptureNotificationHandler();
        using var notifications = new NotificationCapture(TestShell.Notifications, handler.Show);
        try
        {
            var editor = await CreateEditorAsync();
            string directory = NewDirectory();
            using (editor.HistoryManager.SuppressRecording())
            {
                AddImage(editor.Scene, Path.Combine(directory, "old", "first.png"));
                AddImage(editor.Scene, Path.Combine(directory, "old", "second.png"));
            }
            editor.NotifyMissingMedia();
            await editor.WaitForMissingMediaAsync();
            Notification notification = handler.Notifications.Single();
            await editor.OpenMissingMediaAsync();
            var tool = editor.FindToolTab<MissingMediaViewModel>()!;
            tool.Rows.Single(row => row.Name == "second.png").IsOffline.Value = true;
            string replacement = Path.Combine(directory, "first.png");
            File.WriteAllBytes(replacement, s_png);
            await tool.SetReplacementAsync(tool.Rows.Single(row => row.Name == "first.png"), replacement);
            await tool.WaitForCandidatesAsync();
            Assert.That(await tool.ApplyAsync(), Is.True, tool.Error.Value);
            Assert.That(tool.Rows.Single().Name, Is.EqualTo("second.png"));
            Assert.That(tool.Rows.Single().IsOffline.Value, Is.True);
            Assert.That(notification.CancellationToken.IsCancellationRequested, Is.False);
            editor.CloseToolTab(tool);
            Assert.That(editor.FindToolTab<MissingMediaViewModel>(), Is.Null);
            await editor.OpenMissingMediaAsync();
            Assert.That(editor.FindToolTab<MissingMediaViewModel>(), Is.Not.SameAs(tool));
            await TestReset.ResetShellAsync();
            Assert.That(notification.CancellationToken.IsCancellationRequested, Is.True);
            notification.Actions![0].Callback();
            Assert.That(TestShell.Editor.TabItems, Is.Empty);
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    private sealed class CaptureNotificationHandler : INotificationServiceHandler
    {
        public List<Notification> Notifications { get; } = [];

        public void Show(Notification notification) => Notifications.Add(notification);
    }

    [AvaloniaTest]
    public async Task A_repair_uses_the_current_scene_references_after_edits_with_the_tab_open()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory();
        string original = Path.Combine(directory, "missing.png");
        string replacement = Path.Combine(directory, "replacement.png");
        File.WriteAllBytes(replacement, s_png);
        Element removed;
        using (editor.HistoryManager.SuppressRecording())
            removed = AddImage(editor.Scene, original);
        try
        {
            await editor.OpenMissingMediaAsync();
            var tool = editor.FindToolTab<MissingMediaViewModel>()!;
            await tool.SetReplacementAsync(tool.Rows.Single(), replacement);
            await tool.WaitForCandidatesAsync();
            using (editor.HistoryManager.SuppressRecording())
            {
                editor.Scene.Children.Remove(removed);
                AddImage(editor.Scene, original, "First new reference");
                AddImage(editor.Scene, original, "Second new reference");
            }
            Assert.That(await tool.ApplyAsync(), Is.True, tool.Error.Value);
            Assert.That(tool.Rows, Is.Empty);
            Assert.That(
                editor.Scene.Children.Select(element =>
                    ((SourceImage)element.Objects.Single()).Source.Value!.Uri.LocalPath
                ),
                Is.All.EqualTo(replacement)
            );
            Assert.That(((SourceImage)removed.Objects.Single()).Source.Value!.Uri.LocalPath, Is.EqualTo(original));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    private static readonly byte[] s_png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII="
    );

    [AvaloniaTest]
    public async Task Repair_targets_do_not_follow_uri_changes_from_earlier_rows()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory();
        string firstPath = Path.Combine(directory, "first.png");
        string secondPath = Path.Combine(directory, "second.png");
        string replacement = Path.Combine(directory, "replacement.png");
        using (editor.HistoryManager.SuppressRecording())
        {
            AddImage(editor.Scene, firstPath, "First");
            AddImage(editor.Scene, secondPath, "Second");
        }
        try
        {
            using var tool = new MissingMediaViewModel(editor);
            File.WriteAllBytes(secondPath, s_png);
            File.WriteAllBytes(replacement, s_png);
            await tool.SetReplacementAsync(tool.Rows.Single(row => row.Name == "first.png"), secondPath);
            await tool.WaitForCandidatesAsync();
            await tool.SetReplacementAsync(tool.Rows.Single(row => row.Name == "second.png"), replacement);
            await tool.WaitForCandidatesAsync();
            Assert.That(await tool.ApplyAsync(), Is.True, tool.Error.Value);
            Assert.That(
                ((SourceImage)editor.Scene.Children[0].Objects.Single()).Source.Value!.Uri.LocalPath,
                Is.EqualTo(secondPath)
            );
            Assert.That(
                ((SourceImage)editor.Scene.Children[1].Objects.Single()).Source.Value!.Uri.LocalPath,
                Is.EqualTo(replacement)
            );
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    private static string NewDirectory() =>
        Directory
            .CreateDirectory(Path.Combine(BeutlHomeIsolation.CurrentHome!, "relink-" + Guid.NewGuid().ToString("N")))
            .FullName;

    private static Element AddImage(Scene scene, string path, string name = "Clip")
    {
        var element = new Element { Name = { Value = name }, Length = { Value = MediaTime.FromSeconds(3) } };
        if (scene.Uri != null)
            element.Uri = new Uri(
                Path.Combine(Path.GetDirectoryName(scene.Uri.LocalPath)!, $"{element.Id.Value}.belm")
            );
        element.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(path) } });
        scene.Children.Add(element);
        return element;
    }

    [AvaloniaTest]
    public void Detection_groups_references_and_finds_animated_and_font_sources()
    {
        string directory = NewDirectory();
        var scene = new Scene();
        string imagePath = Path.Combine(directory, "missing.png");
        Element first = AddImage(scene, imagePath, "First");
        Element second = AddImage(scene, imagePath, "Second");
        var video = new SourceVideo();
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(
            new KeyFrame<VideoSource?>
            {
                KeyTime = { Value = MediaTime.Zero },
                Value = { Value = VideoSource.Open(Path.Combine(directory, "missing.mp4")) },
            }
        );
        video.Source.SetKeyFrameAnimation(animation);
        first.Objects.Add(video);
        first.Objects.Add(
            new SourceSound { Source = { Value = SoundSource.Open(Path.Combine(directory, "missing.wav")) } }
        );
        ((SourceImage)first.Objects[0]).FilterEffect.Value = new Beutl.Graphics.Effects.LutEffect
        {
            Source = { Value = CubeSource.Open(Path.Combine(directory, "missing.cube")) },
        };
        first.Objects.Add(
            new Beutl.Graphics.Shapes.TextBlock
            {
                FontFamily = { Value = new Beutl.Media.FontFamily("Absent Test Font") },
            }
        );

        var missing = new MissingMediaService(_ => false, TestShell.Decoders).FindMissing(scene);
        Assert.Multiple(() =>
        {
            Assert.That(
                missing.Select(item => item.Kind),
                Is.EquivalentTo(
                    new[]
                    {
                        MissingMediaKind.Image,
                        MissingMediaKind.Video,
                        MissingMediaKind.Sound,
                        MissingMediaKind.Cube,
                        MissingMediaKind.Font,
                    }
                )
            );
            Assert.That(
                missing
                    .Single(item => item.Kind == MissingMediaKind.Image)
                    .References.Select(reference => reference.Element),
                Is.EquivalentTo(new[] { first, second })
            );
            Assert.That(
                missing.Single(item => item.Kind == MissingMediaKind.Video).References.Single().Element,
                Is.SameAs(first)
            );
        });
    }

    [AvaloniaTest]
    [TestCase("asset.png")]
    [TestCase("asset one.png")]
    [TestCase("素材 一.png")]
    public async Task Ambiguous_names_are_skipped_and_saved_hashes_find_renamed_files(string fileName)
    {
        string directory = NewDirectory();
        string original = Path.Combine(directory, fileName);
        File.WriteAllText(original, "original");
        var scene = new Scene { Uri = new Uri(Path.Combine(directory, "scene.scene")) };
        AddImage(scene, original);
        var service = new MissingMediaService(_ => true, TestShell.Decoders);
        await service.UpdateFingerprintsAsync(scene);
        CoreSerializer.StoreToUri(scene, scene.Uri);
        string search = Path.Combine(directory, "moved");
        Directory.CreateDirectory(Path.Combine(search, "a"));
        Directory.CreateDirectory(Path.Combine(search, "b"));
        File.WriteAllText(Path.Combine(search, "a", fileName), "wrongone");
        File.WriteAllText(Path.Combine(search, "b", fileName), "alsowrng");
        string renamed = Path.Combine(search, "renamed.png");
        File.Move(original, renamed);
        var restored = CoreSerializer.RestoreFromUri<Scene>(scene.Uri);
        var item = service.FindMissing(restored).Single();
        Assert.That(item.Fingerprint, Is.Not.Null);
        Assert.That((await service.FindMatchesAsync([item], search))[item].Single(), Is.EqualTo(renamed));
        restored.SetMediaFingerprints([]);
        Assert.That(await service.FindMatchesAsync(service.FindMissing(restored), search), Is.Empty);
    }

    [AvaloniaTest]
    public async Task Invalid_candidate_does_not_change_the_original_reference()
    {
        string directory = NewDirectory();
        var scene = new Scene();
        string original = Path.Combine(directory, "missing.png");
        AddImage(scene, original);
        string invalid = Path.Combine(directory, "invalid.png");
        File.WriteAllText(invalid, "not an image");
        var service = new MissingMediaService(_ => true, TestShell.Decoders);
        MissingMedia item = service.FindMissing(scene).Single();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await service.ValidateAsync(item, invalid));
        Assert.That(item.References.Single().Source!.Uri.LocalPath, Is.EqualTo(original));
    }

    [AvaloniaTest]
    public async Task Malformed_luts_are_rejected_and_relinked_luts_discard_the_old_cache()
    {
        string directory = NewDirectory();
        string first = Path.Combine(directory, "first.cube");
        string second = Path.Combine(directory, "second.cube");
        File.WriteAllText(first, "LUT_1D_SIZE 2\n0 0 0\n1 1 1\n");
        File.WriteAllText(second, "LUT_1D_SIZE 2\n1 0 0\n0 1 1\n");
        var source = CubeSource.Open(first);
        using var resource = source.ToResource(
            new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }
        );
        CubeFile original = resource.Cube!;
        Assert.That(original, Is.Not.Null);
        ResourceRelocationService.RelinkFileSource(source, new Uri(second));
        bool versionBumped = false;
        resource.Reconcile(
            source,
            new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders },
            ref versionBumped
        );
        Assert.That(resource.Cube, Is.Not.SameAs(original));
        Assert.That(resource.Cube!.Data[0].X, Is.EqualTo(1));
        string invalid = Path.Combine(directory, "truncated.cube");
        File.WriteAllText(invalid, "LUT_1D_SIZE 2\n0 0 0\n");
        var missing = new MissingMedia(
            MissingMediaKind.Cube,
            new Uri(Path.Combine(directory, "missing.cube")),
            null,
            [],
            null
        );
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await new MissingMediaService(TestShell.FontManager, TestShell.Decoders)
                .ValidateAsync(missing, invalid)
                .WaitAsync(TimeSpan.FromSeconds(3))
        );
    }

    [AvaloniaTest]
    public void Relinking_updates_an_already_open_property_editor_without_replacing_the_source()
    {
        string directory = NewDirectory();
        string oldPath = Path.Combine(directory, "missing.png");
        string newPath = Path.Combine(directory, "replacement.png");
        File.WriteAllBytes(newPath, s_png);
        var image = new SourceImage { Source = { Value = ImageSource.Open(oldPath) } };
        using var vm = new Beutl.Editor.Components.PropertyEditors.ViewModels.ImageSourceEditorViewModel(
            new Beutl.PropertyAdapters.EnginePropertyAdapter<ImageSource?>(image.Source, image)
        );
        ImageSource original = image.Source.Value!;
        ResourceRelocationService.RelinkFileSource(original, new Uri(newPath));
        Assert.That(vm.FileInfo.Value!.FullName, Is.EqualTo(newPath));
        Assert.That(image.Source.Value, Is.SameAs(original));
    }

    [AvaloniaTest]
    public async Task Font_matches_are_bundled_and_available_after_reopening_the_project()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await CreateEditorAsync();
        string directory = NewDirectory();
        string fontPath = Path.Combine(directory, "renamed-font.ttf");
        using (var input = typeof(MissingMediaTests).Assembly.GetManifestResourceStream("ProjectFontFixture.ttf")!)
        using (var output = File.Create(fontPath))
            input.CopyTo(output);
        var family = new Beutl.Media.FontFamily("Beutl Test Variable");
        var text = new Beutl.Graphics.Shapes.TextBlock
        {
            Text = { Value = "Relink test" },
            FontFamily = { Value = family },
        };
        using (editor.HistoryManager.SuppressRecording())
        {
            Element element = AddImage(editor.Scene, Path.Combine(directory, "missing.png"));
            element.Objects.Clear();
            element.Objects.Add(text);
        }
        using var textResource = text.ToResource(
            new CompositionContext(MediaTime.Zero)
            {
                Fonts = ((FontManager)editor.GetService(typeof(FontManager))!),
                Decoders = TestShell.Decoders,
            }
        );
        var fallbackText = textResource.GetTextElements();
        using var vm = new MissingMediaViewModel(editor);
        Assert.That(vm.Rows.Single().Media.Kind, Is.EqualTo(MissingMediaKind.Font));
        await vm.SetReplacementAsync(vm.Rows.Single(), fontPath);
        await vm.WaitForCandidatesAsync();
        Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
        bool versionBumped = false;
        textResource.Reconcile(
            text,
            new CompositionContext(MediaTime.Zero)
            {
                Fonts = ((FontManager)editor.GetService(typeof(FontManager))!),
                Decoders = TestShell.Decoders,
            },
            ref versionBumped
        );
        Assert.That(
            textResource.GetTextElements(),
            Is.Not.SameAs(fallbackText),
            "Relinking refreshes a cached fallback font without changing the text."
        );
        string projectPath = editor.Scene.FindHierarchicalParent<Project>()!.Uri!.LocalPath;
        Assert.That(
            File.Exists(Path.Combine(Path.GetDirectoryName(projectPath)!, "resources", "fonts", "renamed-font.ttf")),
            Is.True
        );
        await TestReset.ResetShellAsync();
        await TestShell.Project.OpenProject(projectPath);
        Assert.That(TestShell.Project.ProjectFonts!.IsRegistered(family), Is.True);
        Assert.That(
            new MissingMediaService(TestShell.Project.ProjectFonts!, TestShell.Decoders).FindMissing(
                BeutlApplication.Current.ActiveProject.Value!.Items.OfType<Scene>().Single()
            ),
            Is.Empty
        );
        await TestReset.ResetShellAsync();
    }

    [AvaloniaTest]
    public async Task One_folder_repairs_300_assets_and_persists_their_references()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await CreateEditorAsync();
        string directory = NewDirectory();
        string projectPath = editor.Scene.FindHierarchicalParent<Project>()!.Uri!.LocalPath;
        Guid sceneId = editor.Scene.Id.Value;
        using (editor.HistoryManager.SuppressRecording())
        {
            for (int i = 0; i < 300; i++)
            {
                string name = $"image-{i:D3}.png";
                AddImage(editor.Scene, Path.Combine(directory, "old", name), name);
                File.WriteAllBytes(Path.Combine(directory, name), s_png);
            }
        }
        using var vm = new MissingMediaViewModel(editor);
        Assert.That(vm.Rows, Has.Count.EqualTo(300));
        await vm.SetReplacementAsync(vm.Rows[0], Path.Combine(directory, vm.Rows[0].Name));
        await vm.WaitForCandidatesAsync();
        Assert.That(
            vm.Rows.Skip(1).All(row => row.CandidatePath.Value != null && row.ReplacementPath.Value == null),
            Is.True,
            vm.Error.Value
        );
        vm.UseAllCandidates();
        Assert.That(vm.Rows.All(row => row.ReplacementPath.Value != null), Is.True, vm.Error.Value);
        Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
        Assert.That(editor.HistoryManager.UndoCount, Is.Zero, "Repairs are separate from editing history.");
        Assert.That(TestShell.Configuration.EditorConfig.LastMediaDirectory.Value, Is.EqualTo(directory));
        await editor.WaitForMediaFingerprintsAsync();
        // The repair saved the scene before the replacements were hashed, so the next save writes their fingerprints.
        Assert.That(editor.Scene.MediaFingerprints, Has.Count.EqualTo(300));
        Assert.That(await editor.SaveAsync(), Is.True);
        await editor.WaitForMediaFingerprintsAsync();
        await TestReset.ResetShellAsync();
        await TestShell.Project.OpenProject(projectPath);
        Scene reopened = BeutlApplication
            .Current.ActiveProject.Value!.Items.OfType<Scene>()
            .Single(scene => scene.Id.Value == sceneId);
        Assert.That(new MissingMediaService(TestShell.FontManager, TestShell.Decoders).FindMissing(reopened), Is.Empty);
        Assert.That(reopened.Children, Has.Count.EqualTo(300));
        Assert.That(reopened.MediaFingerprints, Has.Count.EqualTo(300));
        await TestReset.ResetShellAsync();
    }

    [AvaloniaTest]
    public void Missing_image_and_video_resources_have_a_visible_offline_frame()
    {
        string directory = NewDirectory();
        var image = ImageSource.Open(Path.Combine(directory, "absent.png"));
        using var imageResource = image.ToResource(
            new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }
        );
        var video = VideoSource.Open(Path.Combine(directory, "absent.mp4"));
        using var videoResource = video.ToResource(
            new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }
        );
        Assert.Multiple(() =>
        {
            Assert.That(imageResource.IsOffline, Is.True);
            Assert.That(imageResource.Bitmap, Is.Not.Null);
            Assert.That(imageResource.FrameSize, Is.EqualTo(new Beutl.Media.PixelSize(320, 180)));
            Assert.That(videoResource.IsOffline, Is.True);
            Assert.That(videoResource.Read(0, out var frame), Is.True);
            frame?.Dispose();
        });
        File.WriteAllBytes(Path.Combine(directory, "restored.png"), s_png);
        ResourceRelocationService.RelinkFileSource(image, new Uri(Path.Combine(directory, "restored.png")));
        bool versionBumped = false;
        imageResource.Reconcile(
            image,
            new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders },
            ref versionBumped
        );
        Assert.That(imageResource.IsOffline, Is.False);
        Assert.That(imageResource.FrameSize.Width, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public void A_missing_model_survives_deserialization_and_relink_preserves_mesh_edits()
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, "triangle.obj");
        File.WriteAllText(path, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        model.Children.Single().Name.Value = "Edited mesh";
        var scene = new Scene { Uri = new Uri(Path.Combine(directory, "model.scene")) };
        var element = AddImage(scene, Path.Combine(directory, "offline.png"));
        element.Objects.Clear();
        element.Objects.Add(model);
        CoreSerializer.StoreToUri(scene, scene.Uri);
        string moved = Path.Combine(directory, "moved.obj");
        File.Move(path, moved);
        var restored = CoreSerializer.RestoreFromUri<Scene>(scene.Uri);
        var restoredModel = (Model3D)restored.Children.Single().Objects.Single();
        var child = restoredModel.Children.Single();
        var missing = new MissingMediaService(_ => true, TestShell.Decoders).FindMissing(restored).Single();
        Assert.That(missing.Kind, Is.EqualTo(MissingMediaKind.Model));
        ResourceRelocationService.RelinkFileSource(restoredModel.Source.Value!, new Uri(moved));
        Assert.That(restoredModel.Children.Single(), Is.SameAs(child));
        Assert.That(child.Name.Value, Is.EqualTo("Edited mesh"));
    }

    [AvaloniaTest]
    public async Task Same_uri_image_relink_recovers_the_existing_preview_resource_through_the_repair_tool()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await CreateEditorAsync();
        string path = Path.Combine(NewDirectory(), "restored.png");
        Element element;
        using (editor.HistoryManager.SuppressRecording())
            element = AddImage(editor.Scene, path);
        var drawable = (SourceImage)element.Objects.Single();
        ImageSource source = drawable.Source.Value!;
        var compositor = editor.Renderer.Value.Compositor;
        // The app evaluates this compositor only on the render thread, so the preview cannot redraw at the same time.
        var initial = await RenderThread.Dispatcher.InvokeAsync(() =>
            (SourceImage.Resource)compositor.EvaluateGraphics(MediaTime.Zero).Objects.Single()
        );
        Assert.That(initial.Source!.IsOffline, Is.True);
        using var vm = new MissingMediaViewModel(editor);
        File.WriteAllBytes(path, s_png);
        // A second consumer can populate the shared cache before the relink is applied.
        using var shared = source.ToResource(
            new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }
        );
        Assert.That(shared.IsOffline, Is.False);
        await vm.SetReplacementAsync(vm.Rows.Single(), path);
        await vm.WaitForCandidatesAsync();
        Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
        // After the redraw that the relink queues, read what the evaluation leaves before another one can change it.
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(120));
        var (repaired, offline, bitmap, width) = await RenderThread.Dispatcher.InvokeAsync(() =>
        {
            var resource = (SourceImage.Resource)compositor.EvaluateGraphics(MediaTime.Zero).Objects.Single();
            return (resource, resource.Source!.IsOffline, resource.Source.Bitmap, resource.Source.FrameSize.Width);
        });
        Assert.That(repaired, Is.SameAs(initial));
        Assert.That(offline, Is.False);
        Assert.That(
            bitmap,
            Is.Not.SameAs(shared.Bitmap),
            "Relinking must discard a live shared decode at the same URI."
        );
        Assert.That(width, Is.EqualTo(1));
        Assert.That(drawable.Source.Value, Is.SameAs(source));
        await TestReset.ResetShellAsync();
    }

    [AvaloniaTest]
    public void Same_uri_lut_relink_recovers_existing_resources_and_discards_shared_data()
    {
        string path = Path.Combine(NewDirectory(), "restored.cube");
        var source = CubeSource.Open(path);
        using var existing = source.ToResource(
            new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }
        );
        Assert.That(existing.Cube, Is.Null);
        File.WriteAllText(path, "LUT_1D_SIZE 2\n0 0 0\n1 1 1\n");
        using var shared = source.ToResource(
            new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }
        );
        Assert.That(shared.Cube, Is.Not.Null);
        ResourceRelocationService.RelinkFileSource(source, source.Uri);
        bool versionBumped = false;
        existing.Reconcile(
            source,
            new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders },
            ref versionBumped
        );
        Assert.That(existing.Cube, Is.Not.Null);
        Assert.That(existing.Cube, Is.Not.SameAs(shared.Cube));
        CubeFile recovered = existing.Cube!;
        existing.Reconcile(
            source,
            new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders },
            ref versionBumped
        );
        Assert.That(existing.Cube, Is.SameAs(recovered), "An unchanged source should not reopen on every frame.");
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void Same_uri_video_and_audio_relink_reopens_existing_readers_once(bool video)
    {
        string path = Path.Combine(NewDirectory(), video ? "restored.relink-video" : "restored.relink-audio");
        var decoder = new RestoredMediaDecoder();
        TestShell.Decoders.Register(decoder);
        try
        {
            MediaSource source = video ? VideoSource.Open(path) : SoundSource.Open(path);
            using var existing = source.ToResource(
                new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }
            );
            using var second = source.ToResource(
                new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }
            );
            static MediaReader? Reader(EngineObject.Resource resource) =>
                resource switch
                {
                    VideoSource.Resource v => v.MediaReader,
                    SoundSource.Resource s => s.MediaReader,
                    _ => null,
                };
            // Each resource reads through its own handle; every opened reader reports its own stream info.
            object? Opened(EngineObject.Resource resource) =>
                video ? Reader(resource)?.VideoInfo : Reader(resource)?.AudioInfo;
            Assert.That(Reader(existing), Is.Null);
            File.WriteAllBytes(path, [1]);
            ResourceRelocationService.RelinkFileSource(source, source.Uri);
            bool versionBumped = false;
            existing.Reconcile(
                source,
                new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders },
                ref versionBumped
            );
            second.Reconcile(
                source,
                new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders },
                ref versionBumped
            );
            Assert.That(Reader(existing), Is.Not.Null);
            Assert.That(Opened(second), Is.SameAs(Opened(existing)));
            Assert.That(decoder.OpenCount, Is.EqualTo(1));
            using var shared = source.ToResource(
                new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders }
            );
            object previous = Opened(shared)!;
            ResourceRelocationService.RelinkFileSource(source, source.Uri);
            existing.Reconcile(
                source,
                new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders },
                ref versionBumped
            );
            second.Reconcile(
                source,
                new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders },
                ref versionBumped
            );
            Assert.That(Opened(existing), Is.Not.SameAs(previous));
            Assert.That(decoder.OpenCount, Is.EqualTo(2));
            existing.Reconcile(
                source,
                new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders },
                ref versionBumped
            );
            second.Reconcile(
                source,
                new CompositionContext(MediaTime.Zero) { Fonts = TestShell.FontManager, Decoders = TestShell.Decoders },
                ref versionBumped
            );
            Assert.That(
                decoder.OpenCount,
                Is.EqualTo(2),
                "The relink should cause a single shared reopen, not repeated opens per frame."
            );
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
        }
    }

    private sealed class RestoredMediaDecoder : IDecoderInfo
    {
        public string Name => "Restored media test decoder";
        public int OpenCount { get; private set; }
        public bool VideoOnly { get; init; }

        public IEnumerable<string> VideoExtensions() => [".relink-video"];

        public IEnumerable<string> AudioExtensions() => [".relink-audio"];

        public MediaReader Open(string file, MediaOptions options)
        {
            OpenCount++;
            var reader = new Moq.Mock<MediaReader>();
            reader.SetupGet(value => value.HasVideo).Returns(options.StreamsToLoad == MediaMode.Video);
            reader.SetupGet(value => value.HasAudio).Returns(options.StreamsToLoad == MediaMode.Audio && !VideoOnly);
            reader
                .SetupGet(value => value.VideoInfo)
                .Returns(
                    new VideoStreamInfo(
                        "test",
                        new Rational(2, 1),
                        new Beutl.Media.PixelSize(2, 2),
                        new Rational(30, 1)
                    )
                );
            reader
                .SetupGet(value => value.AudioInfo)
                .Returns(new AudioStreamInfo("test", new Rational(2, 1), 44100, 2));
            return reader.Object;
        }
    }

    [AvaloniaTest]
    [TestCase(320, 540, "en")]
    [TestCase(320, 540, "ja")]
    [TestCase(280, 540, "ja")]
    [TestCase(360, 680, "en")]
    [TestCase(400, 680, "ja")]
    [TestCase(760, 440, "en")]
    public async Task Tool_renders_grouped_rows_with_aligned_actions_and_allows_invalid_files_to_stay_offline(
        int width,
        int height,
        string culture
    )
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await CreateEditorAsync();
        string directory = NewDirectory();
        using (editor.HistoryManager.SuppressRecording())
        {
            for (int i = 0; i < 350; i++)
                AddImage(
                    editor.Scene,
                    Path.Combine(directory, "previous-media-folder", $"footage-{i:D3}.png"),
                    $"Shot {i:D3}"
                );
        }
        var previousCulture = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo(culture);
        using var vm = new MissingMediaViewModel(editor);
        var view = new MissingMediaView { DataContext = vm };
        var dialog = new Window
        {
            Content = view,
            Width = width,
            Height = height,
            RequestedThemeVariant = ThemeVariant.Light,
        };
        try
        {
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            var rows = view.FindControl<ItemsRepeater>("MissingMediaItems")!
                .GetVisualDescendants()
                .OfType<Border>()
                .Where(border => border.Name == "MediaRow")
                .ToArray();
            Assert.That(
                rows.Length,
                Is.InRange(1, 20),
                "Only rows near the viewport are realized for the 350-item list."
            );
            Assert.That(view.GetVisualDescendants().OfType<ListBox>(), Is.Empty);
            var firstRow = rows[0];
            var texts = firstRow.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().ToArray();
            var kindText = texts.Single(text => text.Name == "MediaKindText");
            var nameText = texts.Single(text => text.Name == "MediaNameText");
            Assert.That(
                nameText.TranslatePoint(default, firstRow)!.Value.Y,
                Is.LessThan(kindText.TranslatePoint(default, firstRow)!.Value.Y)
            );
            Assert.That(
                firstRow.Bounds.Height,
                Is.LessThan(100),
                "Hidden candidate and detail panels leave no empty row space."
            );
            double actionBottom = firstRow
                .GetVisualDescendants()
                .OfType<Button>()
                .Max(button => button.TranslatePoint(default, firstRow)!.Value.Y + button.Bounds.Height);
            Assert.That(
                firstRow.Bounds.Height - actionBottom,
                Is.InRange(8, 12),
                "Only the row padding remains below its actions."
            );
            Assert.That(view.FindControl<Button>("ApplyButton")!.IsEnabled, Is.False);
            var mediaGroup = view.FindControl<Border>("MediaGroup")!;
            var applyButton = view.FindControl<Button>("ApplyButton")!;
            Assert.That(
                mediaGroup.TranslatePoint(default, view)!.Value.X,
                Is.EqualTo(8).Within(1),
                "Match the Proxies tab's horizontal content margin."
            );
            var footerBorder = view.FindControl<Border>("FooterBorder")!;
            Assert.That(footerBorder.TranslatePoint(default, view)!.Value.X, Is.Zero);
            Assert.That(
                footerBorder.Bounds.Width,
                Is.EqualTo(view.Bounds.Width),
                "The footer separator spans the entire tab."
            );
            Assert.That(
                applyButton.TranslatePoint(default, view)!.Value.X,
                Is.EqualTo(mediaGroup.TranslatePoint(default, view)!.Value.X).Within(1),
                "Panel controls share the same left edge."
            );
            Assert.That(
                applyButton.Bounds.Width,
                Is.EqualTo(mediaGroup.Bounds.Width).Within(1),
                "Rows and primary actions share a width."
            );
            var replaceText = firstRow
                .GetVisualDescendants()
                .OfType<Avalonia.Controls.TextBlock>()
                .Single(text => text.Name == "ReplaceButtonText");
            Assert.That(replaceText.Text, Is.EqualTo(Beutl.Language.MissingMediaStrings.ReplaceAction));
            Assert.That(replaceText.Text, Does.Not.Contain("…"));
            Assert.That(replaceText.TextTrimming, Is.EqualTo(Avalonia.Media.TextTrimming.None));
            foreach (var button in firstRow.GetVisualDescendants().OfType<Button>())
            {
                var position = button.TranslatePoint(default, firstRow)!.Value;
                Assert.That(position.X + button.Bounds.Width, Is.LessThanOrEqualTo(firstRow.Bounds.Width + 1));
            }
            string invalid = Path.Combine(directory, "unknown.png");
            File.WriteAllText(invalid, "not an image");
            await vm.SetReplacementAsync(vm.Rows[0], invalid);
            await vm.WaitForCandidatesAsync();
            vm.Rows[0].IsOffline.Value = true;
            HeadlessTestHelpers.Render(3);
            Assert.That(vm.Rows[0].ReplacementPath.Value, Is.Null);
            Assert.That(vm.Error.Value, Is.Not.Null);
            Assert.That(view.FindControl<Border>("ErrorBanner")!.IsVisible, Is.True);
            var detailsToggle = firstRow
                .GetVisualDescendants()
                .OfType<ToggleButton>()
                .Single(button => button.Name == "DetailsToggle");
            detailsToggle.IsChecked = true;
            HeadlessTestHelpers.Render(3);
            Assert.That(vm.Rows[0].IsExpanded.Value, Is.True);
            Assert.That(
                firstRow
                    .GetVisualDescendants()
                    .OfType<Border>()
                    .Single(border => border.Name == "DetailsPanel")
                    .IsVisible,
                Is.True
            );
            Assert.That(view.FindControl<Button>("ApplyButton")!.IsEnabled, Is.False);
        }
        finally
        {
            dialog.Close();
            System.Globalization.CultureInfo.CurrentUICulture = previousCulture;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(false, "en")]
    [TestCase(true, "ja")]
    public async Task Repair_row_menu_preserves_offline_choices_and_the_empty_state_shows_completion(
        bool dark,
        string culture
    )
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory();
        string replacement = Path.Combine(directory, "replacement.png");
        File.WriteAllBytes(replacement, s_png);
        using (editor.HistoryManager.SuppressRecording())
            AddImage(editor.Scene, Path.Combine(directory, "missing.png"));
        var previousCulture = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo(culture);
        using var vm = new MissingMediaViewModel(editor);
        var view = new MissingMediaView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 320,
            Height = 460,
            RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var row = vm.Rows.Single();
            var moreButton = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "MoreButton");
            var flyout = (FAMenuFlyout)moreButton.Flyout!;
            flyout.ShowAt(moreButton);
            HeadlessTestHelpers.Render(3);
            var offlineItem = (FAToggleMenuFlyoutItem)flyout.Items.Cast<object>().Single();
            Assert.That(offlineItem.DataContext, Is.SameAs(row));
            Assert.That(offlineItem.Text, Is.EqualTo(Beutl.Language.MissingMediaStrings.KeepOffline));
            Assert.That(row.IsOffline.Value, Is.False);
            Assert.That(flyout.IsOpen, Is.True);

            Assert.That(offlineItem.Focus(NavigationMethod.Directional), Is.True);
            TopLevel menuRoot = TopLevel.GetTopLevel(offlineItem)!;
            menuRoot.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            menuRoot.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            HeadlessTestHelpers.Render(3);
            Assert.That(row.IsOffline.Value, Is.True);
            Assert.That(row.StateText.Value, Is.EqualTo(Beutl.Language.MissingMediaStrings.Offline));
            Assert.That(row.StateKind.Value, Is.EqualTo(Beutl.Controls.StatusLabelKind.Neutral));
            Assert.That(flyout.IsOpen, Is.False);

            flyout.ShowAt(moreButton);
            HeadlessTestHelpers.Render(3);
            Assert.That(offlineItem.IsChecked, Is.True);
            HeadlessTestHelpers.Click(offlineItem, move: true);
            Assert.That(row.IsOffline.Value, Is.False);
            Assert.That(flyout.IsOpen, Is.False);
            await vm.SetReplacementAsync(row, replacement);
            await vm.WaitForCandidatesAsync();
            HeadlessTestHelpers.Render(3);
            Assert.That(row.IsReady.Value, Is.True);
            Assert.That(row.StateText.Value, Is.EqualTo(Beutl.Language.MissingMediaStrings.Ready));
            Assert.That(row.StateKind.Value, Is.EqualTo(Beutl.Controls.StatusLabelKind.Success));
            Assert.That(view.FindControl<Button>("ApplyButton")!.IsEnabled, Is.True);
            Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
            HeadlessTestHelpers.Render(3);
            Assert.That(view.FindControl<Beutl.Controls.EmptyState>("EmptyState")!.IsEffectivelyVisible, Is.True);
            Assert.That(view.FindControl<Button>("ApplyButton")!.IsEffectivelyVisible, Is.False);
        }
        finally
        {
            window.Close();
            System.Globalization.CultureInfo.CurrentUICulture = previousCulture;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_failed_selection_clears_the_previous_ready_replacement()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory();
        using (editor.HistoryManager.SuppressRecording())
            AddImage(editor.Scene, Path.Combine(directory, "missing.png"));
        string valid = Path.Combine(directory, "valid.png");
        string invalid = Path.Combine(directory, "invalid.png");
        File.WriteAllBytes(valid, s_png);
        File.WriteAllText(invalid, "not an image");
        using var vm = new MissingMediaViewModel(editor);
        await vm.SetReplacementAsync(vm.Rows.Single(), valid);
        await vm.WaitForCandidatesAsync();
        Assert.That(vm.CanApply.Value, Is.True);
        await vm.SetReplacementAsync(vm.Rows.Single(), invalid);
        await vm.WaitForCandidatesAsync();
        Assert.That(vm.Rows.Single().ReplacementPath.Value, Is.Null);
        Assert.That(vm.CanApply.Value, Is.False);
        await TestReset.ResetShellAsync();
    }

    [AvaloniaTest]
    public async Task A_subtree_io_failure_keeps_matches_from_the_remaining_directories()
    {
        string directory = NewDirectory();
        string broken = Directory.CreateDirectory(Path.Combine(directory, "broken")).FullName;
        string healthy = Directory.CreateDirectory(Path.Combine(directory, "healthy")).FullName;
        string partial = Path.Combine(broken, "partial.png");
        string first = Path.Combine(healthy, "first.png");
        string second = Path.Combine(directory, "second.png");
        foreach (string path in new[] { partial, first, second })
            File.WriteAllBytes(path, s_png);
        IEnumerable<string> Entries(string path)
        {
            if (path == broken)
            {
                yield return partial;
                throw new IOException("Subtree disconnected during MoveNext.");
            }
            foreach (string entry in Directory.EnumerateFileSystemEntries(path))
                yield return entry;
        }
        var scene = new Scene();
        foreach (string path in new[] { partial, first, second })
            AddImage(scene, Path.Combine(NewDirectory(), Path.GetFileName(path)));
        var service = new MissingMediaService(_ => true, TestShell.Decoders, Entries);
        var matches = await service.FindMatchesAsync(service.FindMissing(scene), directory);
        Assert.That(matches.Values.SelectMany(paths => paths), Is.EquivalentTo(new[] { partial, first, second }));
    }

    // A library can hold links to media kept elsewhere. A linked folder stays out, as it could lead back up the tree.
    [AvaloniaTest]
    public async Task Linked_files_are_candidates_and_linked_folders_are_not_entered()
    {
        string library = NewDirectory();
        string elsewhere = NewDirectory();
        string real = Path.Combine(elsewhere, "clip.png");
        File.WriteAllBytes(real, s_png);
        string linked = Path.Combine(elsewhere, "folder");
        Directory.CreateDirectory(linked);
        File.WriteAllBytes(Path.Combine(linked, "hidden.png"), s_png);
        string link = Path.Combine(library, "clip.png");
        CreateFileLink(link, real);
        CreateFileLink(Path.Combine(library, "broken.png"), Path.Combine(elsewhere, "gone.png"));
        Directory.CreateSymbolicLink(Path.Combine(library, "folder"), linked);
        Directory.CreateSymbolicLink(Path.Combine(library, "loop"), library);
        var scene = new Scene();
        foreach (string name in new[] { "clip.png", "broken.png", "hidden.png" })
            AddImage(scene, Path.Combine(NewDirectory(), name));
        var service = new MissingMediaService(TestShell.FontManager, TestShell.Decoders);

        var matches = await service.FindMatchesAsync(service.FindMissing(scene), library);

        Assert.That(matches.Values.SelectMany(paths => paths), Is.EqualTo(new[] { link }));
    }

    // The fingerprint describes the file, so it finds the file again however it was reached when it was taken.
    [AvaloniaTest]
    public async Task Fingerprints_of_a_linked_file_describe_the_file_it_leads_to()
    {
        string directory = NewDirectory();
        string real = Path.Combine(directory, "real.png");
        File.WriteAllBytes(real, s_png);
        string link = Path.Combine(directory, "link.png");
        CreateFileLink(link, real);
        var scene = new Scene();
        AddImage(scene, link);
        var service = new MissingMediaService(TestShell.FontManager, TestShell.Decoders);

        await service.UpdateFingerprintsAsync(scene);

        Assert.That(scene.MediaFingerprints.Values.Single().Length, Is.EqualTo(s_png.Length));
        string moved = NewDirectory();
        string renamed = Path.Combine(moved, "renamed.png");
        File.Move(real, renamed);
        File.Delete(link);
        var missing = service.FindMissing(scene).Single();
        Assert.That((await service.FindMatchesAsync([missing], moved))[missing].Single(), Is.EqualTo(renamed));
    }

    // A linked candidate is measured by the file it leads to, not by the link, which is what its fingerprint saved.
    [AvaloniaTest]
    public async Task A_linked_candidate_matches_the_fingerprint_of_the_file_it_leads_to()
    {
        string directory = NewDirectory();
        string original = Path.Combine(directory, "original.png");
        File.WriteAllBytes(original, s_png);
        var scene = new Scene();
        AddImage(scene, original);
        var service = new MissingMediaService(TestShell.FontManager, TestShell.Decoders);
        await service.UpdateFingerprintsAsync(scene);
        string elsewhere = NewDirectory();
        string real = Path.Combine(elsewhere, "real.png");
        File.Move(original, real);
        string library = NewDirectory();
        string link = Path.Combine(library, "renamed.png");
        CreateFileLink(link, real);

        var missing = service.FindMissing(scene).Single();

        Assert.That((await service.FindMatchesAsync([missing], library))[missing].Single(), Is.EqualTo(link));
    }

    private static void CreateFileLink(string path, string target)
    {
        try
        {
            File.CreateSymbolicLink(path, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Ignore($"This account cannot create symbolic links: {ex.Message}");
        }
    }

    [AvaloniaTest]
    public async Task Fingerprinted_files_match_after_their_extension_is_changed()
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, "original.jpeg");
        File.WriteAllBytes(path, s_png);
        var scene = new Scene();
        AddImage(scene, path);
        var service = new MissingMediaService(TestShell.FontManager, TestShell.Decoders);
        await service.UpdateFingerprintsAsync(scene);
        string renamed = Path.Combine(directory, "renamed.jpg");
        File.Move(path, renamed);
        var missing = service.FindMissing(scene).Single();
        Assert.That((await service.FindMatchesAsync([missing], directory))[missing].Single(), Is.EqualTo(renamed));
        await service.ValidateAsync(missing, renamed);
    }

    [AvaloniaTest]
    public async Task Relinking_one_media_kind_retains_the_hash_for_the_remaining_offline_reference()
    {
        string directory = NewDirectory();
        string original = Path.Combine(directory, "video.mp4");
        File.WriteAllText(original, "original");
        var scene = new Scene();
        var element = AddImage(scene, Path.Combine(directory, "missing.png"));
        element.Objects.Clear();
        var video = VideoSource.Open(original);
        var sound = SoundSource.Open(original);
        element.Objects.Add(new SourceVideo { Source = { Value = video } });
        element.Objects.Add(new SourceSound { Source = { Value = sound } });
        var service = new MissingMediaService(TestShell.FontManager, TestShell.Decoders);
        await service.UpdateFingerprintsAsync(scene);
        string replacement = Path.Combine(directory, "different.mp4");
        File.WriteAllText(replacement, "replaced");
        File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(original));
        var old = scene.MediaFingerprints[video.Uri.AbsoluteUri];
        File.Delete(original);
        ResourceRelocationService.RelinkFileSource(video, new Uri(replacement));
        Assert.That(scene.MediaFingerprints.ContainsKey(sound.Uri.AbsoluteUri), Is.True);
        await service.UpdateFingerprintsAsync(scene);
        Assert.That(scene.MediaFingerprints[sound.Uri.AbsoluteUri], Is.EqualTo(old));
        Assert.That(scene.MediaFingerprints[video.Uri.AbsoluteUri].Sha256, Is.Not.EqualTo(old.Sha256));
    }

    [AvaloniaTest]
    public async Task Saving_does_not_wait_for_hashing_or_persist_unsaved_edits_when_hashing_finishes()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        await editor.WaitForMediaFingerprintsAsync();
        string directory = NewDirectory();
        string path = Path.Combine(directory, "image.png");
        File.WriteAllBytes(path, s_png);
        using (editor.HistoryManager.SuppressRecording())
            AddImage(editor.Scene, path);
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        editor.CaptureMediaFingerprints = async (scene, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            await new MissingMediaService(TestShell.FontManager, TestShell.Decoders).UpdateFingerprintsAsync(
                scene,
                token
            );
        };
        try
        {
            // Saving must not depend on a pending media read.
            Assert.That(await editor.SaveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)), Is.True);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using (editor.HistoryManager.SuppressRecording())
                editor.Scene.Duration.Value = MediaTime.FromSeconds(17);
            release.SetResult();
            await editor.WaitForMediaFingerprintsAsync();
            var reopened = CoreSerializer.RestoreFromUri<Scene>(editor.Scene.Uri!);
            Assert.That(reopened.Duration.Value, Is.Not.EqualTo(MediaTime.FromSeconds(17)));
            // The scene file that the save wrote has no fingerprints and references no fingerprint file, so the
            // hash waits in the scene for the next save.
            Assert.That(reopened.MediaFingerprints, Is.Empty);
            Assert.That(editor.Scene.MediaFingerprints.ContainsKey(new Uri(path).AbsoluteUri), Is.True);
            Assert.That(await editor.SaveAsync(), Is.True);
            await editor.WaitForMediaFingerprintsAsync();
            Assert.That(
                CoreSerializer
                    .RestoreFromUri<Scene>(editor.Scene.Uri!)
                    .MediaFingerprints.ContainsKey(new Uri(path).AbsoluteUri),
                Is.True
            );
        }
        finally
        {
            release.TrySetResult();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Unsaved_removal_or_relink_keeps_the_saved_reference_fingerprint(bool relink)
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        await editor.WaitForMediaFingerprintsAsync();
        string path = Path.Combine(NewDirectory(), "original.png");
        File.WriteAllBytes(path, s_png);
        Element element;
        using (editor.HistoryManager.SuppressRecording())
            element = AddImage(editor.Scene, path);
        await new MissingMediaService(TestShell.FontManager, TestShell.Decoders).UpdateFingerprintsAsync(editor.Scene);
        var fingerprint = editor.Scene.MediaFingerprints[new Uri(path).AbsoluteUri];
        await editor.SaveAsync();
        await editor.WaitForMediaFingerprintsAsync();
        byte[] savedBytes = File.ReadAllBytes(editor.Scene.Uri!.LocalPath);
        try
        {
            using (editor.HistoryManager.SuppressRecording())
            {
                if (relink)
                {
                    string replacement = Path.Combine(NewDirectory(), "replacement.png");
                    File.WriteAllBytes(replacement, [.. s_png, 1]);
                    ResourceRelocationService.RelinkFileSource(
                        ((SourceImage)element.Objects.Single()).Source.Value!,
                        new Uri(replacement)
                    );
                }
                else
                    editor.Scene.Children.Remove(element);
            }
            editor.ScheduleMediaFingerprints();
            await editor.WaitForMediaFingerprintsAsync();
            var saved = CoreSerializer.RestoreFromUri<Scene>(editor.Scene.Uri);
            Assert.That(editor.Scene.MediaFingerprints.ContainsKey(new Uri(path).AbsoluteUri), Is.False);
            Assert.That(saved.MediaFingerprints[new Uri(path).AbsoluteUri], Is.EqualTo(fingerprint));
            Assert.That(File.ReadAllBytes(editor.Scene.Uri.LocalPath), Is.EqualTo(savedBytes));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Auto_saved_media_keeps_its_delayed_fingerprint_without_an_explicit_save()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        await editor.WaitForMediaFingerprintsAsync();
        bool oldAutoSave = EditViewModel.IsAutoSaveSuppressedForTesting;
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        editor.CaptureMediaFingerprints = async (scene, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            await new MissingMediaService(TestShell.FontManager, TestShell.Decoders).UpdateFingerprintsAsync(
                scene,
                token
            );
        };
        try
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = false;
            string directory = NewDirectory();
            string path = Path.Combine(directory, "original.png");
            File.WriteAllBytes(path, s_png);
            AddImage(editor.Scene, path);
            editor.HistoryManager.Commit("Add media");
            HeadlessTestHelpers.Settle();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await TestShell.WaitForProjectWritesAsync();
            Assert.That(CoreSerializer.RestoreFromUri<Scene>(editor.Scene.Uri!).Children, Has.Count.EqualTo(1));
            release.SetResult();
            await editor.WaitForMediaFingerprintsAsync();
            // The auto-save wrote the scene file before the hash, so it references no fingerprint file, and the hash
            // waits in the scene. The next auto-save of the scene writes the reference, and the update after it the file.
            Assert.That(CoreSerializer.RestoreFromUri<Scene>(editor.Scene.Uri!).MediaFingerprints, Is.Empty);
            editor.Scene.Duration.Value += MediaTime.FromSeconds(1);
            editor.HistoryManager.Commit("Edit the scene");
            HeadlessTestHelpers.Settle();
            await TestShell.WaitForProjectWritesAsync();
            await editor.WaitForMediaFingerprintsAsync();
            string renamed = Path.Combine(directory, "renamed.png");
            File.Move(path, renamed);
            var saved = CoreSerializer.RestoreFromUri<Scene>(editor.Scene.Uri!);
            var service = new MissingMediaService(TestShell.FontManager, TestShell.Decoders);
            var missing = service.FindMissing(saved).Single();
            Assert.That(missing.Fingerprint, Is.Not.Null);
            Assert.That((await service.FindMatchesAsync([missing], directory))[missing].Single(), Is.EqualTo(renamed));
        }
        finally
        {
            release.TrySetResult();
            await TestReset.ResetShellAsync();
            EditViewModel.IsAutoSaveSuppressedForTesting = oldAutoSave;
        }
    }

    [AvaloniaTest]
    public async Task Applying_repairs_notifies_the_active_version_control_session()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory();
        string path = Path.Combine(directory, "replacement.png");
        File.WriteAllBytes(path, s_png);
        using (editor.HistoryManager.SuppressRecording())
            AddImage(editor.Scene, Path.Combine(directory, "missing.png"));
        var old = editor.EditorService.ProjectVersionControlCoordinator;
        var coordinator = new Moq.Mock<Beutl.Editor.VersionControl.IProjectVersionControlCoordinator>();
        var session = coordinator.As<Beutl.Editor.VersionControl.IProjectVersionControlSession>();
        session
            .Setup(value =>
                value.NotifySavedAsync(
                    Moq.It.IsAny<Beutl.Editor.VersionControl.IProjectFileWriteLease>(),
                    Moq.It.IsAny<CancellationToken>()
                )
            )
            .Returns(Task.CompletedTask);
        editor.EditorService.ActiveWorkspace.Value.VersionControl = coordinator.Object;
        try
        {
            using var vm = new MissingMediaViewModel(editor);
            await vm.SetReplacementAsync(vm.Rows.Single(), path);
            await vm.WaitForCandidatesAsync();
            Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
            await editor.WaitForMediaFingerprintsAsync();
            // The repair's save. The replacement is hashed after it, and its fingerprint waits for the next save.
            session.Verify(
                value =>
                    value.NotifySavedAsync(
                        Moq.It.Is<Beutl.Editor.VersionControl.IProjectFileWriteLease>(lease => lease != null),
                        Moq.It.IsAny<CancellationToken>()
                    ),
                Moq.Times.Once()
            );
        }
        finally
        {
            editor.EditorService.ActiveWorkspace.Value.VersionControl = old;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Model_matching_and_replacement_include_external_buffer_contents(bool chooseDifferentBundle)
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        await editor.WaitForMediaFingerprintsAsync();
        string directory = NewDirectory();
        string WriteModel(string name, float width)
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, name)).FullName;
            float[] vertices = [0, 0, 0, width, 0, 0, 0, 1, 0];
            File.WriteAllBytes(
                Path.Combine(folder, "buffer.bin"),
                vertices.SelectMany(BitConverter.GetBytes).ToArray()
            );
            string path = Path.Combine(folder, "model.gltf");
            File.WriteAllText(
                path,
                """
                {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],"nodes":[{"mesh":0}],
                "meshes":[{"primitives":[{"attributes":{"POSITION":0},"mode":4}]}],
                "buffers":[{"uri":"buffer.bin","byteLength":36}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":36,"target":34962}],
                "accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3","min":[0,0,0],"max":[3,1,0]}]}
                """
            );
            return path;
        }
        string original = WriteModel("original", 1);
        string identical = WriteModel("search/identical", 1);
        string different = WriteModel("search/different", 3);
        var source = new ModelSource();
        source.ReadFrom(new Uri(original));
        var model = new Model3D { Source = { Value = source } };
        var child = (MeshObject3D)model.Children.Single();
        child.Name.Value = "Edited child";
        var verticesBefore = ((ModelMesh)child.Mesh.Value!).Vertices.Value;
        using (editor.HistoryManager.SuppressRecording())
        {
            var element = AddImage(editor.Scene, Path.Combine(directory, "unused.png"));
            element.Objects.Clear();
            element.Objects.Add(model);
        }
        var service = new MissingMediaService(TestShell.FontManager, TestShell.Decoders);
        await service.UpdateFingerprintsAsync(editor.Scene);
        await editor.SaveAsync();
        await editor.WaitForMediaFingerprintsAsync();
        var saved = CoreSerializer.RestoreFromUri<Scene>(editor.Scene.Uri!);
        Assert.That(
            saved.MediaFingerprints[new Uri(original).AbsoluteUri].Dependencies!.Keys,
            Does.Contain("buffer.bin")
        );
        File.Delete(original);
        var missing = service.FindMissing(editor.Scene).Single();
        Assert.That(await service.FindMatchesAsync([missing], Path.GetDirectoryName(different)!), Is.Empty);
        try
        {
            using var vm = new MissingMediaViewModel(editor);
            if (chooseDifferentBundle)
                await vm.SetReplacementAsync(vm.Rows.Single(), different);
            else
                await vm.SetReplacementAsync(vm.Rows.Single(), identical);
            Assert.That(
                vm.Rows.Single().ReplacementPath.Value,
                Is.EqualTo(chooseDifferentBundle ? different : identical)
            );
            Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
            Assert.That(model.Children.Single(), Is.SameAs(child));
            Assert.That(child.Name.Value, Is.EqualTo("Edited child"));
            var current = ((ModelMesh)child.Mesh.Value!).Vertices.Value;
            if (chooseDifferentBundle)
                Assert.That(current, Is.Not.EqualTo(verticesBefore));
            else
                Assert.That(current, Is.EqualTo(verticesBefore));
            await editor.WaitForMediaFingerprintsAsync();
            string selected = source.Uri.LocalPath;
            string oldHash = editor.Scene.MediaFingerprints[source.Uri.AbsoluteUri].Dependencies!["buffer.bin"].Sha256;
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(selected)!, "buffer.bin"), new byte[36]);
            await service.UpdateFingerprintsAsync(editor.Scene);
            Assert.That(
                editor.Scene.MediaFingerprints[source.Uri.AbsoluteUri].Dependencies!["buffer.bin"].Sha256,
                Is.Not.EqualTo(oldHash)
            );
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Explicit_relink_refreshes_files_restored_before_the_scan()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string path = Path.Combine(NewDirectory(), "restored.png");
        using (editor.HistoryManager.SuppressRecording())
            AddImage(editor.Scene, path);
        var compositor = editor.Renderer.Value.Compositor;
        bool IsOffline() =>
            ((SourceImage.Resource)compositor.EvaluateGraphics(MediaTime.Zero).Objects.Single()).Source!.IsOffline;
        Assert.That(await RenderThread.Dispatcher.InvokeAsync(IsOffline), Is.True);
        File.WriteAllBytes(path, s_png);
        var owner = new Window();
        owner.Show();
        try
        {
            await editor.OpenMissingMediaAsync(refresh: true);
            Assert.That(await RenderThread.Dispatcher.InvokeAsync(IsOffline), Is.False);
        }
        finally
        {
            owner.Close();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Replacement_model_updates_geometry_while_preserving_materials_and_child_ids()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        await editor.WaitForMediaFingerprintsAsync();
        string directory = NewDirectory();
        string original = Path.Combine(directory, "old.obj");
        string replacement = Path.Combine(directory, "new.obj");
        File.WriteAllText(original, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
        File.WriteAllText(replacement, "v 0 0 0\nv 3 0 0\nv 0 2 0\nf 1 2 3\n");
        var source = new ModelSource();
        source.ReadFrom(new Uri(original));
        var model = new Model3D { Source = { Value = source } };
        var child = (MeshObject3D)model.Children.Single();
        child.Name.Value = "User mesh";
        var material = child.Material.Value;
        var mesh = (ModelMesh)child.Mesh.Value!;
        var oldVertices = mesh.Vertices.Value;
        var extra = new MeshObject3D
        {
            Name = { Value = "Added mesh" },
            Mesh =
            {
                Value = new ModelMesh { Vertices = { Value = oldVertices }, Indices = { Value = mesh.Indices.Value } },
            },
        };
        model.Children.Add(extra);
        string extraJson = CoreSerializer.SerializeToJsonObject(extra).ToJsonString();
        using (editor.HistoryManager.SuppressRecording())
        {
            var element = AddImage(editor.Scene, Path.Combine(directory, "unused.png"));
            element.Objects.Clear();
            element.Objects.Add(model);
        }
        await new MissingMediaService(TestShell.FontManager, TestShell.Decoders).UpdateFingerprintsAsync(editor.Scene);
        File.Delete(original);
        try
        {
            using var vm = new MissingMediaViewModel(editor);
            await vm.SetReplacementAsync(vm.Rows.Single(), replacement);
            await vm.WaitForCandidatesAsync();
            Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
            Assert.That(model.Children, Is.EqualTo(new[] { child, extra }));
            Assert.That(child.Name.Value, Is.EqualTo("User mesh"));
            Assert.That(child.Material.Value, Is.SameAs(material));
            Assert.That(((ModelMesh)child.Mesh.Value!).Vertices.Value, Is.Not.EqualTo(oldVertices));
            Assert.That(CoreSerializer.SerializeToJsonObject(extra).ToJsonString(), Is.EqualTo(extraJson));
            var persisted = (Model3D)
                CoreSerializer.RestoreFromUri<Scene>(editor.Scene.Uri!).Children.Single().Objects.Single();
            Assert.That(
                CoreSerializer.SerializeToJsonObject(persisted.Children[1]).ToJsonString(),
                Is.EqualTo(extraJson)
            );
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task An_unreadable_restored_model_does_not_block_the_remaining_repair_tool()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        await editor.WaitForMediaFingerprintsAsync();
        string directory = NewDirectory();
        string path = Path.Combine(directory, "unreadable.obj");
        var source = new ModelSource();
        Assert.Throws<FileNotFoundException>(() => source.ReadFrom(new Uri(path)));
        var model = new Model3D { Source = { Value = source } };
        using (editor.HistoryManager.SuppressRecording())
        {
            var element = AddImage(editor.Scene, Path.Combine(directory, "unused.png"));
            element.Objects.Clear();
            element.Objects.Add(model);
            AddImage(editor.Scene, Path.Combine(directory, "missing-image.png"));
        }
        File.WriteAllText(path, "This is not a model.");
        var owner = new Window();
        owner.Show();
        try
        {
            await editor.OpenMissingMediaAsync(refresh: true);
            var vm = editor.FindToolTab<MissingMediaViewModel>()!;
            Assert.That(
                vm.Rows.Select(row => row.Name),
                Is.EquivalentTo(new[] { "missing-image.png", "unreadable.obj" })
            );
            Assert.That(source.MeshCount, Is.Zero);
            Assert.That(owner.OwnedWindows, Is.Empty);
            editor.CloseToolTab(vm);
        }
        finally
        {
            foreach (Window dialog in owner.OwnedWindows.ToArray())
                dialog.Close();
            owner.Close();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Explicit_relink_reloads_a_model_restored_at_its_original_path_and_keeps_saved_children()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        await editor.WaitForMediaFingerprintsAsync();
        string directory = NewDirectory();
        string path = Path.Combine(directory, "triangle.obj");
        File.WriteAllText(Path.Combine(directory, "surface.mtl"), "newmtl surface\nKd 0.2 0.4 0.6\n");
        File.WriteAllText(path, "mtllib surface.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nusemtl surface\nf 1 2 3\n");
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        model.Children[0].Name.Value = "Saved edit";
        using (editor.HistoryManager.SuppressRecording())
        {
            var element = AddImage(editor.Scene, Path.Combine(directory, "unused.png"));
            element.Objects.Clear();
            element.Objects.Add(model);
        }
        await editor.SaveAsync();
        await editor.WaitForMediaFingerprintsAsync();
        string projectPath = editor.Scene.FindHierarchicalParent<Project>()!.Uri!.LocalPath;
        string backup = Path.Combine(directory, "backup.obj");
        File.Move(path, backup);
        editor = await TestShell.ReopenAsync(projectPath);
        Project project = TestShell.Project.CurrentProject.Value!;
        model = (Model3D)editor.Scene.Children.Single().Objects.Single();
        source = model.Source.Value!;
        Assert.That(source.MeshCount, Is.Zero);
        string savedChild = CoreSerializer.SerializeToJsonObject(model.Children.Single()).ToJsonString();
        File.Move(backup, path);
        var owner = new Window();
        owner.Show();
        try
        {
            await editor.OpenMissingMediaAsync(refresh: true);
            Assert.That(source.MeshCount, Is.EqualTo(1));
            Assert.That(
                CoreSerializer.SerializeToJsonObject(model.Children.Single()).ToJsonString(),
                Is.EqualTo(savedChild)
            );
            using (editor.HistoryManager.SuppressRecording())
            {
                var result = await new ResourceRelocationService().RelocateFileSourcesAsync(
                    [(model.Id.Value, nameof(Model3D.Source), source.Uri)],
                    project,
                    NewDirectory()
                );
                Assert.That(result.FailedResources, Is.Empty);
            }
            Assert.That(
                File.Exists(Path.Combine(Path.GetDirectoryName(source.Uri.LocalPath)!, "surface.mtl")),
                Is.True
            );
        }
        finally
        {
            owner.Close();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Repairing_a_moved_model_preserves_reordered_and_added_saved_children(bool withFingerprint)
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        await editor.WaitForMediaFingerprintsAsync();
        string directory = NewDirectory();
        string original = Path.Combine(directory, "shapes.obj");
        File.WriteAllText(
            original,
            "o First\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\no Second\nv 3 0 0\nv 5 0 0\nv 3 2 0\nf 4 5 6\n"
        );
        var source = new ModelSource();
        source.ReadFrom(new Uri(original));
        var model = new Model3D { Source = { Value = source } };
        Assert.That(model.Children, Has.Count.EqualTo(2));
        var first = model.Children[0];
        model.Children.RemoveAt(0);
        model.Children.Add(first);
        var mesh = (ModelMesh)((MeshObject3D)first).Mesh.Value!;
        model.Children.Add(
            new MeshObject3D
            {
                Name = { Value = "Added mesh" },
                Mesh =
                {
                    Value = new ModelMesh
                    {
                        Vertices = { Value = mesh.Vertices.Value },
                        Indices = { Value = mesh.Indices.Value },
                    },
                },
            }
        );
        first.Name.Value = "Edited first";
        first.Position.Value = new System.Numerics.Vector3(7, 8, 9);
        using (editor.HistoryManager.SuppressRecording())
        {
            var element = AddImage(editor.Scene, Path.Combine(directory, "unused.png"));
            element.Objects.Clear();
            element.Objects.Add(model);
        }
        if (withFingerprint)
            await new MissingMediaService(TestShell.FontManager, TestShell.Decoders).UpdateFingerprintsAsync(
                editor.Scene
            );
        string moved = Path.Combine(NewDirectory(), "shapes.obj");
        File.Move(original, moved);
        await editor.SaveAsync();
        await editor.WaitForMediaFingerprintsAsync();
        string projectPath = editor.Scene.FindHierarchicalParent<Project>()!.Uri!.LocalPath;
        editor = await TestShell.ReopenAsync(projectPath);
        var restored = (Model3D)editor.Scene.Children.Single().Objects.Single();
        var children = restored.Children.ToArray();
        var savedChildren = children
            .Select(child => CoreSerializer.SerializeToJsonObject(child).ToJsonString())
            .ToArray();
        try
        {
            using var vm = new MissingMediaViewModel(editor);
            await vm.SetReplacementAsync(vm.Rows.Single(), moved);
            await vm.WaitForCandidatesAsync();
            Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
            Assert.That(restored.Children, Is.EqualTo(children));
            Assert.That(
                restored.Children.Select(child => CoreSerializer.SerializeToJsonObject(child).ToJsonString()),
                Is.EqualTo(savedChildren)
            );
            var persisted = (Model3D)
                CoreSerializer.RestoreFromUri<Scene>(editor.Scene.Uri!).Children.Single().Objects.Single();
            Assert.That(
                persisted.Children.Select(child => CoreSerializer.SerializeToJsonObject(child).ToJsonString()),
                Is.EqualTo(savedChildren)
            );
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase("zh-CN")]
    [TestCase("ko-KR")]
    [TestCase("es")]
    public void Dialog_strings_have_translations_for_every_supported_culture(string culture)
    {
        var manager = new System.Resources.ResourceManager(
            "Beutl.Language.MissingMediaStrings",
            typeof(Beutl.Language.MissingMediaStrings).Assembly
        );
        var resources = manager.GetResourceSet(System.Globalization.CultureInfo.GetCultureInfo(culture), true, false);
        Assert.That(resources, Is.Not.Null);
        Assert.That(
            resources!.GetString("Title"),
            Is.Not.EqualTo(manager.GetString("Title", System.Globalization.CultureInfo.InvariantCulture))
        );
        Assert.That(resources.GetString("Unrecognized"), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task A_font_collection_matches_and_loads_a_family_at_a_nonzero_index()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        byte[] FontBytes(string name)
        {
            using var input = typeof(MissingMediaTests).Assembly.GetManifestResourceStream(name)!;
            using var output = new MemoryStream();
            input.CopyTo(output);
            return output.ToArray();
        }
        byte[][] faces = [FontBytes("ProjectFontSecondFixture.ttf"), FontBytes("ProjectFontFixture.ttf")];
        int[] offsets = [20, (20 + faces[0].Length + 3) & ~3];
        byte[] collection = new byte[offsets[1] + faces[1].Length];
        "ttcf"u8.CopyTo(collection);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(collection.AsSpan(4), 0x10000);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(collection.AsSpan(8), 2);
        for (int index = 0; index < 2; index++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(
                collection.AsSpan(12 + index * 4),
                (uint)offsets[index]
            );
            byte[] face = faces[index];
            int tables = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(face.AsSpan(4));
            for (int table = 0; table < tables; table++)
            {
                Span<byte> entry = face.AsSpan(12 + table * 16, 16);
                uint offset = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(entry[8..]);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(entry[8..], offset + (uint)offsets[index]);
            }
            face.CopyTo(collection, offsets[index]);
        }
        string path = Path.Combine(NewDirectory(), "families.ttc");
        File.WriteAllBytes(path, collection);
        Beutl.Media.FontFamily firstFamily;
        SkiaSharp.SKTypeface[] opened = [.. FontManager.OpenFontFaces(path)];
        using (var first = opened.ElementAtOrDefault(0))
        using (var second = opened.ElementAtOrDefault(1))
        {
            Assert.That(first, Is.Not.Null);
            Assert.That(second, Is.Not.Null);
            Assert.That(first!.FamilyName, Is.Not.EqualTo(second!.FamilyName));
            firstFamily = new Beutl.Media.FontFamily(first.FamilyName);
        }
        var family = new Beutl.Media.FontFamily("Beutl Test Variable");
        using (editor.HistoryManager.SuppressRecording())
        {
            var element = AddImage(editor.Scene, Path.Combine(NewDirectory(), "missing.png"));
            element.Objects.Clear();
            element.Objects.Add(new Beutl.Graphics.Shapes.TextBlock { FontFamily = { Value = family } });
        }
        try
        {
            using var vm = new MissingMediaViewModel(editor);
            await vm.SetReplacementAsync(vm.Rows.Single(), path);
            await vm.WaitForCandidatesAsync();
            Assert.That(vm.Rows.Single().ReplacementPath.Value, Is.EqualTo(path));
            Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
            Assert.That(((FontManager)editor.GetService(typeof(FontManager))!).IsRegistered(family), Is.True);
            Assert.That(((FontManager)editor.GetService(typeof(FontManager))!).IsRegistered(firstFamily), Is.True);
            var firstFaces = ((FontManager)editor.GetService(typeof(FontManager))!).GetTypefaces(firstFamily);
            var secondFaces = ((FontManager)editor.GetService(typeof(FontManager))!).GetTypefaces(family);
            string project = editor.Scene.FindHierarchicalParent<Project>()!.Uri!.LocalPath;
            await TestReset.ResetShellAsync();
            await TestShell.Project.OpenProject(project);
            Assert.That(TestShell.Project.ProjectFonts!.IsRegistered(family), Is.True);
            Assert.That(TestShell.Project.ProjectFonts!.GetTypefaces(firstFamily), Is.EquivalentTo(firstFaces));
            Assert.That(TestShell.Project.ProjectFonts!.GetTypefaces(family), Is.EquivalentTo(secondFaces));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Selecting_a_replacement_discovers_candidates_without_changing_other_media_until_accepted()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory();
        string priorDirectory = NewDirectory();
        string[] names = ["seed.png", "sibling.png", "ignored.png", "invalid.png", "ambiguous.png", "chosen.png"];
        using (editor.HistoryManager.SuppressRecording())
            foreach (string name in names)
                AddImage(editor.Scene, Path.Combine(directory, "old", name));
        foreach (string name in new[] { "seed.png", "sibling.png", "ignored.png" })
            File.WriteAllBytes(Path.Combine(directory, name), s_png);
        File.WriteAllText(Path.Combine(directory, "invalid.png"), "unreadable");
        foreach (string subdirectory in new[] { "first", "second" })
        {
            Directory.CreateDirectory(Path.Combine(directory, subdirectory));
            File.WriteAllBytes(Path.Combine(directory, subdirectory, "ambiguous.png"), s_png);
        }
        string chosenPath = Path.Combine(priorDirectory, "chosen.png");
        File.WriteAllBytes(chosenPath, s_png);
        try
        {
            using var vm = new MissingMediaViewModel(editor);
            var chosen = vm.Rows.Single(row => row.Name == "chosen.png");
            await vm.SetReplacementAsync(chosen, chosenPath);
            await vm.WaitForCandidatesAsync();
            vm.Rows.Single(row => row.Name == "ignored.png").IsOffline.Value = true;
            var seed = vm.Rows.Single(row => row.Name == "seed.png");
            var sibling = vm.Rows.Single(row => row.Name == "sibling.png");
            await vm.SetReplacementAsync(seed, Path.Combine(directory, "seed.png"));
            await vm.WaitForCandidatesAsync();
            Assert.That(sibling.CandidatePath.Value, Is.EqualTo(Path.Combine(directory, "sibling.png")));
            Assert.That(sibling.ReplacementPath.Value, Is.Null);
            Assert.That(sibling.HasCandidate.Value, Is.True);
            Assert.That(chosen.ReplacementPath.Value, Is.EqualTo(chosenPath));
            Assert.That(
                vm.Rows.Where(row => row.Name is "ignored.png" or "invalid.png" or "ambiguous.png")
                    .Select(row => row.CandidatePath.Value),
                Is.All.Null
            );
            Assert.That(
                editor.Scene.Children.Select(element =>
                    ((SourceImage)element.Objects.Single()).Source.Value!.Uri.LocalPath
                ),
                Is.All.Contains(Path.Combine(directory, "old"))
            );
            Assert.That(TestShell.Configuration.EditorConfig.LastMediaDirectory.Value, Is.EqualTo(directory));
            Assert.That(vm.CanUseCandidates.Value, Is.True);
            vm.UseCandidate(sibling);
            Assert.That(sibling.CandidatePath.Value, Is.Null);
            Assert.That(sibling.ReplacementPath.Value, Is.EqualTo(Path.Combine(directory, "sibling.png")));
            Assert.That(vm.CanUseCandidates.Value, Is.False);
            Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
            Assert.That(
                vm.Rows.Select(row => row.Name),
                Is.EquivalentTo(new[] { "ignored.png", "invalid.png", "ambiguous.png" })
            );
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Candidates_are_revalidated_before_any_media_is_relinked()
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory();
        using (editor.HistoryManager.SuppressRecording())
        {
            AddImage(editor.Scene, Path.Combine(directory, "old", "seed.png"));
            AddImage(editor.Scene, Path.Combine(directory, "old", "other.png"));
        }
        File.WriteAllBytes(Path.Combine(directory, "seed.png"), s_png);
        string candidate = Path.Combine(directory, "other.png");
        File.WriteAllBytes(candidate, s_png);
        try
        {
            using var vm = new MissingMediaViewModel(editor);
            await vm.SetReplacementAsync(
                vm.Rows.Single(row => row.Name == "seed.png"),
                Path.Combine(directory, "seed.png")
            );
            await vm.WaitForCandidatesAsync();
            File.WriteAllText(candidate, "no longer readable");
            vm.UseAllCandidates();
            Assert.That(await vm.ApplyAsync(), Is.False);
            Assert.That(
                editor.Scene.Children.Select(element =>
                    ((SourceImage)element.Objects.Single()).Source.Value!.Uri.LocalPath
                ),
                Is.All.Contains(Path.Combine(directory, "old"))
            );
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(false, "en")]
    [TestCase(true, "ja")]
    public async Task Candidate_rows_can_be_reviewed_and_accepted_from_the_tool(bool dark, string culture)
    {
        await TestReset.ResetShellAsync();
        var editor = await CreateEditorAsync();
        string directory = NewDirectory();
        using (editor.HistoryManager.SuppressRecording())
        {
            AddImage(editor.Scene, Path.Combine(directory, "old", "first.png"));
            AddImage(editor.Scene, Path.Combine(directory, "old", "second.png"));
        }
        foreach (string name in new[] { "first.png", "second.png" })
            File.WriteAllBytes(Path.Combine(directory, name), s_png);
        var previousCulture = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo(culture);
        using var vm = new MissingMediaViewModel(editor);
        var view = new MissingMediaView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 320,
            Height = 620,
            RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light,
        };
        try
        {
            window.Show();
            await vm.SetReplacementAsync(
                vm.Rows.Single(row => row.Name == "first.png"),
                Path.Combine(directory, "first.png")
            );
            await vm.WaitForCandidatesAsync();
            HeadlessTestHelpers.Render(3);
            var candidate = vm.Rows.Single(row => row.Name == "second.png");
            Assert.That(candidate.ReplacementPath.Value, Is.Null);
            Assert.That(
                view.GetVisualDescendants()
                    .OfType<Border>()
                    .Count(border => border.Name == "CandidatePanel" && border.IsVisible),
                Is.EqualTo(1)
            );
            Assert.That(
                view.GetVisualDescendants()
                    .OfType<Avalonia.Controls.TextBlock>()
                    .Single(text => text.Name == "CandidatePathText" && text.IsEffectivelyVisible)
                    .Text,
                Is.EqualTo("second.png")
            );
            var acceptAll = view.FindControl<Button>("UseAllCandidatesButton")!;
            Assert.That(acceptAll.IsVisible, Is.True);
            acceptAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render(3);
            Assert.That(candidate.HasCandidate.Value, Is.False);
            Assert.That(candidate.ReplacementPath.Value, Is.EqualTo(Path.Combine(directory, "second.png")));
            Assert.That(await vm.ApplyAsync(), Is.True, vm.Error.Value);
            Assert.That(vm.Rows, Is.Empty);
        }
        finally
        {
            window.Close();
            System.Globalization.CultureInfo.CurrentUICulture = previousCulture;
            await TestReset.ResetShellAsync();
        }
    }

    private static async Task<EditViewModel> CreateEditorAsync() =>
        (await TestShell.OpenNewSceneAsync("relink", reset: false)).Editor;

    // The bytes of a font fixture, with its family name "Roboto" renamed to "Relink" in both of its encodings.
    private static byte[] RelinkFont(string resourceName)
    {
        using var input = typeof(MissingMediaTests).Assembly.GetManifestResourceStream(resourceName)!;
        using var output = new MemoryStream();
        input.CopyTo(output);
        byte[] bytes = output.ToArray();
        foreach (var encoding in new[] { System.Text.Encoding.ASCII, System.Text.Encoding.BigEndianUnicode })
        {
            byte[] old = encoding.GetBytes("Roboto");
            byte[] renamed = encoding.GetBytes("Relink");
            for (int i = 0; i <= bytes.Length - old.Length; i++)
                if (bytes.AsSpan(i, old.Length).SequenceEqual(old))
                    renamed.CopyTo(bytes, i);
        }
        return bytes;
    }
}
