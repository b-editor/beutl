using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Observers;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Models;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;

namespace Beutl.HeadlessUITests;

public class ModelSourceEditorTests
{
    [AvaloniaTest]
    public async Task Initial_source_selection_can_be_undone_and_redone()
    {
        string directory = Directory.CreateTempSubdirectory("model-editor-history-").FullName;
        try
        {
            string path = Path.Combine(directory, "triangle.obj");
            File.WriteAllText(path, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            var model = new Model3D();
            var sequence = new OperationSequenceGenerator();
            using var history = new HistoryManager(sequence);
            using var observer = new CoreObjectOperationObserver(null, model, sequence);
            using var subscription = history.Subscribe(observer);
            using var vm = new ModelSourceEditorViewModel(new EnginePropertyAdapter<ModelSource?>(model.Source, model));
            vm.Accept(ServiceVisitor.For(history));
            var view = new ModelSourceEditor { DataContext = vm };
            var editor = view.FindControl<StorageFileEditor>("FileEditor")!;
            editor.Value = new FileInfo(path);

            editor.RaiseEvent(
                new PropertyEditorValueChangedEventArgs<FileInfo?>(
                    editor.Value,
                    null,
                    PropertyEditor.ValueConfirmedEvent
                )
            );
            await view.LoadingTask;
            var child = model.Children.Single();
            Assert.That(history.UndoCount, Is.EqualTo(1));
            Assert.That(history.Undo(), Is.True);
            Assert.That(model.Source.Value, Is.Null);
            Assert.That(model.Children, Is.Empty);
            Assert.That(history.Redo(), Is.True);
            Assert.That(model.Children.Single(), Is.SameAs(child));
            Assert.That(model.Source.Value!.Uri.LocalPath, Is.EqualTo(path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task Initial_nested_source_selection_can_be_undone_and_redone_with_same_objects_and_ids()
    {
        string directory = Directory.CreateTempSubdirectory("model-editor-nested-").FullName;
        try
        {
            float[] vertices = [0, 0, 0, 1, 0, 0, 0, 1, 0];
            File.WriteAllBytes(
                Path.Combine(directory, "buffer.bin"),
                vertices.SelectMany(BitConverter.GetBytes).ToArray()
            );
            string path = Path.Combine(directory, "nested.gltf");
            File.WriteAllText(
                path,
                """
                {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],"nodes":[{"name":"Parent","translation":[1,0,0],"children":[1]},{"name":"Child","mesh":0,"translation":[0,2,0]}],"meshes":[{"name":"Part","primitives":[{"attributes":{"POSITION":0},"mode":4}]}],"buffers":[{"uri":"buffer.bin","byteLength":36}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":36,"target":34962}],"accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3","min":[0,0,0],"max":[1,1,0]}]}
                """
            );
            var model = new Model3D();
            var sequence = new OperationSequenceGenerator();
            using var history = new HistoryManager(sequence);
            using var observer = new CoreObjectOperationObserver(null, model, sequence);
            using var subscription = history.Subscribe(observer);
            using var vm = new ModelSourceEditorViewModel(new EnginePropertyAdapter<ModelSource?>(model.Source, model));
            vm.Accept(ServiceVisitor.For(history));
            var view = new ModelSourceEditor { DataContext = vm };
            var editor = view.FindControl<StorageFileEditor>("FileEditor")!;
            editor.Value = new FileInfo(path);

            editor.RaiseEvent(
                new PropertyEditorValueChangedEventArgs<FileInfo?>(
                    editor.Value,
                    null,
                    PropertyEditor.ValueConfirmedEvent
                )
            );
            await view.LoadingTask;

            var parent = model.Children.Single();
            Assert.That(parent, Is.TypeOf<Group3D>());
            Assert.That(parent.Name.Value, Is.EqualTo("Parent"));
            var child = ((Group3D)parent).Children.Single();
            Assert.That(child, Is.TypeOf<MeshObject3D>());
            Assert.That(child.Name.Value, Is.EqualTo("Child"));
            var groupId = parent.Id.Value;
            var childId = child.Id.Value;
            var meshId = ((ModelMesh)((MeshObject3D)child).Mesh.Value!).Id.Value;
            Assert.That(history.UndoCount, Is.EqualTo(1));

            Assert.That(history.Undo(), Is.True);
            Assert.That(model.Source.Value, Is.Null);
            Assert.That(model.Children, Is.Empty);

            Assert.That(history.Redo(), Is.True);
            var restoredParent = model.Children.Single();
            Assert.Multiple(() =>
            {
                Assert.That(restoredParent, Is.SameAs(parent));
                Assert.That(restoredParent.Id.Value, Is.EqualTo(groupId));
                Assert.That(((Group3D)restoredParent).Children.Single(), Is.SameAs(child));
                Assert.That(child.Id.Value, Is.EqualTo(childId));
                Assert.That(((ModelMesh)((MeshObject3D)child).Mesh.Value!).Id.Value, Is.EqualTo(meshId));
            });
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task Invalid_model_keeps_the_previous_source_and_shows_a_recoverable_error()
    {
        string directory = Directory.CreateTempSubdirectory("model-editor-").FullName;
        var window = new Window
        {
            Width = 340,
            Height = 300,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            string valid = Path.Combine(directory, "triangle.obj");
            string invalid = Path.Combine(directory, "truncated.glb");
            File.WriteAllText(valid, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            File.WriteAllText(invalid, "glTF");
            var original = new ModelSource();
            original.ReadFrom(new Uri(valid));
            var model = new Model3D();
            model.Source.Value = original;
            var originalChild = model.Children.Single();
            using var history = new HistoryManager(new OperationSequenceGenerator());
            using var vm = new ModelSourceEditorViewModel(new EnginePropertyAdapter<ModelSource?>(model.Source, model));
            vm.Accept(ServiceVisitor.For(history));
            var view = new ModelSourceEditor { DataContext = vm, Margin = new Thickness(16) };
            window.Content = view;
            window.Show();
            HeadlessTestHelpers.Render();
            var editor = view.FindControl<StorageFileEditor>("FileEditor")!;
            var message = view.FindControl<TextBlock>("message")!;
            var progress = view.FindControl<ProgressBar>("progress")!;
            using var release = new ManualResetEventSlim();
            Func<Uri, ModelSource> read = view.ReadModel;
            view.ReadModel = uri =>
            {
                release.Wait();
                return read(uri);
            };

            editor.Value = new FileInfo(invalid);
            try
            {
                Assert.DoesNotThrow(() =>
                    editor.RaiseEvent(
                        new PropertyEditorValueChangedEventArgs<FileInfo?>(
                            editor.Value,
                            new FileInfo(valid),
                            PropertyEditor.ValueConfirmedEvent
                        )
                    )
                );
                Assert.That(progress.IsVisible, Is.True);
            }
            finally
            {
                release.Set();
            }
            await view.LoadingTask;
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(model.Source.Value, Is.SameAs(original));
                Assert.That(model.Children.Single(), Is.SameAs(originalChild));
                Assert.That(editor.Value!.FullName, Is.EqualTo(valid));
                Assert.That(message.IsEffectivelyVisible, Is.True);
                Assert.That(progress.IsVisible, Is.False);
                Assert.That(message.Text, Is.Not.Empty);
                Assert.That(message.Bounds.Right, Is.LessThanOrEqualTo(view.Bounds.Width + 1));
            });

            editor.Value = new FileInfo(valid);
            editor.RaiseEvent(
                new PropertyEditorValueChangedEventArgs<FileInfo?>(
                    editor.Value,
                    editor.Value,
                    PropertyEditor.ValueConfirmedEvent
                )
            );
            await view.LoadingTask;
            Assert.That(model.Source.Value!.MeshCount, Is.EqualTo(1));
            Assert.That(message.IsVisible, Is.False, message.Text);
        }
        finally
        {
            window.Close();
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task Superseded_selection_is_discarded_even_if_it_finishes_later()
    {
        string directory = Directory.CreateTempSubdirectory("model-editor-race-").FullName;
        try
        {
            string valid = Path.Combine(directory, "triangle.obj");
            string invalid = Path.Combine(directory, "truncated.glb");
            File.WriteAllText(valid, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            File.WriteAllText(invalid, "glTF");
            var (model, vm, view, editor) = CreateEditor();
            using var _ = vm;
            var message = view.FindControl<TextBlock>("message")!;
            using var started = new SemaphoreSlim(0);
            using var releaseInvalid = new ManualResetEventSlim();
            Func<Uri, ModelSource> read = view.ReadModel;
            view.ReadModel = uri =>
            {
                started.Release();
                if (uri.LocalPath == invalid)
                    releaseInvalid.Wait();
                return read(uri);
            };

            Task first,
                second;
            try
            {
                Confirm(editor, invalid);
                first = view.LoadingTask;
                await started.WaitAsync();
                Confirm(editor, valid);
                second = view.LoadingTask;
            }
            finally
            {
                releaseInvalid.Set();
            }
            await Task.WhenAll(first, second);

            Assert.Multiple(() =>
            {
                Assert.That(model.Source.Value!.Uri.LocalPath, Is.EqualTo(valid));
                Assert.That(editor.Value!.FullName, Is.EqualTo(valid));
                Assert.That(message.IsVisible, Is.False, message.Text);
            });
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Clearing_the_file_or_switching_the_target_cancels_a_pending_load(bool switchTarget)
    {
        string directory = Directory.CreateTempSubdirectory("model-editor-cancel-").FullName;
        try
        {
            string valid = Path.Combine(directory, "triangle.obj");
            File.WriteAllText(valid, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            var (model, vm, view, editor) = CreateEditor();
            using var _ = vm;
            var progress = view.FindControl<ProgressBar>("progress")!;
            using var release = new ManualResetEventSlim();
            Func<Uri, ModelSource> read = view.ReadModel;
            view.ReadModel = uri =>
            {
                release.Wait();
                return read(uri);
            };

            var (other, otherVm, _, _) = CreateEditor();
            using var __ = otherVm;
            try
            {
                Confirm(editor, valid);
                Assert.That(progress.IsVisible, Is.True);
                if (switchTarget)
                    view.DataContext = otherVm;
                else
                    editor.Value = null;
                Assert.That(progress.IsVisible, Is.False);
            }
            finally
            {
                release.Set();
            }

            await view.LoadingTask;
            Assert.Multiple(() =>
            {
                Assert.That(model.Source.Value, Is.Null);
                Assert.That(other.Source.Value, Is.Null);
                Assert.That(progress.IsVisible, Is.False);
            });
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task Replacing_the_source_at_the_same_path_cancels_a_pending_load()
    {
        string directory = Directory.CreateTempSubdirectory("model-editor-same-path-").FullName;
        try
        {
            string valid = Path.Combine(directory, "triangle.obj");
            File.WriteAllText(valid, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            var (model, vm, view, editor) = CreateEditor();
            using var _ = vm;
            var progress = view.FindControl<ProgressBar>("progress")!;
            using var release = new ManualResetEventSlim();
            Func<Uri, ModelSource> read = view.ReadModel;
            view.ReadModel = uri =>
            {
                release.Wait();
                return read(uri);
            };

            var replacement = new ModelSource();
            replacement.ReadFrom(new Uri(valid));
            try
            {
                Confirm(editor, valid);
                model.Source.Value = replacement;
                Assert.That(progress.IsVisible, Is.False);
            }
            finally
            {
                release.Set();
            }

            await view.LoadingTask;
            Assert.That(model.Source.Value, Is.SameAs(replacement));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static (
        Model3D Model,
        ModelSourceEditorViewModel Vm,
        ModelSourceEditor View,
        StorageFileEditor Editor
    ) CreateEditor()
    {
        var model = new Model3D();
        var vm = new ModelSourceEditorViewModel(new EnginePropertyAdapter<ModelSource?>(model.Source, model));
        vm.Accept(ServiceVisitor.For(new HistoryManager(new OperationSequenceGenerator())));
        var view = new ModelSourceEditor { DataContext = vm };
        return (model, vm, view, view.FindControl<StorageFileEditor>("FileEditor")!);
    }

    private static void Confirm(StorageFileEditor editor, string path)
    {
        editor.Value = new FileInfo(path);
        editor.RaiseEvent(
            new PropertyEditorValueChangedEventArgs<FileInfo?>(editor.Value, null, PropertyEditor.ValueConfirmedEvent)
        );
    }
}
