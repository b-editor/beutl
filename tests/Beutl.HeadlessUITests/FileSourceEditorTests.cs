using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Api.Services;
using Beutl.Collections;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.IO;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class FileSourceEditorTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("file-source-editor-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void SourcePickerUsesTheRegistryOfItsHost(bool video)
    {
        UserControl control = video ? new VideoSourceEditor() : new SoundSourceEditor();
        var picker = control.FindControl<StorageFileEditor>("FileEditor")!;
        Assert.That(picker.OpenOptions.FileTypeFilter!.Single().Patterns, Is.Empty);

        var window = new Window
        {
            Width = 320,
            Height = 120,
            Content = control,
        };
        var first = new DecoderRegistry(new());
        first.Register(video ? BuiltInDecoders.AnimatedImage : BuiltInDecoders.Wave);
        ControlDecoders.SetDecoders(window, first);
        using var host = new ControlHost(window);
        Assert.That(picker.OpenOptions.FileTypeFilter!.Single().Patterns, Does.Contain(video ? "*.gif" : "*.wav"));

        ControlDecoders.SetDecoders(window, new DecoderRegistry(new()));
        Assert.That(picker.OpenOptions.FileTypeFilter!.Single().Patterns, Is.Empty);
    }

    [AvaloniaTest]
    [TestCase(EditorSurface.Property)]
    [TestCase(EditorSurface.Node)]
    [TestCase(EditorSurface.Settings)]
    [TestCase(EditorSurface.ListItem)]
    public void Custom_media_source_uses_the_file_picker_in_every_context(EditorSurface surface)
    {
        var holder = new FilePropertyHolder();
        var adapter = new EnginePropertyAdapter<TestMediaSource?>(holder.Source, holder);
        var (vm, control) = CreateControl(adapter, surface);
        using var _ = vm;

        Assert.That(vm, Is.TypeOf<FileSourceEditorViewModel<TestMediaSource>>());
        Assert.That(control, Is.TypeOf<StorageFileEditor>());
        var editor = (StorageFileEditor)control;
        Assert.That(editor.OpenOptions.FileTypeFilter!.Single().Name, Is.EqualTo("Photoshop documents"));
        Assert.That(editor.OpenOptions.FileTypeFilter!.Single().Patterns, Is.EqualTo(new[] { "*.psd", "*.psb" }));

        using var history = new HistoryScope(holder);
        vm.Accept(ServiceVisitor.For(history.History));
        Confirm(editor, CreateFile("image.psd"));
        Assert.That(
            history.History.UndoCount,
            Is.EqualTo(1),
            "One confirmation must be handled once, including in lists."
        );
        Assert.That(holder.Source.Value!.Uri.LocalPath, Is.EqualTo(editor.Value!.FullName));
    }

    [AvaloniaTest]
    public void Non_core_object_file_source_is_selectable_without_a_filter()
    {
        var holder = new FilePropertyHolder();
        var (vm, control) = CreateControl(new EnginePropertyAdapter<TestFileSource?>(holder.PlainSource, holder));
        using var _ = vm;
        using var history = new HistoryScope(holder);
        vm.Accept(ServiceVisitor.For(history.History));
        var editor = (StorageFileEditor)control;
        string path = CreateFile("plain.txt");

        Confirm(editor, path);

        Assert.Multiple(() =>
        {
            Assert.That(holder.PlainSource.Value!.Uri.LocalPath, Is.EqualTo(path));
            Assert.That(editor.Value!.FullName, Is.EqualTo(path));
            Assert.That(editor.OpenOptions.FileTypeFilter, Is.Null.Or.Empty);
        });
    }

    [AvaloniaTest]
    [TestCase("image #1.psd")]
    [TestCase("image ?1.psd")]
    [TestCase("image %23.psd")]
    [TestCase("image #?%25 日本語.psd")]
    public void Reserved_characters_in_selected_filenames_remain_part_of_the_local_path(string name)
    {
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            Assert.Ignore("The filename is not supported on this platform.");

        var holder = new FilePropertyHolder();
        var (vm, control) = CreateControl(new EnginePropertyAdapter<TestMediaSource?>(holder.Source, holder));
        using var _ = vm;
        using var history = new HistoryScope(holder);
        vm.Accept(ServiceVisitor.For(history.History));
        var editor = (StorageFileEditor)control;
        string path = CreateFile(name);

        Confirm(editor, path);

        Assert.That(holder.Source.Value, Is.Not.Null);
        Uri uri = holder.Source.Value!.Uri;
        Assert.Multiple(() =>
        {
            Assert.That(uri.IsFile, Is.True);
            Assert.That(uri.LocalPath, Is.EqualTo(path));
            Assert.That(uri.Query, Is.Empty);
            Assert.That(uri.Fragment, Is.Empty);
            Assert.That(editor.Value!.FullName, Is.EqualTo(path));
        });
    }

    [AvaloniaTest]
    public async Task Real_list_items_support_selection_replacement_clearing_and_history()
    {
        var holder = new FilePropertyHolder();
        var neighbor = new TestMediaSource();
        neighbor.ReadFrom(new Uri(CreateFile("neighbor.psd")));
        holder.Sources.Add(null);
        holder.Sources.Add(neighbor);
        using var history = new HistoryScope(holder);
        var adapter = new EnginePropertyAdapter<ICoreList<TestMediaSource?>>(holder.Sources, holder);
        using var list = new ListEditorViewModel<TestMediaSource?>(adapter);
        list.Accept(
            new ServiceVisitor(
                (typeof(HistoryManager), history.History),
                (typeof(IPropertyEditorFactory), new PropertyEditorFactoryAdapter(TestShell.Extensions)),
                (typeof(ExtensionProvider), TestShell.Extensions)
            )
        );
        list.IsExpanded.Value = true;
        var view = new ListEditor { DataContext = list };
        var window = new Window
        {
            Content = view,
            Width = 480,
            Height = 300,
        };
        try
        {
            window.Show();
            await Task.Delay(350);
            HeadlessTestHelpers.Render(3);
            ListItemEditorViewModel<TestMediaSource?> item = list.Items[0];
            Assert.That(item.ItemAccessor, Is.TypeOf<ListItemAccessorImpl<TestMediaSource?>>());
            Assert.That(item.Context, Is.TypeOf<FileSourceEditorViewModel<TestMediaSource>>());
            StorageFileEditor editor = view.GetVisualDescendants().OfType<StorageFileEditor>().First();
            Assert.That(editor.DataContext, Is.SameAs(item.Context));
            void RefreshItem()
            {
                HeadlessTestHelpers.Render(3);
                item = list.Items[0];
                editor = view.GetVisualDescendants()
                    .OfType<StorageFileEditor>()
                    .Single(control => ReferenceEquals(control.DataContext, item.Context));
            }
            Assert.That(((IPropertyAdapter)item.ItemAccessor).GetAttributes(), Is.Empty);
            Assert.That(
                editor.OpenOptions.FileTypeFilter,
                Is.Null.Or.Empty,
                "List accessors do not inherit the containing property's file filters."
            );
            string firstPath = CreateFile("list-first.psd");
            string secondPath = CreateFile("list-second.psb");

            Confirm(editor, firstPath);
            HeadlessTestHelpers.Render(3);
            TestMediaSource first = holder.Sources[0]!;
            Assert.That(history.History.UndoCount, Is.EqualTo(1));
            Assert.That(first.Uri.LocalPath, Is.EqualTo(firstPath));
            Assert.That(item.ItemAccessor.GetValue(), Is.SameAs(first));
            Assert.That(history.History.Undo(), Is.True);
            RefreshItem();
            Assert.That(holder.Sources[0], Is.Null);
            Assert.That(item.ItemAccessor.GetValue(), Is.Null);
            Assert.That(((FileSourceEditorViewModel<TestMediaSource>)item.Context!).FileInfo.Value, Is.Null);
            Assert.That(editor.Value, Is.Null);
            Assert.That(history.History.Redo(), Is.True);
            RefreshItem();
            Assert.That(holder.Sources[0], Is.SameAs(first));
            Assert.That(editor.Value!.FullName, Is.EqualTo(firstPath));

            Confirm(editor, secondPath);
            HeadlessTestHelpers.Render(3);
            TestMediaSource second = holder.Sources[0]!;
            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(first.Uri.LocalPath, Is.EqualTo(firstPath));
            Assert.That(item.ItemAccessor.GetValue(), Is.SameAs(second));
            Assert.That(list.Items[0], Is.SameAs(item));
            Assert.That(history.History.Undo(), Is.True);
            RefreshItem();
            Assert.That(holder.Sources[0], Is.SameAs(first));
            Assert.That(editor.Value!.FullName, Is.EqualTo(firstPath));
            Assert.That(history.History.Redo(), Is.True);
            RefreshItem();
            Assert.That(holder.Sources[0], Is.SameAs(second));

            Confirm(editor, null);
            HeadlessTestHelpers.Render(3);
            Assert.That(holder.Sources[0], Is.Null);
            Assert.That(item.ItemAccessor.GetValue(), Is.Null);
            Assert.That(history.History.Undo(), Is.True);
            RefreshItem();
            Assert.That(holder.Sources[0], Is.SameAs(second));
            Assert.That(editor.Value!.FullName, Is.EqualTo(secondPath));
            Assert.That(history.History.Redo(), Is.True);
            RefreshItem();
            Assert.That(editor.Value, Is.Null);
            Assert.That(holder.Sources, Has.Count.EqualTo(2));
            Assert.That(holder.Sources[1], Is.SameAs(neighbor));

            ListItemEditorViewModel<TestMediaSource?> neighborItem = list.Items[1];
            StorageFileEditor neighborEditor = view.GetVisualDescendants()
                .OfType<StorageFileEditor>()
                .Single(control => ReferenceEquals(control.DataContext, neighborItem.Context));
            string neighborPath = CreateFile("neighbor-replaced.psd");
            Confirm(neighborEditor, neighborPath);
            HeadlessTestHelpers.Render(3);
            Assert.That(holder.Sources[0], Is.Null);
            Assert.That(holder.Sources[1]!.Uri.LocalPath, Is.EqualTo(neighborPath));
            Assert.That(history.History.Undo(), Is.True);
            RefreshItem();
            Assert.That(holder.Sources[1], Is.SameAs(neighbor));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void File_info_properties_accept_multiple_filters_and_platform_metadata()
    {
        var holder = new FilePropertyHolder();
        var (vm, control) = CreateControl(new EnginePropertyAdapter<FileInfo?>(holder.File, holder));
        using var _ = vm;
        var filters = ((StorageFileEditor)control).OpenOptions.FileTypeFilter!;

        Assert.Multiple(() =>
        {
            Assert.That(filters.Select(x => x.Name), Is.EqualTo(new[] { "Subtitles", "Text files" }));
            Assert.That(filters[0].Patterns, Is.EqualTo(new[] { "*.srt" }));
            Assert.That(filters[0].MimeTypes, Is.EqualTo(new[] { "application/x-subrip" }));
            Assert.That(filters[1].AppleUniformTypeIdentifiers, Is.EqualTo(new[] { "public.plain-text" }));
        });
    }

    [AvaloniaTest]
    public void Built_in_source_editors_keep_their_behavior_and_support_filter_overrides()
    {
        var holder = new FilePropertyHolder();
        var (imageVm, imageControl) = CreateControl(new EnginePropertyAdapter<ImageSource?>(holder.Image, holder));
        using var _ = imageVm;
        var (cubeVm, cubeControl) = CreateControl(new EnginePropertyAdapter<CubeSource?>(holder.Cube, holder));
        using var __ = cubeVm;

        Assert.That(imageControl, Is.TypeOf<ImageSourceEditor>());
        Assert.That(cubeControl, Is.TypeOf<CubeSourceEditor>());
        Assert.That(
            ((ImageSourceEditor)imageControl)
                .FindControl<StorageFileEditor>("FileEditor")!
                .OpenOptions.FileTypeFilter!.Single()
                .Patterns,
            Is.EqualTo(new[] { "*.png" })
        );
        Assert.That(
            ((CubeSourceEditor)cubeControl)
                .FindControl<StorageFileEditor>("FileEditor")!
                .OpenOptions.FileTypeFilter!.Single()
                .Patterns,
            Is.EqualTo(new[] { "*.cube" })
        );
    }

    [AvaloniaTest]
    public void Selection_replacement_and_clearing_are_undoable_without_mutating_the_previous_source()
    {
        var holder = new FilePropertyHolder();
        var (vm, control) = CreateControl(new EnginePropertyAdapter<TestMediaSource?>(holder.Source, holder));
        using var _ = vm;
        using var history = new HistoryScope(holder);
        vm.Accept(ServiceVisitor.For(history.History));
        var editor = (StorageFileEditor)control;
        string firstPath = CreateFile("first.psd");
        string secondPath = CreateFile("second.psb");

        Confirm(editor, firstPath);
        TestMediaSource first = holder.Source.Value!;
        Assert.That(history.History.Undo(), Is.True);
        Assert.That(holder.Source.Value, Is.Null);
        Assert.That(editor.Value, Is.Null);
        Assert.That(history.History.Redo(), Is.True);
        Assert.That(holder.Source.Value, Is.SameAs(first));
        Assert.That(editor.Value!.FullName, Is.EqualTo(firstPath));

        Confirm(editor, secondPath);
        TestMediaSource second = holder.Source.Value!;
        Assert.That(second, Is.Not.SameAs(first));
        Assert.That(first.Uri.LocalPath, Is.EqualTo(firstPath));
        Assert.That(history.History.Undo(), Is.True);
        Assert.That(holder.Source.Value, Is.SameAs(first));
        Assert.That(history.History.Redo(), Is.True);
        Assert.That(holder.Source.Value, Is.SameAs(second));

        Confirm(editor, null);
        Assert.That(holder.Source.Value, Is.Null);
        Assert.That(history.History.Undo(), Is.True);
        Assert.That(holder.Source.Value, Is.SameAs(second));
        Assert.That(editor.Value!.FullName, Is.EqualTo(secondPath));
        Assert.That(history.History.Redo(), Is.True);
        Assert.That(editor.Value, Is.Null);
    }

    [AvaloniaTest]
    public void Selection_updates_the_editing_keyframe_and_preserves_the_static_value()
    {
        var holder = new FilePropertyHolder();
        var staticSource = new TestMediaSource();
        staticSource.ReadFrom(new Uri(CreateFile("static.psd")));
        holder.Source.Value = staticSource;
        var keyframe = new KeyFrame<TestMediaSource?> { Value = { Value = staticSource } };
        var animation = new KeyFrameAnimation<TestMediaSource?>();
        animation.KeyFrames.Add(keyframe);
        var property = (AnimatableProperty<TestMediaSource?>)holder.Source;
        property.SetKeyFrameAnimation(animation);
        var (vm, control) = CreateControl(new AnimatablePropertyAdapter<TestMediaSource?>(property, holder));
        using var _ = vm;
        using var history = new HistoryScope(holder);
        vm.Accept(ServiceVisitor.For(history.History));
        vm.EditingKeyFrame.Value = keyframe;
        string path = CreateFile("keyframe.psd");

        Confirm((StorageFileEditor)control, path);

        Assert.That(holder.Source.Value, Is.SameAs(staticSource));
        Assert.That(keyframe.Value.Value!.Uri.LocalPath, Is.EqualTo(path));
        Assert.That(history.History.Undo(), Is.True);
        Assert.That(keyframe.Value.Value, Is.SameAs(staticSource));
        Assert.That(history.History.Redo(), Is.True);
        Assert.That(keyframe.Value.Value!.Uri.LocalPath, Is.EqualTo(path));
    }

    [AvaloniaTest]
    public void Failed_reads_keep_the_previous_source_and_allow_another_selection()
    {
        var holder = new FilePropertyHolder();
        var original = new TestMediaSource();
        string originalPath = CreateFile("original.psd");
        original.ReadFrom(new Uri(originalPath));
        holder.Source.Value = original;
        var (vm, control) = CreateControl(new EnginePropertyAdapter<TestMediaSource?>(holder.Source, holder));
        using var _ = vm;
        using var history = new HistoryScope(holder);
        vm.Accept(ServiceVisitor.For(history.History));
        var editor = (StorageFileEditor)control;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        Assert.DoesNotThrow(() => Confirm(editor, CreateFile("invalid.psd", "invalid")));
        Assert.That(holder.Source.Value, Is.SameAs(original));
        Assert.That(editor.Value!.FullName, Is.EqualTo(originalPath));
        Assert.That(history.History.UndoCount, Is.Zero);
        Assert.That(notifications.All, Has.Count.EqualTo(1));

        string valid = CreateFile("valid.psd");
        Confirm(editor, valid);
        Assert.That(holder.Source.Value!.Uri.LocalPath, Is.EqualTo(valid));
        Assert.That(history.History.UndoCount, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public void Uninitialized_sources_display_an_empty_path_and_abstract_sources_keep_the_object_editor()
    {
        var holder = new FilePropertyHolder();
        holder.Source.Value = new TestMediaSource();
        var (vm, control) = CreateControl(new EnginePropertyAdapter<TestMediaSource?>(holder.Source, holder));
        using var _ = vm;
        Assert.That(((StorageFileEditor)control).Value, Is.Null);

        var adapter = new EnginePropertyAdapter<MediaSource?>(holder.AbstractSource, holder);
        using IPropertyEditorContext? context = PropertyEditorResolver.CreateContext(
            adapter,
            [PropertyEditorExtension.Instance],
            PropertyEditorSurface.Panel
        );
        Assert.That(context, Is.TypeOf<CoreObjectEditorViewModel<MediaSource>>());
    }

    [AvaloniaTest]
    public void Locked_and_disposed_editors_do_not_change_the_source()
    {
        var holder = new FilePropertyHolder();
        var element = new Element { IsLocked = { Value = true } };
        element.AddObject(holder);
        var (vm, control) = CreateControl(new EnginePropertyAdapter<TestMediaSource?>(holder.Source, holder));
        using var _ = vm;
        using var history = new HistoryScope(element);
        vm.Accept(ServiceVisitor.For(history.History, element));
        var editor = (StorageFileEditor)control;
        string path = CreateFile("locked.psd");

        Confirm(editor, path);
        Assert.That(holder.Source.Value, Is.Null);
        Assert.That(editor.Value, Is.Null);
        Assert.That(history.History.UndoCount, Is.Zero);
        element.IsLocked.Value = false;
        vm.Dispose();
        Assert.DoesNotThrow(() => Confirm(editor, path));
        Assert.That(holder.Source.Value, Is.Null);
    }

    [AvaloniaTest]
    public void Selected_custom_source_serializes_a_relative_path_and_round_trips()
    {
        var holder = new FilePropertyHolder();
        var (vm, control) = CreateControl(new EnginePropertyAdapter<TestMediaSource?>(holder.Source, holder));
        using var _ = vm;
        using var history = new HistoryScope(holder);
        vm.Accept(ServiceVisitor.For(history.History));
        string path = CreateFile("asset.psd");
        Confirm((StorageFileEditor)control, path);
        var uri = new Uri(Path.Combine(_directory, "project.belm"));

        CoreSerializer.StoreToUri(holder, uri);

        Assert.That(
            JsonNode.Parse(File.ReadAllText(uri.LocalPath))![nameof(FilePropertyHolder.Source)]!.GetValue<string>(),
            Is.EqualTo("asset.psd")
        );
        var restored = CoreSerializer.RestoreFromUri<FilePropertyHolder>(uri);
        Assert.That(restored.Source.Value!.Uri.LocalPath, Is.EqualTo(path));
    }

    private string CreateFile(string name, string contents = "valid")
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllText(path, contents);
        return path;
    }

    private static void Confirm(StorageFileEditor editor, string? path)
    {
        FileInfo? oldValue = editor.Value;
        editor.Value = path == null ? null : new FileInfo(path);
        editor.RaiseEvent(
            new PropertyEditorValueChangedEventArgs<FileInfo?>(
                editor.Value,
                oldValue,
                PropertyEditor.ValueConfirmedEvent
            )
        );
    }

    [SuppressResourceClassGeneration]
    public sealed class FilePropertyHolder : EngineObject
    {
        public FilePropertyHolder() => ScanProperties<FilePropertyHolder>();

        [FileFilter("Photoshop documents", "*.psd", "*.psb")]
        public IExpressionProperty<TestMediaSource?> Source { get; } = Property.CreateAnimatable<TestMediaSource?>();

        public IExpressionProperty<TestFileSource?> PlainSource { get; } = Property.CreateExpression<TestFileSource?>();

        [FileFilter("Subtitles", "*.srt", MimeTypes = new[] { "application/x-subrip" })]
        [FileFilter("Text files", "*.txt", AppleUniformTypeIdentifiers = new[] { "public.plain-text" })]
        public IExpressionProperty<FileInfo?> File { get; } = Property.CreateExpression<FileInfo?>();

        [FileFilter("PNG images", "*.png")]
        public IExpressionProperty<ImageSource?> Image { get; } = Property.CreateExpression<ImageSource?>();

        public IExpressionProperty<CubeSource?> Cube { get; } = Property.CreateExpression<CubeSource?>();

        public IExpressionProperty<MediaSource?> AbstractSource { get; } = Property.CreateExpression<MediaSource?>();

        [FileFilter("Photoshop documents", "*.psd", "*.psb")]
        public IListProperty<TestMediaSource?> Sources { get; } = Property.CreateList<TestMediaSource?>();
    }

    [SuppressResourceClassGeneration]
    [JsonConverter(typeof(MediaSourceJsonConverter))]
    public sealed class TestMediaSource : MediaSource
    {
        public override void ReadFrom(Uri uri)
        {
            if (System.IO.File.ReadAllText(uri.LocalPath) == "invalid")
                throw new InvalidDataException("Invalid source file.");
            Uri = uri;
        }
    }

    [JsonConverter(typeof(FileSourceJsonConverter))]
    public sealed class TestFileSource : IFileSource
    {
        public Uri Uri { get; private set; } = null!;

        public void ReadFrom(Uri uri) => Uri = uri;
    }
}
