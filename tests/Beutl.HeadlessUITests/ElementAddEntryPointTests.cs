using System.Collections.Specialized;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Editor.Components;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.FileBrowserTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Captions;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Beutl.Views.Dock;
using Beutl.Views.Tools;
using Dock.Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SkiaSharp;
using AvaPoint = Avalonia.Point;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public class ElementAddEntryPointTests
{
    private static async Task<(EditViewModel Editor, TimelineTabViewModel Timeline)> OpenEditorForNewScene(string name)
    {
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync(name);
        TimelineTabViewModel timeline = editor.FindToolTab<TimelineTabViewModel>()
            ?? throw new InvalidOperationException("The default editor layout did not create a timeline tab.");
        return (editor, timeline);
    }

    [AvaloniaTest]
    public async Task TimelineAddElement_Success_AddsAndScrollsWithoutNotification()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-add-entry-success"
        );
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);
        ElementDescription description = LibraryElementDescription.Create(
            typeof(RectShape),
            MediaTime.FromSeconds(3),
            MediaTime.FromSeconds(2),
            4
        );

        await timeline.AddElement.ExecuteAsync(description);
        HeadlessTestHelpers.Settle();

        Element created = editor.Scene.Children.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(created.Start.Value, Is.EqualTo(description.Start));
            Assert.That(created.Length.Value, Is.EqualTo(description.Length));
            Assert.That(created.ZIndex.Value, Is.EqualTo(description.Layer));
            Assert.That(created.Objects.OfType<RectShape>().Count(), Is.EqualTo(1));
            Assert.That(scrolls, Has.Count.EqualTo(1));
            Assert.That(scrolls[0].Range, Is.EqualTo(created.Range));
            Assert.That(scrolls[0].ZIndex, Is.EqualTo(created.ZIndex.Value));
            Assert.That(notifications.All, Is.Empty);
        }
    }

    [AvaloniaTest]
    public async Task LibraryAddScene3D_ComposesTheSampleCubeAndUndoesBothTogether()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene("library-add-scene3d");
        MediaTime start = MediaTime.FromSeconds(3);
        MediaTime length = MediaTime.FromSeconds(2);
        const int layer = 4;
        int undoCount = editor.HistoryManager.UndoCount;

        ElementAddResult result = await timeline.AddElementWithResultAsync(
            LibraryElementDescription.Create(typeof(Scene3D), start, length, layer)
        );
        Assert.That(result.IsSuccess, Is.True);
        Element sceneElement = result.Items.Single().PrimaryElement;
        Element cubeElement = result.Elements.Single(element => element != sceneElement);
        Scene3D scene3D = sceneElement.Objects.OfType<Scene3D>().Single();
        Cube3D cube = cubeElement.Objects.OfType<Cube3D>().Single();

        using var compositor = new SceneCompositor(editor.Scene, new SceneRenderServices(TestShell.FontManager))
        {
            DisableResourceShare = true,
        };
        CompositionFrame frame = compositor.EvaluateGraphics(start);
        Scene3D.Resource sceneResource = frame.Objects.OfType<Scene3D.Resource>().Single();
        var cubeResource = (Cube3D.Resource)sceneResource.Objects.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Is.EquivalentTo(result.Elements));
            Assert.That(sceneElement.ZIndex.Value, Is.EqualTo(layer));
            Assert.That(cubeElement.ZIndex.Value, Is.EqualTo(layer + 1));
            Assert.That(sceneElement.Start.Value, Is.EqualTo(start));
            Assert.That(sceneElement.Length.Value, Is.EqualTo(length));
            Assert.That(cubeElement.Range, Is.EqualTo(sceneElement.Range));
            Assert.That(sceneElement.Objects.OfType<PortalObject>().Single().Count.Value, Is.EqualTo(1));
            Assert.That(sceneElement.Name.Value, Is.EqualTo(GraphicsStrings.Scene3D));
            Assert.That(cubeElement.Name.Value, Is.EqualTo(GraphicsStrings.Cube3D));
            Assert.That(
                sceneElement.AccentColor.Value,
                Is.EqualTo(ElementAccentColorGenerator.GenerateColor(typeof(Scene3D).FullName!))
            );
            Assert.That(
                cubeElement.AccentColor.Value,
                Is.EqualTo(ElementAccentColorGenerator.GenerateColor(typeof(Cube3D).FullName!))
            );
            AssertCanonicalTransform(scene3D, 0, 0);
            Assert.That(sceneResource.GetOriginal(), Is.SameAs(scene3D));
            Assert.That(cubeResource.GetOriginal(), Is.SameAs(cube));
            Assert.That(frame.Objects.OfType<Cube3D.Resource>(), Is.Empty);
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
        }

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        Assert.That(editor.Scene.Children, Is.Empty);
        Assert.That(editor.HistoryManager.Redo(), Is.True);
        Assert.That(editor.Scene.Children, Is.EquivalentTo(new[] { sceneElement, cubeElement }));
    }

    [AvaloniaTest]
    [TestCase(2, false)]
    [TestCase(3, false)]
    [TestCase(3, true)]
    public async Task LibraryAddScene3D_KeepsBothClipsTogetherAroundABlockedLayer(int blockedLayer, bool locked)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("library-add-scene3d-blocked-layer");
        var adder = editor.GetRequiredService<IElementAdder>();
        if (locked)
        {
            using (editor.HistoryManager.SuppressRecording())
            {
                editor.Scene.Layers.Add(
                    new TimelineLayer { ZIndex = { Value = blockedLayer }, IsLocked = { Value = true } }
                );
            }
        }
        else
        {
            ElementAddResult blocker = await adder.AddAsync(
                [
                    new ElementDescription(
                        MediaTime.Zero,
                        MediaTime.FromSeconds(10),
                        blockedLayer,
                        new ElementSource.EngineObject(() => new RectShape())
                    ),
                ],
                CancellationToken.None
            );
            Assert.That(blocker.IsSuccess, Is.True);
        }

        ElementAddResult result = await adder.AddAsync(
            [LibraryElementDescription.Create(typeof(Scene3D), MediaTime.Zero, MediaTime.FromSeconds(2), 2)],
            CancellationToken.None
        );
        Assert.That(result.IsSuccess, Is.True);
        Element sceneElement = result.Items.Single().PrimaryElement;
        Element cubeElement = result.Elements.Single(element => element.Objects.OfType<Cube3D>().Any());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sceneElement.Objects.OfType<PortalObject>().Single().Count.Value, Is.EqualTo(1));
            Assert.That(cubeElement.ZIndex.Value, Is.EqualTo(sceneElement.ZIndex.Value + 1));
            Assert.That(cubeElement.Range, Is.EqualTo(sceneElement.Range));
            Assert.That(result.Elements.Select(element => element.ZIndex.Value), Has.None.EqualTo(blockedLayer));
        }
    }

    [AvaloniaTest]
    [TestCase(typeof(DrawableGroup))]
    [TestCase(typeof(DrawableDecorator))]
    [TestCase(typeof(DrawableTimeController))]
    [TestCase(typeof(DrawableObject3D))]
    [TestCase(typeof(Extrusion3D))]
    [TestCase(typeof(SoundGroup))]
    public async Task LibraryAddFlowOperator_CreatesOneElementThatHoldsNothingYet(Type type)
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "library-add-flow-operator"
        );
        MediaTime start = MediaTime.FromSeconds(3);
        MediaTime length = MediaTime.FromSeconds(2);
        const int layer = 4;

        ElementAddResult result = await timeline.AddElementWithResultAsync(
            LibraryElementDescription.Create(type, start, length, layer)
        );
        Assert.That(result.IsSuccess, Is.True);
        Element element = result.Elements.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Is.EqualTo(new[] { element }));
            Assert.That(element.Start.Value, Is.EqualTo(start));
            Assert.That(element.Length.Value, Is.EqualTo(length));
            Assert.That(element.ZIndex.Value, Is.EqualTo(layer));
            Assert.That(element.Name.Value, Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(type)));
            Assert.That(
                element.AccentColor.Value,
                Is.EqualTo(ElementAccentColorGenerator.GenerateColor(type.FullName!))
            );
            AssertFlowOperatorElement(element, type, portalCount: 0);
            if (element.Objects[1] is Drawable drawable)
            {
                AssertCanonicalTransform(drawable, 0, 0);
            }
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task FlowOperatorAdd_OverlapTrimsTheLengthOnTheRequestedLayer(bool fromLibrary)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("add-flow-operator-overlap");
        MediaTime start = MediaTime.FromSeconds(2);
        MediaTime length = MediaTime.FromSeconds(4);
        MediaTime blockerStart = MediaTime.FromSeconds(4);
        const int layer = 2;
        ElementAddResult blocker = await TestShell.AddElementAsync(
            editor,
            () => new RectShape(),
            blockerStart,
            length,
            layer
        );
        Assert.That(blocker.IsSuccess, Is.True);

        ElementDescription description = fromLibrary
            ? LibraryElementDescription.Create(typeof(DrawableGroup), start, length, layer)
            : new ElementDescription(start, length, layer, new ElementSource.EngineObject(() => new DrawableGroup()));
        ElementAddResult result = await editor
            .GetRequiredService<IElementAdder>()
            .AddAsync([description], CancellationToken.None);
        Assert.That(result.IsSuccess, Is.True);
        Element element = result.Elements.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(element.Start.Value, Is.EqualTo(start));
            Assert.That(element.Length.Value, Is.EqualTo(blockerStart - start));
            Assert.That(element.ZIndex.Value, Is.EqualTo(layer));
            AssertFlowOperatorElement(element, typeof(DrawableGroup), portalCount: 0);
        }
    }

    // As an effect is meant for what it is put on. A group on that layer comes with all of its rows.
    [AvaloniaTest]
    public async Task LibraryAddFlowOperator_TakesInWhatIsRightBelowIt()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("library-add-flow-operator-above");
        MediaTime length = MediaTime.FromSeconds(2);
        var adder = editor.GetRequiredService<IElementAdder>();
        await TestShell.AddElementAsync(editor, () => new RectShape(), MediaTime.Zero, length, 3);
        await TestShell.AddElementAsync(editor, () => new RectShape(), MediaTime.Zero, length, 4);

        async Task<int> Add(MediaTime start, int layer)
        {
            ElementAddResult result = await adder.AddAsync(
                [LibraryElementDescription.Create(typeof(DrawableGroup), start, length, layer)],
                CancellationToken.None
            );
            return result.Elements.Single().Objects.OfType<PortalObject>().Single().Count.Value;
        }

        Assert.That(await Add(MediaTime.Zero, 8), Is.Zero, "The next layer is empty.");
        Assert.That(await Add(length, 2), Is.Zero, "Nothing is there at that time.");
        Assert.That(await Add(MediaTime.Zero, 2), Is.EqualTo(1));
        Assert.That(await Add(MediaTime.Zero, 1), Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task LibraryAddFlowOperator_GrowsTheGroupAroundItWithWhatItTakesIn()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("library-add-flow-operator-in-group");
        MediaTime length = MediaTime.FromSeconds(2);
        await TestShell.AddElementAsync(editor, () => new RectShape(), MediaTime.Zero, length, 2);

        async Task<PortalObject> Add(int layer)
        {
            ElementAddResult result = await editor
                .GetRequiredService<IElementAdder>()
                .AddAsync(
                    [
                        LibraryElementDescription.Create(typeof(DrawableGroup), MediaTime.Zero, length, layer) with
                        {
                            JoinsGroups = true,
                        },
                    ],
                    CancellationToken.None
                );
            return result.Elements.Single().Objects.OfType<PortalObject>().Single();
        }

        PortalObject outer = await Add(0);
        PortalObject inner = await Add(1);
        Assert.That((outer.Count.Value, inner.Count.Value), Is.EqualTo((2, 1)));
    }

    [AvaloniaTest]
    [TestCase(typeof(Scene3D))]
    [TestCase(typeof(DrawableGroup))]
    public async Task ProgrammaticFlowOperator_AddDuplicateAndPasteKeepZeroPortalLayers(Type type)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("programmatic-add-flow-operator");
        Scene scene = editor.Scene;
        ElementAddResult result = await editor
            .GetRequiredService<IElementAdder>()
            .AddAsync(
                [
                    new ElementDescription(
                        MediaTime.Zero,
                        MediaTime.FromSeconds(2),
                        0,
                        new ElementSource.EngineObject(() => (EngineObject)Activator.CreateInstance(type)!)
                    ),
                ],
                CancellationToken.None
            );
        Assert.That(result.IsSuccess, Is.True);
        Element original = result.Elements.Single();
        AssertFlowOperatorElement(original, type, portalCount: 0);

        DuplicateOutcome duplicate = editor
            .GetRequiredService<IElementDuplicateService>()
            .DuplicateAtClickedPosition(scene, [original], MediaTime.FromSeconds(3), 0, null);
        Assert.That(duplicate.Success, Is.True);

        var window = new Window();
        try
        {
            window.Show();
            ClipboardHelper.OverrideClipboard = window.Clipboard;
            var clipboard = editor.GetRequiredService<IElementClipboardService>();
            Assert.That(await clipboard.CopyAsync([original]), Is.True);
            ElementPasteOutcome paste = await clipboard.PasteAsync(scene, MediaTime.FromSeconds(6), 0);
            Assert.That(paste.Pasted, Is.True);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(scene.Children, Has.Count.EqualTo(3));
                foreach (Element element in scene.Children)
                {
                    AssertFlowOperatorElement(element, type, portalCount: 0);
                }
            }
        }
        finally
        {
            ClipboardHelper.OverrideClipboard = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task FilePaste_IncludesPackageFormatsAlongsideImages()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("paste-package-format");
        var clipboard = editor.GetRequiredService<IElementClipboardService>();
        var handler = new LayeredFileSourceHandler(companions: false);
        await using var registration = PackageSourceHandlers.Register(
            editor.ExtensionProvider,
            handler,
            ElementSourceHandlerRegistrationMode.Replace
        );
        string imagePath = CreatePngFile(editor, "1.png");
        string packagePath = Path.Combine(Path.GetDirectoryName(imagePath)!, "2.package-test");
        await File.WriteAllTextAsync(packagePath, "package data");
        var window = new Window();
        try
        {
            window.Show();
            ClipboardHelper.OverrideClipboard = window.Clipboard;
            using IStorageFile image = await GetStorageFile(window, imagePath);
            using IStorageFile packageFile = await GetStorageFile(window, packagePath);
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(packageFile));
            transfer.Add(DataTransferItem.CreateFile(image));
            await window.Clipboard!.SetDataAsync(transfer);

            MediaTime start = MediaTime.FromSeconds(2);
            ElementPasteOutcome outcome = await clipboard.PasteAsync(editor.Scene, start, 3);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(outcome.Pasted, Is.True);
                Assert.That(handler.RequestedLayers, Is.EqualTo(new[] { 3, 3 }));
                Assert.That(
                    editor.Scene.Children.Select(element => element.Start.Value),
                    Is.EqualTo(new[] { start, start + MediaTime.FromSeconds(5) })
                );
            }
        }
        finally
        {
            ClipboardHelper.OverrideClipboard = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ElementPropertyTab_FlowOperatorDropKeepsZeroPortalLayers(bool insertAtObject)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-property-flow-operator-drop");
        ElementAddResult result = await TestShell.AddElementAsync(
            editor,
            () => new RectShape(),
            MediaTime.Zero,
            MediaTime.FromSeconds(2)
        );
        Assert.That(result.IsSuccess, Is.True);
        Element element = result.Elements.Single();
        using var model = new ElementPropertyTabViewModel(editor);
        model.Element.Value = element;
        Control target = insertAtObject
            ? new EngineObjectPropertyView { DataContext = model.Items.Single() }
            : new ElementPropertyTabView { DataContext = model };
        using var transfer = new DataTransfer();
        transfer.Add(
            DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(typeof(DrawableGroup)))
        );
        var args = new DragEventArgs(DragDrop.DropEvent, transfer, target, default, KeyModifiers.None);

        target.RaiseEvent(args);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(args.Handled, Is.True);
            Assert.That(editor.Scene.Children, Is.EqualTo(new[] { element }));
            Type[] expectedOrder = insertAtObject
                ? [typeof(PortalObject), typeof(DrawableGroup), typeof(RectShape)]
                : [typeof(RectShape), typeof(PortalObject), typeof(DrawableGroup)];
            Assert.That(element.Objects.Select(obj => obj.GetType()), Is.EqualTo(expectedOrder));
            Assert.That(element.Objects.OfType<PortalObject>().Single().Count.Value, Is.Zero);
        }
    }

    private static void AssertFlowOperatorElement(Element element, Type type, int portalCount)
    {
        Assert.That(element.Objects.Select(obj => obj.GetType()), Is.EqualTo(new[] { typeof(PortalObject), type }));
        Assert.That(element.Objects.OfType<PortalObject>().Single().Count.Value, Is.EqualTo(portalCount));
    }

    private static void AssertCanonicalTransform(Drawable drawable, float x, float y)
    {
        var group = (TransformGroup)drawable.Transform.Value!;
        Assert.That(
            group.Children.Select(child => child.GetType()),
            Is.EqualTo(new[] { typeof(TranslateTransform), typeof(RotationTransform), typeof(ScaleTransform) })
        );
        var translate = (TranslateTransform)group.Children[0];
        Assert.That(translate.X.Value, Is.EqualTo(x));
        Assert.That(translate.Y.Value, Is.EqualTo(y));
    }

    [AvaloniaTest]
    public async Task TimelineAddElement_NewDrawable_StartsWithItsTransformsAndTakesThePosition()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-add-entry-transforms"
        );

        await timeline.AddElement.ExecuteAsync(
            LibraryElementDescription.Create(
                typeof(RectShape),
                MediaTime.Zero,
                MediaTime.FromSeconds(2),
                0,
                position: new Beutl.Graphics.Point(30, 40)
            )
        );
        HeadlessTestHelpers.Settle();

        RectShape shape = editor.Scene.Children.Single().Objects.OfType<RectShape>().Single();
        using (Assert.EnterMultipleScope())
        {
            AssertCanonicalTransform(shape, 30, 40);
        }
    }

    [AvaloniaTest]
    public async Task TimelineAddElement_DrawableWithItsOwnTransform_KeepsItAndAddsThePosition()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-add-entry-own-transform"
        );
        var rotation = new RotationTransform(30);
        var own = new RectShape();
        ((TransformGroup)own.Transform.Value!).Children.Add(rotation);

        await timeline.AddElement.ExecuteAsync(
            new ElementDescription(
                MediaTime.Zero,
                MediaTime.FromSeconds(2),
                0,
                new ElementSource.EngineObject(() => own),
                Position: new Beutl.Graphics.Point(30, 40)
            )
        );
        HeadlessTestHelpers.Settle();

        var group = (TransformGroup)own.Transform.Value!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(group.Children, Has.Count.EqualTo(2));
            Assert.That(((TranslateTransform)group.Children[0]).X.Value, Is.EqualTo(30));
            Assert.That(group.Children[1], Is.SameAs(rotation));
        }
    }

    [AvaloniaTest]
    [TestCase(typeof(RectShape))]
    [TestCase(typeof(DrawableGroup))]
    public async Task TimelineAddElement_LockedLayer_ShowsWarningWithoutAddingOrScrolling(Type type)
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-add-entry-locked"
        );
        using (editor.HistoryManager.SuppressRecording())
        {
            editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsLocked = { Value = true } });
        }

        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);

        await timeline.AddElement.ExecuteAsync(
            LibraryElementDescription.Create(type, MediaTime.Zero, MediaTime.FromSeconds(2), 2)
        );
        HeadlessTestHelpers.Settle();

        Notification notification = notifications.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            Assert.That(scrolls, Is.Empty);
            Assert.That(notification.Type, Is.EqualTo(NotificationType.Warning));
            Assert.That(notification.Title, Is.EqualTo(Strings.Lock));
            Assert.That(notification.Message, Is.EqualTo(Strings.LayerIsLocked));
        }
    }

    [Test]
    public void A_refused_paste_says_why()
    {
        using var notifications = new NotificationCapture(TestShell.Notifications);

        TimelineTabViewModel.ShowPasteFailure(TestShell.Notifications, new LockedElementLayerFailure(1));
        TimelineTabViewModel.ShowPasteFailure(TestShell.Notifications, new ElementSceneNotSavedFailure());
        TimelineTabViewModel.ShowPasteFailure(
            TestShell.Notifications,
            new InvalidElementMaterializationFailure("failed")
        );

        Assert.That(
            notifications.All.Select(notification => (notification.Type, notification.Title, notification.Message)),
            Is.EqualTo(
                new[]
                {
                    (NotificationType.Warning, Strings.Lock, Strings.LayerIsLocked),
                    (NotificationType.Warning, Strings.Paste, Strings.Paste_ProjectNotSaved),
                    (NotificationType.Error, Strings.AddElement, MessageStrings.UnexpectedError),
                }
            )
        );
    }

    [Test]
    public void A_refused_file_drop_says_why_without_logging_expected_refusals_as_errors()
    {
        using var notifications = new NotificationCapture();
        var entries = new List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)>();
        var logger = new DropCapturingLogger(entries);

        SceneFileDrop.ReportFailure(notifications, new LockedElementLayerFailure(1), logger);
        SceneFileDrop.ReportFailure(notifications, new ElementSceneNotSavedFailure(), logger);
        SceneFileDrop.ReportFailure(
            notifications,
            new UnsupportedElementSourceFailure(typeof(ElementSource.File)),
            logger
        );
        SceneFileDrop.ReportFailure(notifications, new InvalidElementMaterializationFailure("failed"), logger);

        Assert.Multiple(() =>
        {
            Assert.That(
                notifications.All.Select(notification => (notification.Type, notification.Title, notification.Message)),
                Is.EqualTo(
                    new[]
                    {
                        (NotificationType.Warning, Strings.Lock, Strings.LayerIsLocked),
                        (NotificationType.Warning, Strings.AddElement, Strings.Paste_ProjectNotSaved),
                        (NotificationType.Warning, Strings.AddElement, Strings.Unsupported),
                        (NotificationType.Error, Strings.AddElement, MessageStrings.UnexpectedError),
                    }
                )
            );
            Assert.That(entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning), Is.EqualTo(1));
            Assert.That(entries.Count(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error), Is.EqualTo(1));
        });
    }

    private sealed class DropCapturingLogger(
        List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> entries
    ) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            entries.Add((logLevel, formatter(state, exception)));
        }
    }

    [AvaloniaTest]
    public async Task TimelineAddElement_GeneralFailure_ShowsErrorWithoutAddingOrScrolling()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-add-entry-failure"
        );
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);

        await timeline.AddElement.ExecuteAsync(
            new ElementDescription(
                MediaTime.Zero,
                MediaTime.FromSeconds(2),
                0,
                new ElementSource.EngineObject(static () =>
                    throw new InvalidOperationException("Injected element factory failure.")
                )
            )
        );
        HeadlessTestHelpers.Settle();

        Notification notification = notifications.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            Assert.That(scrolls, Is.Empty);
            Assert.That(notification.Type, Is.EqualTo(NotificationType.Error));
            Assert.That(notification.Title, Is.EqualTo(Strings.AddElement));
            Assert.That(notification.Message, Is.EqualTo(MessageStrings.UnexpectedError));
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task TimelineAddElement_ExpectedRefusal_ShowsWarningWithoutAddingOrScrolling(bool suspended)
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-add-entry-refused"
        );
        string file = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "notes.unknown");
        await File.WriteAllTextAsync(file, "not a medium");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);

        editor.IsEnabled.Value = !suspended;
        try
        {
            await timeline.AddElementsWithResultAsync([
                new ElementDescription(
                    MediaTime.Zero,
                    MediaTime.FromSeconds(2),
                    0,
                    suspended
                        ? new ElementSource.EngineObject(static () => new RectShape())
                        : new ElementSource.File(file)
                ),
            ]);
            HeadlessTestHelpers.Settle();
        }
        finally
        {
            editor.IsEnabled.Value = true;
        }

        Notification notification = notifications.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            Assert.That(scrolls, Is.Empty);
            Assert.That(notification.Type, Is.EqualTo(NotificationType.Warning));
            Assert.That(notification.Title, Is.EqualTo(Strings.AddElement));
            Assert.That(
                notification.Message,
                Is.EqualTo(suspended ? Strings.Output_WorkspaceBusy : Strings.Unsupported)
            );
        }
    }

    [AvaloniaTest]
    public async Task EditView_DragOverTimelineTab_SelectsItBeforeTheDrop()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene("timeline-tab-drag-hover");
        var dock = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Bottom)!;
        var timelineDockable = dock.VisibleDockables!.OfType<BeutlToolDockable>()
            .Single(tool => ReferenceEquals(tool.ToolContext, timeline));
        var initialTab = editor.DockHost.Factory.OpenNewToolTab(dock);
        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = 1200,
            Height = 750,
            RequestedThemeVariant = ThemeVariant.Dark,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            var tab = window
                .GetVisualDescendants()
                .OfType<ToolTabStripItem>()
                .Single(item => ReferenceEquals(item.DataContext, timelineDockable));
            var point = HeadlessTestHelpers.Center(tab, window);
            window.MouseMove(point);
            Assert.That(dock.ActiveDockable, Is.SameAs(initialTab), "Ordinary hover keeps the current selection.");
            HeadlessCapture.SaveIfRequested(window, nameof(ElementAddEntryPointTests), "before-drag-hover");

            using var transfer = new DataTransfer();
            transfer.Add(
                DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(typeof(RectShape)))
            );
            var freeSpace = tab.FindAncestorOfType<ToolTabHeaderPanel>()!
                .GetVisualDescendants()
                .OfType<Border>()
                .Single(border => border.Name == "PART_FreeSpace");
            window.DragDrop(
                HeadlessTestHelpers.Center(freeSpace, window),
                RawDragEventType.DragEnter,
                transfer,
                DragDropEffects.Copy
            );
            Assert.That(
                dock.ActiveDockable,
                Is.SameAs(initialTab),
                "Hovering empty header space keeps the current selection."
            );

            window.DragDrop(point, RawDragEventType.DragOver, transfer, DragDropEffects.Copy);
            Assert.That(dock.ActiveDockable, Is.SameAs(timelineDockable));
            Assert.That(tab.IsSelected, Is.True);
            Assert.That(editor.Scene.Children, Is.Empty);
            HeadlessCapture.SaveIfRequested(window, nameof(ElementAddEntryPointTests), "during-drag-hover");

            var timelineView = window.GetVisualDescendants().OfType<TimelineTabView>().Single();
            var dropPoint = HeadlessTestHelpers.Center(
                timelineView.FindControl<ScrollViewer>("ContentScroll")!,
                window
            );
            window.DragDrop(dropPoint, RawDragEventType.DragOver, transfer, DragDropEffects.Copy);
            window.DragDrop(dropPoint, RawDragEventType.Drop, transfer, DragDropEffects.Copy);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.Scene.Children.Count == 1);
            Assert.That(editor.Scene.Children.Single().Objects.OfType<RectShape>(), Has.Exactly(1).Items);
            HeadlessCapture.SaveIfRequested(window, nameof(ElementAddEntryPointTests), "after-drag-drop");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task TimelineView_FlowOperatorDrop_AddsOneElementThatHoldsNothingYet()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-flow-operator-drop"
        );
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel timelinePanel = view.FindControl<Panel>("TimelinePanel")!;
            using var transfer = new DataTransfer();
            transfer.Add(
                DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(typeof(DrawableGroup)))
            );
            var dropPoint = new AvaPoint(180, timeline.CalculateLayerTop(3) + 5);
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, timelinePanel, dropPoint, KeyModifiers.None);

            Element element = await RaiseDropAndWaitForElement(editor.Scene, timelinePanel, args);
            HeadlessTestHelpers.Settle();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(editor.Scene.Children, Is.EqualTo(new[] { element }));
                Assert.That(element.Start.Value, Is.EqualTo(timeline.ClickedFrame));
                Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
                Assert.That(element.ZIndex.Value, Is.EqualTo(timeline.ToLayerNumber(dropPoint.Y)));
                AssertFlowOperatorElement(element, typeof(DrawableGroup), portalCount: 0);
                AssertCanonicalTransform(element.Objects.OfType<DrawableGroup>().Single(), 0, 0);
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task TimelineView_TemplateFileDrop_AddsCompleteTemplateAndScrollsToDropTarget(bool fromStorage)
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene("timeline-template-drop");
        string templatePath = CreateElementTemplateFile(editor, "dropped-template.json");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel timelinePanel = view.FindControl<Panel>("TimelinePanel")!;
            Assert.That(timelinePanel, Is.Not.Null);
            using IStorageFile storageFile = await GetStorageFile(window, templatePath);
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(storageFile));
            var dropPoint = new AvaPoint(180, timeline.CalculateLayerTop(3) + 5);
            if (fromStorage)
                transfer.Add(
                    DataTransferItem.Create(
                        StorageDragData.Format,
                        new StorageDragData(
                            "test",
                            new object(),
                            [],
                            [templatePath],
                            () => true,
                            _ => Task.FromResult(false)
                        )
                    )
                );
            int expectedLayer = timeline.ToLayerNumber(dropPoint.Y);
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, timelinePanel, dropPoint, KeyModifiers.None);
            Element created = await RaiseDropAndWaitForElement(editor.Scene, timelinePanel, args);
            HeadlessTestHelpers.Settle();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(created.Start.Value, Is.EqualTo(timeline.ClickedFrame));
                Assert.That(created.Length.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
                Assert.That(created.ZIndex.Value, Is.EqualTo(expectedLayer));
                Assert.That(created.Name.Value, Is.EqualTo("Dropped template"));
                Assert.That(created.Objects.OfType<RectShape>().Count(), Is.EqualTo(1));
                Assert.That(scrolls, Has.Count.EqualTo(1));
                Assert.That(scrolls[0].Range, Is.EqualTo(created.Range));
                Assert.That(scrolls[0].ZIndex, Is.EqualTo(created.ZIndex.Value));
                Assert.That(notifications.All, Is.Empty);
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task TimelineView_SeveralFilesDrop_LinesThemUpInNameOrderInOneUndoStep()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-several-files-drop"
        );
        var decoder = new WaveDecoderInfo();
        TestShell.Decoders.Register(decoder);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel timelinePanel = view.FindControl<Panel>("TimelinePanel")!;
            string directory = Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!;
            string notes = Path.Combine(directory, "notes.beutl-unknown");
            File.WriteAllText(notes, "not media");
            // The shorter sound follows the longer one rather than fitting under it on another layer.
            string longSound = Path.Combine(directory, "a.wav");
            WriteSilentWave(longSound, 13230);
            string shortSound = Path.Combine(directory, "b.wav");
            WriteSilentWave(shortSound, 4410);
            using IStorageFile ten = await GetStorageFile(window, CreatePngFile(editor, "10.png"));
            using IStorageFile one = await GetStorageFile(window, CreatePngFile(editor, "1.png"));
            using IStorageFile two = await GetStorageFile(window, CreatePngFile(editor, "2.png"));
            using IStorageFile notesFile = await GetStorageFile(window, notes);
            using IStorageFile longFile = await GetStorageFile(window, longSound);
            using IStorageFile shortFile = await GetStorageFile(window, shortSound);
            using var transfer = new DataTransfer();
            foreach (IStorageFile file in new[] { ten, notesFile, shortFile, longFile, one, two })
                transfer.Add(DataTransferItem.CreateFile(file));
            var dropPoint = new AvaPoint(180, timeline.CalculateLayerTop(3) + 5);
            int layer = timeline.ToLayerNumber(dropPoint.Y);
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, timelinePanel, dropPoint, KeyModifiers.None);

            await RaiseDropAndWaitForElement(editor.Scene, timelinePanel, args);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.UndoCount > undoCount);
            HeadlessTestHelpers.Settle();

            MediaTime frame = timeline.ClickedFrame;
            MediaTime length = MediaTime.FromSeconds(5);
            Element[] pictures =
            [
                .. editor
                    .Scene.Children.Where(child => child.Objects.OfType<SourceImage>().Any())
                    .OrderBy(child => child.Start.Value),
            ];
            Element[] sounds =
            [
                .. editor
                    .Scene.Children.Where(child => child.Objects.OfType<SourceSound>().Any())
                    .OrderBy(child => child.Start.Value),
            ];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(editor.Scene.Children, Has.Count.EqualTo(5));
                Assert.That(
                    pictures.Select(p =>
                        Path.GetFileName(p.Objects.OfType<SourceImage>().Single().Source.Value!.Uri.LocalPath)
                    ),
                    Is.EqualTo(new[] { "1.png", "2.png", "10.png" })
                );
                Assert.That(
                    pictures.Select(p => p.Start.Value),
                    Is.EqualTo(new[] { frame, frame + length, frame + length + length })
                );
                Assert.That(pictures.Select(p => p.ZIndex.Value), Is.All.EqualTo(layer));
                Assert.That(
                    sounds.Select(s =>
                        Path.GetFileName(s.Objects.OfType<SourceSound>().Single().Source.Value!.Uri.LocalPath)
                    ),
                    Is.EqualTo(new[] { "a.wav", "b.wav" })
                );
                Assert.That(sounds.Select(s => s.Start.Value), Is.EqualTo(new[] { frame, sounds[0].Range.End }));
                Assert.That(sounds.Select(s => s.ZIndex.Value), Is.All.EqualTo(layer + 1));
                Assert.That(scrolls.Single().Range, Is.EqualTo(pictures[0].Range));
                Assert.That(notifications.All, Is.Empty);
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
            }

            Assert.That(editor.HistoryManager.Undo(), Is.True);
            Assert.That(editor.Scene.Children, Is.Empty);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    [TestCase("timeline", false)]
    [TestCase("timeline-storage", false)]
    [TestCase("preview", false)]
    [TestCase("preview-storage", false)]
    [TestCase("clipboard", false)]
    [TestCase("preview", true)]
    public async Task FileImport_UsesTheSameLayoutForMixedFilesOnEverySurface(string route, bool useElementSet)
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            $"mixed-import-{route}-{useElementSet}"
        );
        timeline.Options.Value = timeline.Options.Value with { Scale = 0.23f, Offset = System.Numerics.Vector2.Zero };
        Scene scene = editor.Scene;
        var frameSize = new Beutl.Media.PixelSize(640, 360);
        scene.FrameSize.Value = frameSize;
        MediaTime start = MediaTime.FromSeconds(2);
        editor.GetRequiredService<IEditorClock>().Seek(start);
        editor.Player.PreviewImage.Value ??= Ref<Bitmap>.Create(new Bitmap(frameSize.Width, frameSize.Height));

        var templateElement = new Element
        {
            Start = { Value = MediaTime.FromSeconds(20) },
            Length = { Value = MediaTime.FromSeconds(7) },
            ZIndex = { Value = 8 },
            Name = { Value = "Template card" },
        };
        templateElement.AddObject(
            new RectShape
            {
                Width = { Value = 120 },
                Height = { Value = 64 },
                Fill = { Value = new SolidColorBrush(0xFFF59E0B) },
                Transform = { Value = new TranslateTransform(20, -15) },
            }
        );
        ICoreSerializable template = templateElement;
        if (useElementSet)
        {
            var companion = new Element
            {
                Start = { Value = MediaTime.FromSeconds(22) },
                Length = { Value = MediaTime.FromSeconds(3) },
                ZIndex = { Value = 10 },
                Name = { Value = "Template companion" },
            };
            companion.AddObject(new RectShape());
            var set = new ElementSet();
            set.Elements.AddRange([templateElement, companion]);
            template = set;
        }

        string directory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        string captionFile = Path.Combine(directory, "captions.srt");
        File.WriteAllText(captionFile, "1\n00:00:05,000 --> 00:00:06,500\nImported subtitle\n");
        string audioFile = Path.Combine(directory, "music.wav");
        WriteSilentWave(audioFile, 3 * 44100);
        string unknown = Path.Combine(directory, "extra.json");
        File.WriteAllText(unknown, "{}");
        string[] paths =
        [
            WriteTemplateFile(editor, "2.JSON", template),
            WriteColorImage(directory, "10.png", SKColors.SteelBlue),
            captionFile,
            unknown,
            audioFile,
            WriteColorImage(directory, "1.png", SKColors.Teal),
        ];

        var decoder = new WaveDecoderInfo();
        TestShell.Decoders.Register(decoder);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);
        var timelineView = new TimelineTabView { DataContext = timeline };
        var player = new PlayerView { DataContext = editor.Player };
        var content = new Grid { RowDefinitions = new RowDefinitions("*,260"), Children = { player, timelineView } };
        Grid.SetRow(timelineView, 1);
        var window = new Window
        {
            Content = content,
            Width = 1050,
            Height = 720,
        };
        ObjectTemplateItem? savedCaptionTemplate = null;

        try
        {
            if (route == "clipboard")
                savedCaptionTemplate = await SaveTextTemplateAsync();
            window.Show();
            HeadlessTestHelpers.Render(3);
            bool preview = route.StartsWith("preview", StringComparison.Ordinal);
            bool fromStorage = route.EndsWith("-storage", StringComparison.Ordinal);
            var clock = editor.GetRequiredService<IEditorClock>();
            clock.Seek(start);
            var scenePoint = new AvaPoint(400, 130);
            Panel surface = preview
                ? player.FindControl<Panel>("framePanel")!
                : timelineView.FindControl<Panel>("TimelinePanel")!;
            var point = preview
                ? player.ViewportTransform!.ToPreview(scenePoint)
                : new AvaPoint(start.TimeToPixel(timeline.Options.Value.Scale), timeline.CalculateLayerTop(2) + 5);
            int layer = preview ? 0 : timeline.ToLayerNumber(point.Y);
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;
            using var transfer = new DataTransfer();
            StorageDragConsumption? consumption = null;
            if (fromStorage)
            {
                consumption = new StorageDragConsumption();
                transfer.Add(
                    DataTransferItem.Create(
                        StorageDragData.Format,
                        new StorageDragData("test", new object(), [], paths, () => true, _ => Task.FromResult(false))
                        {
                            Consumption = consumption,
                        }
                    )
                );
            }
            else
            {
                foreach (string path in paths)
                    transfer.Add(DataTransferItem.CreateFile(await GetStorageFile(window, path)));
            }

            if (route == "clipboard")
            {
                ClipboardHelper.OverrideClipboard = window.Clipboard;
                AppHelper.OverrideTopLevel = window;
                await window.Clipboard!.SetDataAsync(transfer);
                timeline.ClickedFrame = start;
                timeline.ClickedPosition = point;
                Task paste = timeline.Paste.ExecuteAsync();
                FAMenuFlyoutItem[] choices = await WaitForTemplateMenuAsync(window);
                Assert.That(choices.Select(item => item.Text), Does.Contain(savedCaptionTemplate!.Name.Value));
                HeadlessTestHelpers.Click(choices.Single(item => item.Text == Strings.Subtitle_DefaultTemplate));
                await paste.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else
            {
                var args = new DragEventArgs(
                    DragDrop.DropEvent,
                    transfer,
                    preview ? player.image : surface,
                    point,
                    KeyModifiers.None
                );
                surface.RaiseEvent(args);
                Assert.That(args.Handled, Is.True);
                if (consumption is not null)
                    await consumption.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                else
                    await HeadlessTestHelpers.WaitUntilAsync(() => scrolls.Count != 0 || notifications.All.Count != 0);
            }

            Assert.That(notifications.All, Is.Empty);
            Assert.That(scene.Children, Has.Count.EqualTo(useElementSet ? 6 : 5));
            Element first = scene.Children.Single(element => element.Name.Value == "1.png");
            Element middle = scene.Children.Single(element => element.Name.Value == "Template card");
            Element last = scene.Children.Single(element => element.Name.Value == "10.png");
            Element audio = scene.Children.Single(element => element.Name.Value == "music.wav");
            Element subtitle = scene.Children.Single(element =>
                element.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any()
            );
            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.Start.Value, Is.EqualTo(start));
                Assert.That(middle.Start.Value, Is.EqualTo(first.Range.End));
                Assert.That(middle.Length.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
                Assert.That(last.Start.Value, Is.EqualTo(middle.Range.End));
                Assert.That(
                    new[] { first, middle, last }.Select(element => element.ZIndex.Value),
                    Is.All.EqualTo(layer)
                );
                Assert.That(audio.Start.Value, Is.EqualTo(start));
                Assert.That(audio.ZIndex.Value, Is.EqualTo(layer + (useElementSet ? 3 : 1)));
                Assert.That(subtitle.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
                Assert.That(subtitle.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
                Assert.That(subtitle.ZIndex.Value, Is.EqualTo(audio.ZIndex.Value + 1));
                Assert.That(scrolls, Is.EqualTo(new[] { (subtitle.Range, subtitle.ZIndex.Value) }));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));

                foreach (Element item in new[] { first, last })
                {
                    var image = item.Objects.OfType<SourceImage>().Single();
                    var offset = ((TransformGroup)image.Transform.Value!)
                        .Children.OfType<TranslateTransform>()
                        .Single();
                    Assert.That(offset.X.Value, Is.EqualTo(preview ? 80 : 0).Within(0.01));
                    Assert.That(offset.Y.Value, Is.EqualTo(preview ? -50 : 0).Within(0.01));
                }
                var templateOffset = (TranslateTransform)middle.Objects.OfType<RectShape>().Single().Transform.Value!;
                Assert.That(templateOffset.X.Value, Is.EqualTo(20));
                Assert.That(templateOffset.Y.Value, Is.EqualTo(-15));
                if (useElementSet)
                {
                    Element companion = scene.Children.Single(element => element.Name.Value == "Template companion");
                    Assert.That(companion.ZIndex.Value, Is.EqualTo(layer + 2));
                    Assert.That(companion.Start.Value, Is.EqualTo(middle.Start.Value + MediaTime.FromSeconds(2)));
                }
                if (fromStorage)
                {
                    string resource = first.Objects.OfType<SourceImage>().Single().Source.Value!.Uri.LocalPath;
                    Assert.That(resource, Does.StartWith(Path.Combine(directory, "resources", "storage")));
                    Assert.That(File.Exists(resource), Is.True);
                }
            }

            if (HeadlessCapture.IsRequested && !useElementSet)
            {
                Ref<Bitmap>? previousFrame = editor.Player.PreviewImage.Value;
                clock.Seek(MediaTime.FromSeconds(5.5));
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                    editor.Player.PreviewImage.Value is { } currentFrame
                    && !ReferenceEquals(currentFrame, previousFrame)
                );
                HeadlessTestHelpers.Render(4);
                HeadlessCapture.SaveIfRequested(window, nameof(ElementAddEntryPointTests), $"mixed-files-{route}");
            }
            Assert.That(editor.HistoryManager.Undo(), Is.True);
            Assert.That(scene.Children, Is.Empty);
        }
        finally
        {
            ClipboardHelper.OverrideClipboard = null;
            AppHelper.OverrideTopLevel = null;
            window.Close();
            HeadlessTestHelpers.Settle();
            if (savedCaptionTemplate is not null)
                RemoveTemplate(savedCaptionTemplate);
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task FileImport_MovedTemplateLeavesTheWholeAudioTrackOnAFreeLayer()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("file-import-moved-template");
        MediaTime start = MediaTime.FromSeconds(2);
        MediaTime second = MediaTime.FromSeconds(1);
        Assert.That(
            (
                await TestShell.AddElementAsync(
                    editor,
                    () => new RectShape(),
                    MediaTime.Zero,
                    start + MediaTime.FromSeconds(0.1),
                    0
                )
            ).IsSuccess,
            Is.True
        );
        Assert.That(
            (
                await TestShell.AddElementAsync(
                    editor,
                    () => new RectShape(),
                    start + MediaTime.FromSeconds(1.5),
                    second,
                    2
                )
            ).IsSuccess,
            Is.True
        );

        var set = new ElementSet();
        set.Elements.Add(new Element { Length = { Value = second } });
        set.Elements.Add(new Element { Start = { Value = second }, Length = { Value = second } });
        string template = WriteTemplateFile(editor, "template.json", set);
        string firstSound = Path.ChangeExtension(template, ".wav");
        string secondSound = Path.Combine(Path.GetDirectoryName(template)!, "track2.wav");
        WriteSilentWave(firstSound, 44100);
        WriteSilentWave(secondSound, 44100);
        var decoder = new WaveDecoderInfo();
        TestShell.Decoders.Register(decoder);
        try
        {
            var importer = editor.GetRequiredService<SceneFileImporter>();
            SceneFileImportResult? import = await importer.AddAsync(
                editor.Scene,
                [template, firstSound, secondSound],
                start,
                0
            );
            Assert.That(import?.AddResult.IsSuccess, Is.True);
            ElementAddItemResult templateResult = import!.AddResult.Items[0];
            Element[] audio = [.. import.AddResult.Items.Skip(1).Select(item => item.PrimaryElement)];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(templateResult.PrimaryElement.Start.Value, Is.GreaterThan(start));
                Assert.That(templateResult.Elements.Select(element => element.ZIndex.Value), Is.All.EqualTo(1));
                Assert.That(audio.Select(element => element.ZIndex.Value), Is.EqualTo(new[] { 3, 3 }));
                Assert.That(audio.Select(element => element.Start.Value), Is.EqualTo(new[] { start, start + second }));
                Assert.That(audio.Select(element => element.Length.Value), Is.All.EqualTo(second));
            }
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
        }
    }

    private static string WriteColorImage(string directory, string fileName, SKColor color)
    {
        string path = Path.Combine(directory, fileName);
        using var bitmap = new SKBitmap(180, 100);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using SKData png = image.Encode(SKEncodedImageFormat.Png, 100);
        using FileStream output = File.Create(path);
        png.SaveTo(output);
        return path;
    }

    // Background music in a .webm or .mp4 runs under the pictures like any other sound.
    [AvaloniaTest]
    public async Task TimelineView_SeveralFilesDrop_TreatsAContainerHoldingOnlySoundAsSound()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-sound-in-video-container-drop"
        );
        var decoder = new SoundInVideoContainerDecoder();
        TestShell.Decoders.Register(decoder);
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel timelinePanel = view.FindControl<Panel>("TimelinePanel")!;
            string music = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "2.wav");
            WriteSilentWave(music, 4410);
            using IStorageFile first = await GetStorageFile(window, CreatePngFile(editor, "1.png"));
            using IStorageFile second = await GetStorageFile(window, music);
            using IStorageFile third = await GetStorageFile(window, CreatePngFile(editor, "3.png"));
            using var transfer = new DataTransfer();
            foreach (IStorageFile file in new[] { first, second, third })
                transfer.Add(DataTransferItem.CreateFile(file));
            var dropPoint = new AvaPoint(180, timeline.CalculateLayerTop(3) + 5);
            int layer = timeline.ToLayerNumber(dropPoint.Y);
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, timelinePanel, dropPoint, KeyModifiers.None);

            await RaiseDropAndWaitForElement(editor.Scene, timelinePanel, args);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.UndoCount > undoCount);
            HeadlessTestHelpers.Settle();

            MediaTime frame = timeline.ClickedFrame;
            Element[] pictures =
            [
                .. editor
                    .Scene.Children.Where(child => child.Objects.OfType<SourceImage>().Any())
                    .OrderBy(child => child.Start.Value),
            ];
            Element sound = editor.Scene.Children.Single(child => child.Objects.OfType<SourceSound>().Any());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    pictures.Select(p => p.Start.Value),
                    Is.EqualTo(new[] { frame, frame + MediaTime.FromSeconds(5) })
                );
                Assert.That(pictures.Select(p => p.ZIndex.Value), Is.All.EqualTo(layer));
                Assert.That(sound.Start.Value, Is.EqualTo(frame));
                Assert.That(sound.ZIndex.Value, Is.EqualTo(layer + 1));
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            TestShell.Decoders.Unregister(decoder);
        }
    }

    // Lists sound files as videos as well, which is what FFmpeg does with the containers that can hold either.
    private sealed class SoundInVideoContainerDecoder : IDecoderInfo
    {
        private readonly WaveDecoderInfo _wave = new();

        public string Name => "Sound in a video container";

        public MediaReader? Open(string file, MediaOptions options) => _wave.Open(file, options);

        public IEnumerable<string> VideoExtensions() => _wave.AudioExtensions();

        public IEnumerable<string> AudioExtensions() => _wave.AudioExtensions();
    }

    [AvaloniaTest]
    public async Task TimelineView_SubtitleFileDrop_AddsOneTextClipPerCueAboveTheScene()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene("timeline-subtitle-drop");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel timelinePanel = view.FindControl<Panel>("TimelinePanel")!;
            string directory = Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!;
            await timeline.AddElementWithResultAsync(
                new ElementDescription(
                    MediaTime.Zero,
                    MediaTime.FromSeconds(1),
                    2,
                    new ElementSource.EngineObject(() => new RectShape())
                )
            );
            HeadlessTestHelpers.Settle();
            string path = Path.Combine(directory, "movie.srt");
            File.WriteAllText(
                path,
                "1\n00:00:01,000 --> 00:00:02,500\nHello\n\n2\n00:00:03,000 --> 00:00:04,000\nWorld\n"
            );
            using IStorageFile file = await GetStorageFile(window, path);
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(file));
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;
            var args = new DragEventArgs(
                DragDrop.DropEvent,
                transfer,
                timelinePanel,
                new AvaPoint(500, 5),
                KeyModifiers.None
            );

            timelinePanel.RaiseEvent(args);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.UndoCount > undoCount);
            HeadlessTestHelpers.Settle();
            HeadlessCapture.SaveIfRequested(window, nameof(ElementAddEntryPointTests), "subtitle-drop");

            Element[] captions =
            [
                .. editor
                    .Scene.Children.Where(child => child.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any())
                    .OrderBy(child => child.Start.Value),
            ];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(
                    captions.Select(c => c.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Single().Text.Value),
                    Is.EqualTo(new[] { "Hello", "World" })
                );
                Assert.That(
                    captions.Select(c => c.Range),
                    Is.EqualTo(
                        new[]
                        {
                            new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1.5)),
                            new TimeRange(MediaTime.FromSeconds(3), MediaTime.FromSeconds(1)),
                        }
                    )
                );
                Assert.That(captions.Select(c => c.ZIndex.Value), Is.All.EqualTo(3));
                Assert.That(captions.Select(c => c.Name.Value), Is.All.EqualTo("movie"));
                Assert.That(notifications.All, Is.Empty);
            }

            Assert.That(editor.HistoryManager.Undo(), Is.True);
            Assert.That(
                editor.Scene.Children.Where(child => child.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any()),
                Is.Empty
            );
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task TimelineView_BrowserDownloadDrop_WaitsForTheFileAndAddsIt()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-browser-download-drop"
        );
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel timelinePanel = view.FindControl<Panel>("TimelinePanel")!;
            string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "downloaded.srt");
            File.WriteAllText(path, "1\n00:00:01,000 --> 00:00:02,500\nHello\n");

            var file = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var download = new BrowserDownloadDragData(
                "downloaded.srt",
                "https://files.example/downloaded.srt",
                file.Task
            );
            using var transfer = new DataTransfer();
            DataTransferItem item = DataTransferItem.CreateText(download.SourceUrl);
            item.Set(BrowserDownloadDragData.Format, download);
            transfer.Add(item);
            var args = new DragEventArgs(
                DragDrop.DropEvent,
                transfer,
                timelinePanel,
                new AvaPoint(500, 5),
                KeyModifiers.None
            );
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;

            timelinePanel.RaiseEvent(args);
            Assert.That(args.Handled, Is.True, "the drop is taken before the file exists");
            file.SetResult(path);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.UndoCount > undoCount);
            HeadlessTestHelpers.Settle();

            Element caption = editor.Scene.Children.Single(child =>
                child.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any()
            );
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    caption.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Single().Text.Value,
                    Is.EqualTo("Hello")
                );
                Assert.That(caption.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
                Assert.That(caption.Range.Duration, Is.EqualTo(MediaTime.FromSeconds(1.5)));
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task TimelineView_SubtitleFile_KeepsTheTimesOfCuesThatOverlap()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-subtitle-overlap"
        );
        string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "overlap.srt");
        File.WriteAllText(
            path,
            """
            1
            00:00:01,000 --> 00:00:03,000
            first

            2
            00:00:02,000 --> 00:00:04,000
            second

            3
            00:00:03,500 --> 00:00:05,000
            third

            """
        );

        await AddCaptionFilesAsync(timeline, path);

        Element[] clips = [.. editor.Scene.Children.OrderBy(child => child.Start.Value)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                clips.Select(clip => clip.Range),
                Is.EqualTo(
                    new[]
                    {
                        new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2)),
                        new TimeRange(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2)),
                        new TimeRange(MediaTime.FromSeconds(3.5), MediaTime.FromSeconds(1.5)),
                    }
                )
            );
            Assert.That(
                clips.Select(clip => clip.ZIndex.Value),
                Is.EqualTo(new[] { 0, 1, 0 }),
                "The third starts after the first ends, so it can share its layer."
            );
        }
    }

    // The clips in the scene push the dropped picture off its layer, and it must not land where the subtitles go.
    [AvaloniaTest]
    public async Task TimelineView_SubtitleFile_KeepsItsTimesWhenWhatIsDroppedWithItIsPushedUp()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-subtitle-displaced"
        );
        for (int layer = 0; layer < 3; layer++)
        {
            await timeline.AddElementWithResultAsync(
                new ElementDescription(
                    MediaTime.Zero,
                    MediaTime.FromSeconds(10),
                    layer,
                    new ElementSource.EngineObject(() => new RectShape())
                )
            );
        }

        string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "pushed.srt");
        File.WriteAllText(path, "1\n00:00:05,000 --> 00:00:08,000\nsubtitle\n");
        var picture = new ElementDescription(
            MediaTime.FromSeconds(1),
            MediaTime.FromSeconds(5),
            0,
            new ElementSource.EngineObject(() => new RectShape())
        );

        await AddCaptionFilesAsync(timeline, [path], [picture]);

        Element text = editor.Scene.Children.Single(child =>
            child.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any()
        );
        using (Assert.EnterMultipleScope())
        {
            Assert.That(text.Range, Is.EqualTo(new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(3))));
            Assert.That(
                text.ZIndex.Value,
                Is.GreaterThan(editor.Scene.Children.Where(child => child != text).Max(child => child.ZIndex.Value)),
                "Subtitles stay above the picture they were dropped with."
            );
        }
    }

    // Two cues that overlap need two layers, and the second must not take the locked one and refuse the file.
    [AvaloniaTest]
    public async Task TimelineView_SubtitleFile_GoesAroundALockedEmptyLayer()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene("timeline-subtitle-locked");
        await timeline.AddElementWithResultAsync(
            new ElementDescription(
                MediaTime.Zero,
                MediaTime.FromSeconds(10),
                0,
                new ElementSource.EngineObject(() => new RectShape())
            )
        );
        editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsLocked = { Value = true } });
        string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "overlap.srt");
        File.WriteAllText(
            path,
            "1\n00:00:01,000 --> 00:00:03,000\nfirst\n\n2\n00:00:02,000 --> 00:00:04,000\nsecond\n"
        );

        await AddCaptionFilesAsync(timeline, path);

        Element[] texts =
        [
            .. editor
                .Scene.Children.Where(child => child.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any())
                .OrderBy(child => child.Start.Value),
        ];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(texts.Select(text => text.ZIndex.Value), Is.EqualTo(new[] { 1, 3 }));
            Assert.That(
                texts.Select(text => text.Range),
                Is.EqualTo(
                    new[]
                    {
                        new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2)),
                        new TimeRange(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2)),
                    }
                )
            );
        }
    }

    // The picture skips the locked layers to find a free one, and the subtitle must not meet it there and lose time.
    [AvaloniaTest]
    public async Task TimelineView_SubtitleFile_KeepsItsTimesAboveAPictureThatSkippedLockedLayers()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-subtitle-locked-pushed"
        );
        await timeline.AddElementWithResultAsync(
            new ElementDescription(
                MediaTime.Zero,
                MediaTime.FromSeconds(10),
                0,
                new ElementSource.EngineObject(() => new RectShape())
            )
        );
        for (int layer = 1; layer <= 3; layer++)
        {
            editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = layer }, IsLocked = { Value = true } });
        }

        string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "above.srt");
        File.WriteAllText(path, "1\n00:00:05,000 --> 00:00:08,000\nsubtitle\n");
        var picture = new ElementDescription(
            MediaTime.FromSeconds(1),
            MediaTime.FromSeconds(5),
            0,
            new ElementSource.EngineObject(() => new RectShape())
        );

        await AddCaptionFilesAsync(timeline, [path], [picture]);

        Element text = editor.Scene.Children.Single(child =>
            child.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any()
        );
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                editor.Scene.Children.Where(child => child != text).Max(child => child.ZIndex.Value),
                Is.EqualTo(4),
                "The picture goes to the first free unlocked layer."
            );
            Assert.That(text.ZIndex.Value, Is.EqualTo(5));
            Assert.That(text.Range, Is.EqualTo(new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(3))));
        }
    }

    // Reserving room for what the others could be pushed to left dozens of empty layers under the subtitles.
    [AvaloniaTest]
    public async Task TimelineView_SubtitleFile_GoesDirectlyAboveWhatWasDroppedWithIt()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene("timeline-subtitle-no-gap");
        await timeline.AddElementWithResultAsync(
            new ElementDescription(
                MediaTime.Zero,
                MediaTime.FromSeconds(5),
                0,
                new ElementSource.EngineObject(() => new RectShape())
            )
        );
        string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "pictures.srt");
        File.WriteAllText(path, "1\n00:00:01,000 --> 00:00:02,000\nsubtitle\n");
        ElementDescription[] pictures =
        [
            .. Enumerable
                .Range(0, 10)
                .Select(index => new ElementDescription(
                    MediaTime.FromSeconds(10 + index),
                    MediaTime.FromSeconds(1),
                    0,
                    new ElementSource.EngineObject(() => new RectShape())
                )),
        ];

        await AddCaptionFilesAsync(timeline, [path], pictures);

        Element text = editor.Scene.Children.Single(child =>
            child.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any()
        );
        Assert.That(text.ZIndex.Value, Is.EqualTo(1));
    }

    // One unreadable file is said to be so, and need not cost the user the others.
    [AvaloniaTest]
    public async Task TimelineView_SubtitleFileThatCannotBeRead_LeavesTheRestOfTheDrop()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene("timeline-subtitle-mixed");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        string directory = Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!;
        string broken = Path.Combine(directory, "broken.srt");
        string missing = Path.Combine(directory, "missing.srt");
        string good = Path.Combine(directory, "good.srt");
        File.WriteAllText(broken, "this is not a subtitle file");
        File.WriteAllText(good, "1\n00:00:01,000 --> 00:00:02,000\ngood\n");

        await AddCaptionFilesAsync(timeline, [broken, missing, good], []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                editor.Scene.Children.Single().Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Single().Text.Value,
                Is.EqualTo("good")
            );
            Assert.That(notifications.All.Select(item => item.Message), Has.Exactly(1).Contain("broken.srt"));
            Assert.That(notifications.All.Select(item => item.Message), Has.Exactly(1).Contain("missing.srt"));
        }
    }

    [AvaloniaTest]
    public async Task TimelineView_DroppingSeveralFiles_TakesThemAllBackInOneUndo()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene("timeline-subtitle-undo");
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel timelinePanel = view.FindControl<Panel>("TimelinePanel")!;
            string directory = Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!;
            string first = Path.Combine(directory, "first.srt");
            string second = Path.Combine(directory, "second.srt");
            File.WriteAllText(first, "1\n00:00:01,000 --> 00:00:02,000\nfirst\n");
            File.WriteAllText(second, "1\n00:00:01,000 --> 00:00:02,000\nsecond\n");
            string sound = Path.Combine(directory, "sound.wav");
            WriteSilentWave(sound, 48000);
            using IStorageFile firstFile = await GetStorageFile(window, first);
            using IStorageFile secondFile = await GetStorageFile(window, second);
            using IStorageFile soundFile = await GetStorageFile(window, sound);
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(firstFile));
            transfer.Add(DataTransferItem.CreateFile(secondFile));
            transfer.Add(DataTransferItem.CreateFile(soundFile));
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;

            timelinePanel.RaiseEvent(
                new DragEventArgs(DragDrop.DropEvent, transfer, timelinePanel, new AvaPoint(500, 5), KeyModifiers.None)
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.UndoCount > undoCount);
            HeadlessTestHelpers.Settle();

            Element[] texts =
            [
                .. editor.Scene.Children.Where(child => child.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any()),
            ];
            Element[] sounds =
            [
                .. editor.Scene.Children.Where(child => !child.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any()),
            ];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
                Assert.That(texts, Has.Length.EqualTo(2));
                Assert.That(sounds, Is.Not.Empty);
                Assert.That(texts.Select(text => text.ZIndex.Value).Distinct().Count(), Is.EqualTo(2));
                Assert.That(
                    texts.Min(text => text.ZIndex.Value),
                    Is.GreaterThan(sounds.Max(item => item.ZIndex.Value))
                );
            }

            Assert.That(editor.HistoryManager.Undo(), Is.True);
            Assert.That(editor.Scene.Children, Is.Empty);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task TimelineView_SubtitleFileWithoutCues_SaysSoAndAddsNothing()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene("timeline-subtitle-empty");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "broken.srt");
        File.WriteAllText(path, "this is not a subtitle file");

        await AddCaptionFilesAsync(timeline, path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(notifications.All.Single().Message, Does.Contain("broken.srt"));
        }
    }

    [AvaloniaTest]
    public async Task TimelineView_SubtitleFile_KeepsShortCuesShowsTheFirstAndWarnsOfSkippedOnes()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene("timeline-subtitle-short");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "short.srt");
        File.WriteAllText(path, "1\n00:00:03,000 --> 00:00:03,200\nshort\n\n2\nnot a time\nskipped\n");
        (TimeRange Range, int ZIndex)? shown = null;
        using IDisposable subscription = timeline.ScrollTo.Subscribe(value => shown = value);
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            await RaiseFileDropAsync(window, view, path);
            await HeadlessTestHelpers.WaitUntilAsync(() => shown is not null && notifications.All.Count > 0);

            Element clip = editor.Scene.Children.Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(clip.Start.Value.ToSeconds(), Is.EqualTo(3).Within(0.001));
                Assert.That(clip.Length.Value.ToSeconds(), Is.EqualTo(0.2).Within(0.001));
                Assert.That(shown, Is.EqualTo((clip.Range, clip.ZIndex.Value)));
                Assert.That(notifications.All.Single().Message, Does.Contain("short.srt"));
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [Test]
    public void Subtitle_files_are_read_in_UTF16()
    {
        const string Srt = "1\n00:00:01,000 --> 00:00:02,000\nこんにちは\n";
        byte[] utf16 = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(Srt)];
        CaptionDocumentSerializer serializer = CreateCaptionSerializer();

        Assert.That(serializer.ImportFile(utf16, CaptionFormats.Srt).Document![0].Text, Is.EqualTo("こんにちは"));
    }

    private static CaptionDocumentSerializer CreateCaptionSerializer() =>
        CaptionCatalog
            .ComposeWithDefaultElementFactory(
                "Default",
                [],
                new DefaultTextCaptionElementFactory(Beutl.Media.FontFamily.Default)
            )
            .Serializer;

    // Windows' code page wins over a regional format that disagrees with it. Other systems have only the locale.
    [Test]
    public void Subtitle_files_are_read_in_the_systems_legacy_code_page()
    {
        Encoding? system = CodePagesEncodingProvider.Instance.GetEncoding(0);
        (string culture, string text) = system?.CodePage switch
        {
            null => ("ja-JP", "こんにちは"),
            932 => ("en-US", "こんにちは"),
            1252 => ("ja-JP", "café"),
            _ => (string.Empty, string.Empty),
        };
        Assume.That(culture, Is.Not.Empty, "Needs a text that only the system's code page reads back.");
        Encoding legacy = system ?? CodePagesEncodingProvider.Instance.GetEncoding(932)!;
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            byte[] bytes = legacy.GetBytes($"1\n00:00:01,000 --> 00:00:02,000\n{text}\n");
            CaptionDocumentSerializer serializer = CreateCaptionSerializer();

            Assert.That(serializer.ImportFile(bytes, CaptionFormats.Srt).Document![0].Text, Is.EqualTo(text));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // One click on a template is all a drop needs, and the next drop offers that template under the pointer.
    [AvaloniaTest]
    public async Task TimelineView_SubtitleFileDrop_OneClickOnATemplateAddsTheClipsAndItComesFirstNextTime()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-subtitle-template"
        );
        ObjectTemplateItem saved = await SaveTextTemplateAsync();
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };
        bool overlayPopups = TestAppBuilder.HeadlessOptions.OverlayPopups;
        bool activated = false;

        try
        {
            // The desktop app opens a menu as a window of its own, which a small window does not push aside.
            TestAppBuilder.HeadlessOptions.OverlayPopups = false;
            window.Show();
            HeadlessTestHelpers.Render();
            string directory = Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!;
            string first = Path.Combine(directory, "first.srt");
            File.WriteAllText(
                first,
                "1\n00:00:01,000 --> 00:00:02,000\nHello\n\n2\n00:00:03,000 --> 00:00:04,000\nWorld\n"
            );
            string second = Path.Combine(directory, "second.srt");
            File.WriteAllText(second, "1\n00:00:06,000 --> 00:00:07,000\nAgain\n");
            string third = Path.Combine(directory, "third.srt");
            File.WriteAllText(third, "1\n00:00:09,000 --> 00:00:10,000\nOnce more\n");
            Beutl.Graphics.Shapes.TextBlock[] Texts() =>
                [
                    .. editor
                        .Scene.Children.OrderBy(child => child.Start.Value)
                        .SelectMany(child => child.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>()),
                ];
            window.Activated += (_, _) => activated = true;

            await RaiseFileDropAsync(window, view, first);
            FAMenuFlyoutItem[] firstOffer = await WaitForTemplateMenuAsync(window);
            string?[] firstNames = [.. firstOffer.Select(item => item.Text)];
            HeadlessTestHelpers.Click(firstOffer.Single(item => item.Text == saved.Name.Value));
            await HeadlessTestHelpers.WaitUntilAsync(() => Texts().Length == 2);

            // The click lands where the file was dropped, without the pointer moving.
            AvaPoint point = await RaiseFileDropAsync(window, view, second);
            FAMenuFlyoutItem[] secondOffer = await WaitForTemplateMenuAsync(window);
            string?[] secondNames = [.. secondOffer.Select(item => item.Text)];
            HeadlessTestHelpers.Click(secondOffer[0], secondOffer[0].PointToClient(window.PointToScreen(point)));
            await HeadlessTestHelpers.WaitUntilAsync(() => Texts().Length == 3);

            await RaiseFileDropAsync(window, view, third);
            await WaitForTemplateMenuAsync(window);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await HeadlessTestHelpers.WaitUntilAsync(() => Texts().Length == 4);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    Texts().Select(text => text.Text.Value),
                    Is.EqualTo(new[] { "Hello", "World", "Again", "Once more" })
                );
                Assert.That(Texts().Select(text => text.Size.Value), Is.All.EqualTo(123f));
                Assert.That(
                    firstNames,
                    Is.EqualTo(new[] { Strings.Subtitle_Template, Strings.Subtitle_DefaultTemplate, saved.Name.Value })
                );
                Assert.That(
                    secondNames,
                    Is.EqualTo(new[] { Strings.Subtitle_Template, saved.Name.Value, Strings.Subtitle_DefaultTemplate })
                );
                Assert.That(firstOffer[0].IsEffectivelyEnabled, Is.False);
                Assert.That(window.OpenedPopups, Is.Empty);
                Assert.That(activated, Is.True);
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            TestAppBuilder.HeadlessOptions.OverlayPopups = overlayPopups;
            RemoveTemplate(saved);
        }
    }

    [AvaloniaTest]
    public async Task TimelineView_SubtitleFileDrop_DismissingTheMenuAddsNothing()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-subtitle-dismiss"
        );
        ObjectTemplateItem saved = await SaveTextTemplateAsync();
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };
        bool overlayPopups = TestAppBuilder.HeadlessOptions.OverlayPopups;

        try
        {
            TestAppBuilder.HeadlessOptions.OverlayPopups = false;
            window.Show();
            HeadlessTestHelpers.Render();
            string directory = Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!;
            string captions = Path.Combine(directory, "movie.srt");
            File.WriteAllText(captions, "1\n00:00:01,000 --> 00:00:02,000\nHello\n");
            string image = CreatePngFile(editor, "beside.png");

            await RaiseFileDropAsync(window, view, captions, image);
            await WaitForTemplateMenuAsync(window);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            // Long enough for a drop that carried on to reach the scene.
            for (int attempt = 0; attempt < 20 && editor.Scene.Children.Count == 0; attempt++)
            {
                await Task.Delay(50);
                HeadlessTestHelpers.Settle();
            }

            Assert.That(window.OpenedPopups, Is.Empty);
            Assert.That(editor.Scene.Children, Is.Empty);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            TestAppBuilder.HeadlessOptions.OverlayPopups = overlayPopups;
            RemoveTemplate(saved);
        }
    }

    [AvaloniaTest]
    public async Task TimelineView_SubtitleFileDrop_AsksNothingWithOnlyTheDefaultLook()
    {
        await TestReset.ResetShellAsync();
        Assume.That(CaptionFileImport.GetTemplates(TestShell.Templates), Has.Count.EqualTo(1));
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "timeline-subtitle-default"
        );
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "movie.srt");
            File.WriteAllText(path, "1\n00:00:01,000 --> 00:00:02,000\nHello\n");

            await RaiseFileDropAsync(window, view, path);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.Scene.Children.Count == 1);

            Assert.That(window.OpenedPopups, Is.Empty);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static async Task<ObjectTemplateItem> SaveTextTemplateAsync()
    {
        var text = new Beutl.Graphics.Shapes.TextBlock();
        text.Size.Value = 123f;
        ObjectTemplateItem? saved = await TestShell.Templates.AddFromInstanceAsync(
            text,
            $"subtitle-look-{Guid.NewGuid():N}"
        );
        Assert.That(saved, Is.Not.Null);
        return saved!;
    }

    private static void RemoveTemplate(ObjectTemplateItem template)
    {
        File.Delete(template.FilePath!);
        TestShell.Templates.RefreshFromFileSystem();
    }

    // Drops at the middle of the timeline through the window, as the platform does.
    private static async Task<AvaPoint> RaiseFileDropAsync(Window window, TimelineTabView view, params string[] paths)
    {
        var transfer = new DataTransfer();
        foreach (string path in paths)
        {
            transfer.Add(DataTransferItem.CreateFile(await GetStorageFile(window, path)));
        }

        AvaPoint point = HeadlessTestHelpers.Center(view.FindControl<ScrollViewer>("ContentScroll")!, window);
        window.DragDrop(point, RawDragEventType.DragEnter, transfer, DragDropEffects.Copy);
        window.DragDrop(point, RawDragEventType.DragOver, transfer, DragDropEffects.Copy);
        window.DragDrop(point, RawDragEventType.Drop, transfer, DragDropEffects.Copy);
        return point;
    }

    private static async Task<FAMenuFlyoutItem[]> WaitForTemplateMenuAsync(Window window)
    {
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            window.OpenedPopups.Any(popup => popup.Child is FAMenuFlyoutPresenter)
        );
        HeadlessTestHelpers.Render(3);
        Control presenter = window.OpenedPopups.Single(popup => popup.Child is FAMenuFlyoutPresenter).Child!;
        return [.. presenter.GetVisualDescendants().OfType<FAMenuFlyoutItem>()];
    }

    private static void WriteSilentWave(string path, int frames)
    {
        int bytes = frames * 2 * sizeof(short);
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)1);
        writer.Write((ushort)2);
        writer.Write(44100);
        writer.Write(44100 * 2 * sizeof(short));
        writer.Write((ushort)(2 * sizeof(short)));
        writer.Write((ushort)16);
        writer.Write("data"u8);
        writer.Write(bytes);
        writer.Write(new byte[bytes]);
    }

    [AvaloniaTest]
    [TestCase(typeof(Scene3D))]
    [TestCase(typeof(DrawableGroup))]
    [TestCase(typeof(DrawableDecorator))]
    [TestCase(typeof(DrawableTimeController))]
    [TestCase(typeof(DrawableObject3D))]
    [TestCase(typeof(Extrusion3D))]
    [TestCase(typeof(SoundGroup))]
    [TestCase(typeof(PresetTransformFlowOperator))]
    public async Task PlayerView_FlowOperatorDrop_HoldsItsOwnContentAndPositionsDrawables(Type type)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("player-flow-operator-drop");
        MediaTime frame = MediaTime.FromSeconds(4);
        editor.Player.CurrentFrame.Value = frame;
        var frameSize = editor.Scene.FrameSize.Value;
        editor.Player.PreviewImage.Value = Ref<Bitmap>.Create(new Bitmap(frameSize.Width, frameSize.Height));
        var view = new PlayerView { DataContext = editor.Player };
        view.image.Width = frameSize.Width;
        view.image.Height = frameSize.Height;
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 600,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel framePanel = view.FindControl<Panel>("framePanel")!;
            var previewSize = new Avalonia.Size(frameSize.Width, frameSize.Height);
            view.image.Measure(previewSize);
            view.image.Arrange(new Avalonia.Rect(previewSize));
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(type)));
            var dropPoint = new AvaPoint(frameSize.Width / 2.0 + 30, frameSize.Height / 2.0 - 40);
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, view.image, dropPoint, KeyModifiers.None);

            Element element = await RaiseDropAndWaitForElement(editor.Scene, framePanel, args);
            HeadlessTestHelpers.Settle();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(element.Start.Value, Is.EqualTo(frame));
                Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
                Assert.That(element.ZIndex.Value, Is.Zero);
                AssertFlowOperatorElement(element, type, portalCount: type == typeof(Scene3D) ? 1 : 0);

                if (type == typeof(Scene3D))
                {
                    Assert.That(editor.Scene.Children, Has.Count.EqualTo(2));
                    Element cubeElement = editor.Scene.Children.Single(item => item.Objects.OfType<Cube3D>().Any());
                    Assert.That(cubeElement.ZIndex.Value, Is.EqualTo(element.ZIndex.Value + 1));
                }
                else
                {
                    Assert.That(editor.Scene.Children, Is.EqualTo(new[] { element }));
                }

                if (element.Objects[1] is PresetTransformFlowOperator preset)
                {
                    var group = (TransformGroup)preset.Transform.Value!;
                    Assert.That(
                        group.Children.Select(child => child.GetType()),
                        Is.EqualTo(new[] { typeof(TranslateTransform), typeof(RotationTransform) })
                    );
                    var translate = (TranslateTransform)group.Children[0];
                    Assert.That(translate.X.Value, Is.EqualTo(30));
                    Assert.That(translate.Y.Value, Is.EqualTo(-40));
                    Assert.That(((RotationTransform)group.Children[1]).Rotation.Value, Is.EqualTo(30));
                }
                else if (element.Objects[1] is Drawable drawable)
                {
                    AssertCanonicalTransform(drawable, 30, -40);
                }
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task MainMenu_ImportMedia_RespectsEditorStateAfterChoosingSubtitleTemplate(bool suspendEditor)
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            $"menu-import-media-{suspendEditor}"
        );
        editor.CloseToolTab(timeline);
        MediaTime playhead = MediaTime.FromSeconds(4);
        editor.GetRequiredService<IEditorClock>().Seek(playhead);

        string imagePath = CreatePngFile(editor, "picture.png");
        string subtitlePath = Path.Combine(TestShell.ProjectRoot(editor), "subtitles.srt");
        await File.WriteAllTextAsync(subtitlePath, "1\n00:00:01,500 --> 00:00:02,500\nImported subtitle\n");
        var storage = new Mock<IStorageProvider>(MockBehavior.Strict);
        storage
            .Setup(provider => provider.OpenFilePickerAsync(It.IsAny<FilePickerOpenOptions>()))
            .ReturnsAsync(new[] { PickedFile(imagePath), PickedFile(subtitlePath) });

        var window = new Window { Width = 900, Height = 600 };
        TestStorageProviderFactory.SetProvider(window, storage.Object);
        var view = new MainView { DataContext = TestShell.MainViewModel };
        ObjectTemplateItem saved = await SaveTextTemplateAsync();
        try
        {
            // Attach MainView after Show to skip the application's startup work.
            window.Show();
            window.Content = view;
            HeadlessTestHelpers.Render();

            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;
            Task import = TestShell.MainViewModel.MenuBar.ImportMedia.ExecuteAsync();
            FAMenuFlyoutItem[] templates = await WaitForTemplateMenuAsync(window);
            FAMenuFlyoutItem template = templates.Single(item => item.Text == saved.Name.Value);
            bool templateClicked = false;
            template.Click += (_, _) => templateClicked = true;
            using IDisposable? suspension = suspendEditor ? TestShell.Editor.SuspendEditor(editor) : null;
            Assert.That(editor.IsEnabled.Value, Is.EqualTo(!suspendEditor));
            HeadlessTestHelpers.Click(template);
            await import.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(templateClicked, Is.True);
            storage.Verify(
                provider =>
                    provider.OpenFilePickerAsync(It.Is<FilePickerOpenOptions>(options => options.AllowMultiple)),
                Times.Once
            );
            if (suspendEditor)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(editor.Scene.Children, Is.Empty);
                    Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount));
                    Assert.That(editor.HistoryManager.HasPendingOperations, Is.False);
                }
                return;
            }

            Assert.That(editor.Scene.Children, Has.Count.EqualTo(2));
            Element image = editor.Scene.Children.Single(element => element.Objects.OfType<SourceImage>().Any());
            Element caption = editor.Scene.Children.Single(element =>
                element.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any()
            );
            var text = caption.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(image.Start.Value, Is.EqualTo(playhead));
                Assert.That(
                    caption.Range,
                    Is.EqualTo(new TimeRange(MediaTime.FromSeconds(1.5), MediaTime.FromSeconds(1)))
                );
                Assert.That(text.Text.Value, Is.EqualTo("Imported subtitle"));
                Assert.That(text.Size.Value, Is.EqualTo(123f));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
            }
        }
        finally
        {
            view.DataContext = null;
            window.Close();
            RemoveTemplate(saved);
            await TestReset.ResetShellAsync();
        }

        static IStorageFile PickedFile(string path)
        {
            var file = new Mock<IStorageFile>();
            file.SetupGet(item => item.Path).Returns(new Uri(path));
            return file.Object;
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task PlayerView_ImageFileDrop_RoutesThroughTimelineAndScrollsToAddedElement(bool fromStorage)
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene("player-file-drop");
        string imagePath = CreatePngFile(editor, "dropped-image.png");
        editor.Player.CurrentFrame.Value = MediaTime.FromSeconds(4);
        editor.Player.PreviewImage.Value = Ref<Bitmap>.Create(
            new Bitmap(editor.Scene.FrameSize.Value.Width, editor.Scene.FrameSize.Value.Height)
        );
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);
        var view = new PlayerView { DataContext = editor.Player };
        view.image.Width = editor.Scene.FrameSize.Value.Width;
        view.image.Height = editor.Scene.FrameSize.Value.Height;
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 600,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel framePanel = view.FindControl<Panel>("framePanel")!;
            Assert.That(framePanel, Is.Not.Null);
            var previewSize = new Avalonia.Size(
                editor.Scene.FrameSize.Value.Width,
                editor.Scene.FrameSize.Value.Height
            );
            view.image.Measure(previewSize);
            view.image.Arrange(new Avalonia.Rect(0, 0, previewSize.Width, previewSize.Height));
            Assert.That(view.image.Bounds.Width, Is.GreaterThan(0));
            Assert.That(view.image.Bounds.Height, Is.GreaterThan(0));
            using IStorageFile storageFile = await GetStorageFile(window, imagePath);
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(storageFile));
            var imageCenter = new AvaPoint(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2);
            if (fromStorage)
                transfer.Add(
                    DataTransferItem.Create(
                        StorageDragData.Format,
                        new StorageDragData(
                            "test",
                            new object(),
                            [],
                            [imagePath],
                            () => true,
                            _ => Task.FromResult(false)
                        )
                    )
                );
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, view.image, imageCenter, KeyModifiers.None);
            Element created = await RaiseDropAndWaitForElement(editor.Scene, framePanel, args);
            if (fromStorage)
                Assert.That(
                    Directory.GetFiles(
                        Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "resources", "storage"),
                        "*.png",
                        SearchOption.AllDirectories
                    ),
                    Has.Length.EqualTo(1)
                );
            HeadlessTestHelpers.Settle();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(created.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
                Assert.That(created.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
                Assert.That(created.ZIndex.Value, Is.Zero);
                Assert.That(created.Objects.OfType<SourceImage>().Count(), Is.EqualTo(1));
                Assert.That(scrolls, Has.Count.EqualTo(1));
                Assert.That(scrolls[0].Range, Is.EqualTo(created.Range));
                Assert.That(scrolls[0].ZIndex, Is.EqualTo(created.ZIndex.Value));
                Assert.That(notifications.All, Is.Empty);
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task PlayerView_BrowserDownloadDrop_WaitsForTheFileAndAddsIt()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "player-browser-download-drop"
        );
        string imagePath = CreatePngFile(editor, "downloaded-image.png");
        editor.Player.CurrentFrame.Value = MediaTime.FromSeconds(4);
        editor.Player.PreviewImage.Value = Ref<Bitmap>.Create(
            new Bitmap(editor.Scene.FrameSize.Value.Width, editor.Scene.FrameSize.Value.Height)
        );
        var view = new PlayerView { DataContext = editor.Player };
        view.image.Width = editor.Scene.FrameSize.Value.Width;
        view.image.Height = editor.Scene.FrameSize.Value.Height;
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 600,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel framePanel = view.FindControl<Panel>("framePanel")!;
            var previewSize = new Avalonia.Size(
                editor.Scene.FrameSize.Value.Width,
                editor.Scene.FrameSize.Value.Height
            );
            view.image.Measure(previewSize);
            view.image.Arrange(new Avalonia.Rect(0, 0, previewSize.Width, previewSize.Height));

            var file = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var download = new BrowserDownloadDragData(
                "downloaded-image.png",
                "https://files.example/downloaded-image.png",
                file.Task
            );
            using var transfer = new DataTransfer();
            DataTransferItem item = DataTransferItem.CreateText(download.SourceUrl);
            item.Set(BrowserDownloadDragData.Format, download);
            transfer.Add(item);
            var args = new DragEventArgs(
                DragDrop.DropEvent,
                transfer,
                view.image,
                new AvaPoint(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2),
                KeyModifiers.None
            );

            framePanel.RaiseEvent(args);
            Assert.That(args.Handled, Is.True, "the drop is taken before the file exists");
            file.SetResult(imagePath);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.Scene.Children.Count == 1);
            HeadlessTestHelpers.Settle();

            Element created = editor.Scene.Children.Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(created.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
                Assert.That(created.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
                Assert.That(created.Objects.OfType<SourceImage>().Count(), Is.EqualTo(1));
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task PlayerView_DropWithoutTimelineSurfacesLockedAndUnsupportedFailures()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "player-drop-without-timeline"
        );
        editor.CloseToolTab(timeline);
        Assert.That(editor.FindToolTab<TimelineTabViewModel>(), Is.Null);
        using (editor.HistoryManager.SuppressRecording())
        {
            editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsLocked = { Value = true } });
        }
        string imagePath = CreatePngFile(editor, "locked-image.png");
        string unsupportedPath = Path.Combine(
            Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!,
            "unsupported.drop-test"
        );
        await File.WriteAllTextAsync(unsupportedPath, "unsupported");
        editor.Player.CurrentFrame.Value = MediaTime.Zero;
        editor.Player.PreviewImage.Value = Ref<Bitmap>.Create(
            new Bitmap(editor.Scene.FrameSize.Value.Width, editor.Scene.FrameSize.Value.Height)
        );
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var view = new PlayerView { DataContext = editor.Player };
        view.image.Width = editor.Scene.FrameSize.Value.Width;
        view.image.Height = editor.Scene.FrameSize.Value.Height;
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 600,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel framePanel = view.FindControl<Panel>("framePanel")!;
            var previewSize = new Avalonia.Size(
                editor.Scene.FrameSize.Value.Width,
                editor.Scene.FrameSize.Value.Height
            );
            view.image.Measure(previewSize);
            view.image.Arrange(new Avalonia.Rect(0, 0, previewSize.Width, previewSize.Height));
            var imageCenter = new AvaPoint(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2);

            using IStorageFile lockedFile = await GetStorageFile(window, imagePath);
            using var lockedTransfer = new DataTransfer();
            lockedTransfer.Add(DataTransferItem.CreateFile(lockedFile));
            var lockedDrop = new DragEventArgs(
                DragDrop.DropEvent,
                lockedTransfer,
                view.image,
                imageCenter,
                KeyModifiers.None
            );
            framePanel.RaiseEvent(lockedDrop);
            await HeadlessTestHelpers.WaitUntilAsync(() => notifications.All.Count >= 1);

            editor.Scene.Layers.Single(layer => layer.ZIndex.Value == 0).IsLocked.Value = false;
            using IStorageFile unsupportedFile = await GetStorageFile(window, unsupportedPath);
            using var unsupportedTransfer = new DataTransfer();
            unsupportedTransfer.Add(DataTransferItem.CreateFile(unsupportedFile));
            var unsupportedDrop = new DragEventArgs(
                DragDrop.DropEvent,
                unsupportedTransfer,
                view.image,
                imageCenter,
                KeyModifiers.None
            );
            framePanel.RaiseEvent(unsupportedDrop);
            await HeadlessTestHelpers.WaitUntilAsync(() => notifications.All.Count >= 2);
            HeadlessTestHelpers.Settle();

            Notification[] shown = notifications.All.ToArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(lockedDrop.Handled, Is.True);
                Assert.That(unsupportedDrop.Handled, Is.True);
                Assert.That(editor.Scene.Children, Is.Empty);
                Assert.That(shown[0].Type, Is.EqualTo(NotificationType.Warning));
                Assert.That(shown[0].Title, Is.EqualTo(Strings.Lock));
                Assert.That(shown[0].Message, Is.EqualTo(Strings.LayerIsLocked));
                Assert.That(shown[1].Type, Is.EqualTo(NotificationType.Warning));
                Assert.That(shown[1].Title, Is.EqualTo(Strings.AddElement));
                Assert.That(shown[1].Message, Is.EqualTo(Strings.Unsupported));
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase("timeline", "locked")]
    [TestCase("timeline", "unsupported")]
    [TestCase("timeline", "partial")]
    [TestCase("player", "locked")]
    [TestCase("player", "unsupported")]
    [TestCase("player", "partial")]
    [TestCase("player-without-timeline", "locked")]
    [TestCase("player-without-timeline", "unsupported")]
    [TestCase("player-without-timeline", "partial")]
    public async Task StorageDropReleasesRejectedCopiesAndRetainsAcceptedResources(string target, string outcome)
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            $"storage-{target}-{outcome}"
        );
        string image = CreatePngFile(editor, "accepted.png");
        string unsupported = Path.ChangeExtension(image, ".drop-test");
        await File.WriteAllTextAsync(unsupported, "unsupported");
        if (outcome == "locked")
            editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsLocked = { Value = true } });
        if (target == "player-without-timeline")
            editor.CloseToolTab(timeline);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var view =
            target == "timeline"
                ? (Control)new TimelineTabView { DataContext = timeline }
                : new PlayerView { DataContext = editor.Player };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };
        try
        {
            if (view is PlayerView player)
            {
                editor.Player.PreviewImage.Value = Ref<Bitmap>.Create(
                    new Bitmap(editor.Scene.FrameSize.Value.Width, editor.Scene.FrameSize.Value.Height)
                );
                player.image.Width = editor.Scene.FrameSize.Value.Width;
                player.image.Height = editor.Scene.FrameSize.Value.Height;
            }
            window.Show();
            HeadlessTestHelpers.Render();
            Panel panel = view.FindControl<Panel>(target == "timeline" ? "TimelinePanel" : "framePanel")!;
            using var transfer = new DataTransfer();
            string[] sources =
                outcome == "partial" ? [image, unsupported] : [outcome == "locked" ? image : unsupported];
            var consumption = new StorageDragConsumption();
            transfer.Add(
                DataTransferItem.Create(
                    StorageDragData.Format,
                    new StorageDragData("test", new object(), [], sources, () => true, _ => Task.FromResult(false))
                    {
                        Consumption = consumption,
                    }
                )
            );
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, panel, new AvaPoint(10, 5), KeyModifiers.None);
            panel.RaiseEvent(args);
            await consumption.Completion.WaitAsync(TimeSpan.FromSeconds(5));

            string storage = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "resources", "storage");
            string[] copies = Directory.GetFiles(storage, "*", SearchOption.AllDirectories);
            Assert.That(args.Handled, Is.True);
            Assert.That(editor.Scene.Children, Has.Count.EqualTo(outcome == "partial" ? 1 : 0));
            Assert.That(notifications.All, Has.Count.EqualTo(outcome == "partial" ? 0 : 1));
            Assert.That(
                copies.Select(Path.GetFileName),
                Is.EqualTo(outcome == "partial" ? new[] { "accepted.png" } : Array.Empty<string>())
            );
            if (outcome != "partial")
                Assert.That(Directory.GetDirectories(storage), Is.Empty);
            Assert.That(sources.All(File.Exists), Is.True, "The original drag downloads remain untouched.");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task TimelineStorageDrop_UsesActualClipEndsAndCommitsAsOneBatch(bool companions, bool rejectOne)
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            $"storage-drop-layers-{companions}-{rejectOne}"
        );
        var handler = new LayeredFileSourceHandler(companions);
        await using var registration = PackageSourceHandlers.Register(
            editor.ExtensionProvider,
            handler,
            ElementSourceHandlerRegistrationMode.Replace
        );
        string[] sources = rejectOne
            ?
            [
                CreatePngFile(editor, "rejected.png"),
                CreatePngFile(editor, "first.png"),
                CreatePngFile(editor, "second.png"),
            ]
            : [CreatePngFile(editor, "first.png"), CreatePngFile(editor, "second.png")];
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel panel = view.FindControl<Panel>("TimelinePanel")!;
            using var transfer = new DataTransfer();
            var consumption = new StorageDragConsumption();
            transfer.Add(
                DataTransferItem.Create(
                    StorageDragData.Format,
                    new StorageDragData("test", new object(), [], sources, () => true, _ => Task.FromResult(false))
                    {
                        Consumption = consumption,
                    }
                )
            );
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, panel, new AvaPoint(180, 5), KeyModifiers.None);
            panel.RaiseEvent(args);
            await consumption.Completion.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(handler.RequestedLayers, Is.EqualTo(new[] { 0, 0 }));
            Assert.That(notifications.All, Has.Count.EqualTo(rejectOne ? 1 : 0));
            if (rejectOne)
            {
                string storage = Path.Combine(
                    Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!,
                    "resources",
                    "storage"
                );
                Assert.That(Directory.GetFileSystemEntries(storage), Is.Empty);
                Assert.That(editor.Scene.Children, Is.Empty);
            }
            else
            {
                Element[] primary = [.. editor.Scene.Children.Where(element => element.ZIndex.Value == 0)];
                Assert.That(primary, Has.Length.EqualTo(2));
                Assert.That(primary[0].Start.Value, Is.EqualTo(timeline.ClickedFrame));
                Assert.That(primary[1].Start.Value, Is.EqualTo(primary[0].Range.End));
                Assert.That(
                    editor.Scene.Children.Count(element => element.ZIndex.Value == 1),
                    Is.EqualTo(companions ? 2 : 0)
                );
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // From cloud storage as from the disk: one clip per cue, above what came with it. The text is in the clips by then,
    // so no copy of the file stays beside the scene.
    [AvaloniaTest]
    public async Task TimelineStorageDrop_SubtitleFile_AddsOneTextClipPerCueAndKeepsNoCopy()
    {
        await TestReset.ResetShellAsync();
        Assume.That(CaptionFileImport.GetTemplates(TestShell.Templates), Has.Count.EqualTo(1));
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene("storage-drop-subtitle");
        string directory = Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!;
        string subtitle = Path.Combine(directory, "movie.srt");
        File.WriteAllText(
            subtitle,
            "1\n00:00:01,000 --> 00:00:02,000\nfirst\n\n2\n00:00:03,000 --> 00:00:04,000\nsecond\n"
        );
        string picture = CreatePngFile(editor, "beside.png");
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel panel = view.FindControl<Panel>("TimelinePanel")!;
            using var transfer = new DataTransfer();
            transfer.Add(
                DataTransferItem.Create(
                    StorageDragData.Format,
                    new StorageDragData(
                        "test",
                        new object(),
                        [],
                        [subtitle, picture],
                        () => true,
                        _ => Task.FromResult(false)
                    )
                )
            );
            panel.RaiseEvent(
                new DragEventArgs(DragDrop.DropEvent, transfer, panel, new AvaPoint(10, 5), KeyModifiers.None)
            );
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.Scene.Children.Count == 3);
            string storage = Path.Combine(directory, "resources", "storage");
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                Directory.GetFiles(storage, "*.srt", SearchOption.AllDirectories).Length == 0
            );

            Element[] texts =
            [
                .. editor
                    .Scene.Children.Where(child => child.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any())
                    .OrderBy(child => child.Start.Value),
            ];
            Element image = editor.Scene.Children.Except(texts).Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    texts.Select(text => text.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Single().Text.Value),
                    Is.EqualTo(new[] { "first", "second" })
                );
                Assert.That(
                    texts.Select(text => text.Start.Value),
                    Is.EqualTo(new[] { MediaTime.FromSeconds(1), MediaTime.FromSeconds(3) })
                );
                Assert.That(texts.Min(text => text.ZIndex.Value), Is.GreaterThan(image.ZIndex.Value));
                Assert.That(
                    Directory.GetFiles(storage, "*", SearchOption.AllDirectories).Select(Path.GetFileName),
                    Is.EqualTo(new[] { "beside.png" })
                );
                Assert.That(File.Exists(subtitle), Is.True, "The original drag download remains untouched.");
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task TimelineStorageDrop_SubtitleFile_DismissingTheMenuAddsNothingAndKeepsNoCopies()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            "storage-drop-subtitle-dismiss"
        );
        ObjectTemplateItem saved = await SaveTextTemplateAsync();
        string directory = Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!;
        string subtitle = Path.Combine(directory, "movie.srt");
        File.WriteAllText(subtitle, "1\n00:00:01,000 --> 00:00:02,000\nHello\n");
        string picture = CreatePngFile(editor, "beside.png");
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 600,
        };
        bool overlayPopups = TestAppBuilder.HeadlessOptions.OverlayPopups;
        try
        {
            TestAppBuilder.HeadlessOptions.OverlayPopups = false;
            window.Show();
            HeadlessTestHelpers.Render();
            using var transfer = new DataTransfer();
            transfer.Add(
                DataTransferItem.Create(
                    StorageDragData.Format,
                    new StorageDragData(
                        "test",
                        new object(),
                        [],
                        [subtitle, picture],
                        () => true,
                        _ => Task.FromResult(false)
                    )
                )
            );
            AvaPoint point = HeadlessTestHelpers.Center(view.FindControl<ScrollViewer>("ContentScroll")!, window);
            window.DragDrop(point, RawDragEventType.DragEnter, transfer, DragDropEffects.Copy);
            window.DragDrop(point, RawDragEventType.DragOver, transfer, DragDropEffects.Copy);
            window.DragDrop(point, RawDragEventType.Drop, transfer, DragDropEffects.Copy);

            await WaitForTemplateMenuAsync(window);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            string storage = Path.Combine(directory, "resources", "storage");
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                !Directory.Exists(storage) || Directory.GetFiles(storage, "*", SearchOption.AllDirectories).Length == 0
            );

            Assert.That(editor.Scene.Children, Is.Empty);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            TestAppBuilder.HeadlessOptions.OverlayPopups = overlayPopups;
            RemoveTemplate(saved);
        }
    }

    [AvaloniaTest]
    [TestCase(false, "success", false)]
    [TestCase(true, "success", false)]
    [TestCase(false, "cancel", false)]
    [TestCase(true, "cancel", false)]
    [TestCase(false, "signout", false)]
    [TestCase(true, "signout", false)]
    [TestCase(false, "busy", false)]
    [TestCase(true, "busy", false)]
    [TestCase(false, "unsupported", false)]
    [TestCase(true, "unsupported", false)]
    [TestCase(false, "success", true)]
    [TestCase(true, "success", true)]
    [TestCase(false, "busy", true)]
    [TestCase(true, "busy", true)]
    public async Task StorageEditorDropsCleanStagingAfterSuccessOrRejection(
        bool playerTarget,
        string outcome,
        bool nativeReady
    )
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene(
            $"storage-pending-drop-{playerTarget}-{outcome}-{nativeReady}"
        );
        await using var scope = new CloudStorageIncrementalTests.StorageScope();
        await scope.LoadFirstAsync(
            CloudStorageTests.Response(name: outcome == "unsupported" ? "rejected.png" : "dropped.bin", fileSize: 8)
        );
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        await using var registration = PackageSourceHandlers.Register(
            editor.ExtensionProvider,
            new LayeredFileSourceHandler(false),
            ElementSourceHandlerRegistrationMode.Replace
        );
        var source = new CloudStorageView { DataContext = scope.ViewModel };
        Control target = playerTarget
            ? new PlayerView { DataContext = editor.Player }
            : new TimelineTabView { DataContext = timeline };
        editor.Player.CurrentFrame.Value = MediaTime.FromSeconds(4);
        if (target is PlayerView player)
        {
            editor.Player.PreviewImage.Value = Ref<Bitmap>.Create(
                new Bitmap(editor.Scene.FrameSize.Value.Width, editor.Scene.FrameSize.Value.Height)
            );
            player.image.Width = editor.Scene.FrameSize.Value.Width;
            player.image.Height = editor.Scene.FrameSize.Value.Height;
        }
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("300,*") };
        Grid.SetColumn(target, 1);
        layout.Children.Add(source);
        layout.Children.Add(target);
        var window = new Window
        {
            Content = layout,
            Width = 1200,
            Height = 700,
        };
        using var notifications = new NotificationCapture(TestShell.Notifications);
        string downloads = Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "storage", "downloads");
        string[] originalDownloads = Directory.Exists(downloads) ? Directory.GetDirectories(downloads) : [];
        using var reservation =
            outcome == "busy" ? TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation() : null;
        if (outcome == "busy")
            Assert.That(reservation, Is.Not.Null);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            var list = source.FindControl<ListBox>("StorageItems")!;
            AvaPoint start = list.ContainerFromIndex(1)!.TranslatePoint(new AvaPoint(20, 20), window)!.Value;
            Control surface = target is PlayerView preview
                ? preview.image
                : target.FindControl<Panel>("TimelinePanel")!;
            AvaPoint end = surface.TranslatePoint(new AvaPoint(80, 5), window)!.Value;
            MediaTime droppedFrame = default;
            void CaptureDropPosition()
            {
                droppedFrame = playerTarget ? editor.Player.CurrentFrame.Value : timeline.ClickedFrame;
                timeline.ClickedFrame = editor.Player.CurrentFrame.Value = MediaTime.FromSeconds(99);
            }
            source.DragStarter = (_, data) =>
            {
                Assert.That(nativeReady, Is.True, "A released pointer must not start a native drag.");
                surface.RaiseEvent(
                    new DragEventArgs(DragDrop.DropEvent, data, surface, new AvaPoint(80, 5), KeyModifiers.None)
                    {
                        DragEffects = DragDropEffects.Copy,
                    }
                );
                CaptureDropPosition();
                return Task.FromResult(DragDropEffects.Copy);
            };
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            await HeadlessTestHelpers.WaitUntilAsync(() => scope.Handler.Requests.Count == 2);
            if (!nativeReady)
            {
                window.MouseUp(end, MouseButton.Left);
                CaptureDropPosition();
            }
            Assert.That(
                scope.Handler.Requests[1].Token.IsCancellationRequested,
                Is.EqualTo(outcome == "busy" && !nativeReady)
            );
            Assert.That(editor.Scene.Children, Is.Empty);
            if (outcome == "cancel")
                scope.ViewModel.CancelTransfer.Execute();
            if (outcome == "signout")
                CloudStorageTests.SignIn(scope.Clients, null);
            scope.Handler.Requests[1].Complete("exported");
            string storage = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "resources", "storage");
            if (outcome == "success")
            {
                await HeadlessTestHelpers.WaitUntilAsync(() => editor.Scene.Children.Count == 1);
                Assert.That(editor.Scene.Children[0].Start.Value, Is.EqualTo(droppedFrame));
                Assert.That(
                    File.ReadAllText(Directory.GetFiles(storage, "*.bin", SearchOption.AllDirectories).Single()),
                    Is.EqualTo("exported")
                );
            }
            else
            {
                await HeadlessTestHelpers.WaitUntilAsync(() => !scope.ViewModel.IsTransferring.Value);
                if (outcome is "busy" or "unsupported")
                    await HeadlessTestHelpers.WaitUntilAsync(() => notifications.All.Count == 1);
                HeadlessTestHelpers.Settle();
                Assert.That(editor.Scene.Children, Is.Empty);
                Assert.That(
                    !Directory.Exists(storage) || !Directory.EnumerateFileSystemEntries(storage).Any(),
                    Is.True
                );
            }
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                !Directory.Exists(downloads) || !Directory.GetDirectories(downloads).Except(originalDownloads).Any()
            );
            Assert.That(notifications.All, Has.Count.EqualTo(outcome is "busy" or "unsupported" ? 1 : 0));
            Assert.That(scope.ViewModel.ActionError.Value, Is.Null);
        }
        finally
        {
            window.MouseUp(new AvaPoint(0, 0), MouseButton.Left);
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [Test]
    public async Task PlayerDropContainsEditorLifecycleCancellation()
    {
        var description = new ElementDescription(
            MediaTime.Zero,
            MediaTime.FromSeconds(1),
            0,
            new ElementSource.EngineObject(() => new RectShape())
        );

        foreach (
            Exception failure in new Exception[]
            {
                new OperationCanceledException(),
                new ObjectDisposedException("editor"),
            }
        )
        {
            ElementAddResult? result = await PlayerView.AddPlayerDropAsync(
                new FailingElementAdder(failure),
                description
            );
            Assert.That(result, Is.Null);
        }
    }

    [AvaloniaTest]
    public async Task PlayerDropThroughTimelineAwaitsAndContainsEditorLifecycleCancellation()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, _) = await OpenEditorForNewScene("player-timeline-drop-cancellation");
        EditorTabItem tab = TestShell.Editor.SelectedTabItem.Value!;
        var handler = new BlockingFileSourceHandler();
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        await using IAsyncDisposable registration = PackageSourceHandlers.Register(
            editor.ExtensionProvider,
            handler,
            ElementSourceHandlerRegistrationMode.Replace
        );
        var view = new PlayerView();
        var description = new ElementDescription(
            MediaTime.Zero,
            MediaTime.FromSeconds(1),
            0,
            new ElementSource.File("pending.png")
        );

        Task drop = view.AddElement(editor, description);
        await handler.PreflightStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(drop.IsCompleted, Is.False);

        await TestShell.Editor.CloseTabItem(tab);
        await drop.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(handler.MaterializationCalled, Is.False);
            Assert.That(editor.Scene, Is.Null);
        });
    }

    private static Task AddCaptionFilesAsync(TimelineTabViewModel timeline, string file) =>
        AddCaptionFilesAsync(timeline, [file], []);

    private static async Task AddCaptionFilesAsync(
        TimelineTabViewModel timeline,
        IReadOnlyList<string> files,
        IReadOnlyList<ElementDescription> others
    )
    {
        List<ElementDescription> descriptions = [.. others];
        await CaptionFileImport.AppendDescriptionsAsync(
            timeline.Scene,
            files,
            descriptions,
            CaptionPresentationDefaults.CreateDefaultText(Strings.Subtitle_DefaultTemplate),
            TestShell.Notifications,
            CancellationToken.None
        );
        if (descriptions.Count > 0)
            await timeline.AddElementsWithResultAsync(descriptions);
    }

    private static string CreateElementTemplateFile(EditViewModel editor, string fileName)
    {
        var source = new Element
        {
            Start = { Value = MediaTime.FromSeconds(20) },
            Length = { Value = MediaTime.FromSeconds(7) },
            ZIndex = { Value = 8 },
            Name = { Value = "Dropped template" },
        };
        source.AddObject(new RectShape());
        return WriteTemplateFile(editor, fileName, source);
    }

    private static string WriteTemplateFile(EditViewModel editor, string fileName, ICoreSerializable source)
    {
        ObjectTemplateItem template = ObjectTemplateItem.CreateFromInstance(source, "Drop template");
        string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, fileName);
        File.WriteAllText(
            path,
            ObjectTemplateItem.ToJson(template).ToJsonString(new JsonSerializerOptions { WriteIndented = true })
        );
        return path;
    }

    private static string CreatePngFile(EditViewModel editor, string fileName)
    {
        const string Png =
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
        string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, fileName);
        File.WriteAllBytes(path, Convert.FromBase64String(Png));
        return path;
    }

    private static async Task<IStorageFile> GetStorageFile(Window window, string path)
    {
        return await window.StorageProvider.TryGetFileFromPathAsync(path)
            ?? throw new InvalidOperationException($"The headless storage provider did not resolve '{path}'.");
    }

    private static async Task<Element> RaiseDropAndWaitForElement(Scene scene, Control target, DragEventArgs args)
    {
        var completion = new TaskCompletionSource<Element>(TaskCreationOptions.RunContinuationsAsynchronously);
        NotifyCollectionChangedEventHandler handler = (_, eventArgs) =>
        {
            if (
                eventArgs.Action != NotifyCollectionChangedAction.Add
                || eventArgs.NewItems?.OfType<Element>().FirstOrDefault() is not { } element
            )
            {
                return;
            }

            completion.TrySetResult(element);
        };
        scene.Children.CollectionChanged += handler;
        try
        {
            target.RaiseEvent(args);
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            scene.Children.CollectionChanged -= handler;
        }
    }

    private sealed class FailingElementAdder(Exception failure) : IElementAdder
    {
        public ValueTask<ElementAddResult> AddAsync(
            IReadOnlyList<ElementDescription> descriptions,
            CancellationToken cancellationToken
        ) => ValueTask.FromException<ElementAddResult>(failure);
    }

    private sealed class LayeredFileSourceHandler(bool companions) : IElementSourceHandler
    {
        public Type SourceType => typeof(ElementSource.File);

        public List<int> RequestedLayers { get; } = [];

        public ValueTask<ElementSourcePreflightResult> PreflightAsync(
            ElementSourcePreflightContext context,
            CancellationToken cancellationToken
        )
        {
            int layer = context.Description.Layer;
            RequestedLayers.Add(layer);
            if (Path.GetFileName(((ElementSource.File)context.Description.Source).FileName) == "rejected.png")
                return ValueTask.FromResult(
                    ElementSourcePreflightResult.Rejected(new UnsupportedElementSourceFailure(SourceType))
                );
            return ValueTask.FromResult(
                ElementSourcePreflightResult.Ready(new Preflight(), companions ? [layer, layer + 1] : [layer])
            );
        }

        public ValueTask<ElementSourceMaterializationResult> MaterializeAsync(
            ElementSourceMaterializationContext context,
            IElementSourcePreflight preflight,
            CancellationToken cancellationToken
        )
        {
            Element Create(int layer) =>
                new()
                {
                    Start = { Value = context.Description.Start },
                    Length = { Value = context.Description.Length!.Value },
                    ZIndex = { Value = layer },
                };
            int layer = context.Description.Layer;
            return ValueTask.FromResult(
                ElementSourceMaterializationResult.Materialized(
                    new ElementMaterialization(Create(layer), companions ? [Create(layer + 1)] : [])
                )
            );
        }

        private sealed class Preflight : IElementSourcePreflight
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingFileSourceHandler : IElementSourceHandler
    {
        public Type SourceType => typeof(ElementSource.File);

        public TaskCompletionSource PreflightStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool MaterializationCalled { get; private set; }

        public async ValueTask<ElementSourcePreflightResult> PreflightAsync(
            ElementSourcePreflightContext context,
            CancellationToken cancellationToken
        )
        {
            PreflightStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new AssertionException("Canceled preflight unexpectedly resumed.");
        }

        public ValueTask<ElementSourceMaterializationResult> MaterializeAsync(
            ElementSourceMaterializationContext context,
            IElementSourcePreflight preflight,
            CancellationToken cancellationToken
        )
        {
            MaterializationCalled = true;
            throw new AssertionException("Canceled preflight must not be materialized.");
        }
    }
}

internal sealed partial class PresetTransformFlowOperator : Drawable, IFlowOperator
{
    public PresetTransformFlowOperator()
    {
        ((TransformGroup)Transform.Value!).Children.Add(new RotationTransform(30));
    }

    public new partial class Resource
    {
        protected override Beutl.Graphics.Size MeasureCore(Beutl.Graphics.Size availableSize) =>
            Beutl.Graphics.Size.Empty;

        protected override void OnDraw(GraphicsContext2D context) { }
    }
}
