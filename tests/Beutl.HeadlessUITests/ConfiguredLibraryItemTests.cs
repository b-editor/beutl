using System.Collections.Specialized;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Animation.Easings;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.LibraryTab.Views.LibraryViews;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class ConfiguredLibraryItemTests
{
    private const string PinnedItemsKey = "LibraryService.PinnedItems";

    [AvaloniaTest]
    public async Task Library_tab_search_picker_and_pinning_include_configured_items_and_follow_replace_and_remove()
    {
        string savedPins = Preferences.Default.Get(PinnedItemsKey, "[]");
        Preferences.Default.Set(PinnedItemsKey, "[]");

        using var library = new LibraryService();
        library.Register<Blur>(KnownLibraryItemFormats.FilterEffect, "Built in blur");
        using var tab = new LibraryTabViewModel(TestShell.FontManager, library, TestShell.Configuration.EditorConfig);
        const string id = "Beutl.HeadlessUITests.Configured.Needle";
        const string firstId = "Beutl.HeadlessUITests.Configured.Needle";
        const string replacedName = "Needle preset two";
        var first = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.FilterEffect,
            typeof(Blur),
            "Needle preset",
            "First configured preset",
            firstId,
            () => new Blur { Sigma = { Value = new Beutl.Graphics.Size(12, 12) } }
        );
        try
        {
            await tab.Search("Needle", CancellationToken.None);
            Assert.That(tab.SearchResult, Is.Empty);

            LibraryItemRegistration registration = library.RegisterItems([first]);
            try
            {
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                    tab.SearchResult.Any(item => item.DisplayName == "Needle preset")
                );

                LibraryItemViewModel listed = tab.LibraryItems.Single(item => item.DisplayName == "Needle preset");
                Assert.Multiple(() =>
                {
                    Assert.That(listed.LibraryItemId, Is.EqualTo(id));
                    Assert.That(
                        listed.TryDragDrop().Any(binding => binding.Item2 == typeof(Blur)),
                        Is.True,
                        "A configured item is draggable like any other."
                    );
                    Assert.That(tab.AllItems, Has.Member(listed));
                    Assert.That(tab.SearchResult, Has.Member(listed));
                    Assert.That(tab.EffectSections.Last().Items.Select(tile => tile.Type), Does.Contain(typeof(Blur)));
                });
                using (DataTransfer? dragData = LibraryTreeDragHelper.CreateDragData(listed))
                {
                    Assert.Multiple(() =>
                    {
                        Assert.That(dragData, Is.Not.Null);
                        Assert.That(
                            dragData!.TryGetValue(BeutlDataFormats.FilterEffect),
                            Is.EqualTo(TypeFormat.ToString(typeof(Blur)))
                        );
                        Assert.That(dragData!.TryGetValue(BeutlDataFormats.LibraryItemId), Is.EqualTo(id));
                    });
                }

                var picker = new SelectLibraryItemDialogViewModel(
                    TestShell.FontManager,
                    library,
                    KnownLibraryItemFormats.FilterEffect,
                    typeof(FilterEffect)
                );
                try
                {
                    await picker.SearchTask;
                    PinnableLibraryItem row = picker.Items.Single(item => item.DisplayName == "Needle preset");
                    Assert.Multiple(() =>
                    {
                        Assert.That(row.UserData, Is.SameAs(first));
                        Assert.That(row.Description, Is.EqualTo("First configured preset"));
                        Assert.That(row.Thumbnail, Is.Not.Null);
                    });

                    picker.Pin(row);
                    Assert.Multiple(() =>
                    {
                        Assert.That(picker.Items[0].DisplayName, Is.EqualTo("Needle preset"));
                        Assert.That(picker.Items[0].IsPinned, Is.True);
                        Assert.That(
                            JsonSerializer.Deserialize<string[]>(Preferences.Default.Get(PinnedItemsKey, "[]")),
                            Does.Contain(id)
                        );
                    });
                }
                finally
                {
                    picker.ReleaseThumbnails();
                }

                var replacement = new SingleTypeLibraryItem(
                    KnownLibraryItemFormats.FilterEffect,
                    typeof(Blur),
                    replacedName,
                    "Replacement configured preset",
                    id,
                    () => new Blur { Sigma = { Value = new Beutl.Graphics.Size(24, 24) } }
                );
                registration.Replace([replacement]);

                await HeadlessTestHelpers.WaitUntilAsync(() =>
                    tab.LibraryItems.Any(item => item.DisplayName == replacedName)
                    && tab.LibraryItems.All(item => item.DisplayName != "Needle preset")
                    && tab.SearchResult.Any(item => item.DisplayName == replacedName)
                    && tab.SearchResult.All(item => item.DisplayName != "Needle preset")
                );

                var reopened = new SelectLibraryItemDialogViewModel(
                    TestShell.FontManager,
                    library,
                    KnownLibraryItemFormats.FilterEffect,
                    typeof(FilterEffect)
                );
                try
                {
                    await reopened.SearchTask;
                    PinnableLibraryItem row = reopened.Items.Single(item => item.DisplayName == replacedName);
                    Assert.Multiple(() =>
                    {
                        Assert.That(row.UserData, Is.SameAs(replacement));
                        Assert.That(
                            row.IsPinned,
                            Is.True,
                            "The stable id keeps a configured item pinned across replacement."
                        );
                    });
                }
                finally
                {
                    reopened.ReleaseThumbnails();
                }

                registration.Remove();
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                    tab.LibraryItems.All(item => item.DisplayName != replacedName)
                    && tab.SearchResult.All(item => item.DisplayName != replacedName)
                );
            }
            finally
            {
                registration.Dispose();
            }

            Assert.Multiple(() =>
            {
                Assert.That(
                    library.Items.OfType<SingleTypeLibraryItem>().Select(item => item.DisplayName),
                    Is.EqualTo(new[] { "Built in blur" })
                );
                Assert.That(library.FindItem(id), Is.Null);
                Assert.That(
                    tab.LibraryItems.OfType<LibraryItemViewModel>().Any(item => item.LibraryItemId == id),
                    Is.False
                );
            });
        }
        finally
        {
            Preferences.Default.Set(PinnedItemsKey, savedPins);
        }
    }

    [AvaloniaTest]
    public async Task A_picker_includes_a_configured_item_whose_type_has_no_parameterless_constructor()
    {
        const string format = "Beutl.HeadlessUITests.ConfiguredOnlyProbe";
        const string id = "Beutl.HeadlessUITests.ConfiguredOnlyProbe.Item";
        using var library = new LibraryService();
        var item = new SingleTypeLibraryItem(format, typeof(ConfiguredOnlyProbe), "Configured only", null, id, () =>
            new ConfiguredOnlyProbe(42)
        );
        using var registration = library.RegisterItems([item]);
        var picker = new SelectLibraryItemDialogViewModel(
            TestShell.FontManager,
            library,
            format,
            typeof(ConfiguredOnlyProbe)
        );
        using var showAll = picker.ShowAll;
        using var searchText = picker.SearchText;
        try
        {
            await picker.SearchTask;
            Assert.Multiple(() =>
            {
                Assert.That(picker.ShowAll.Value, Is.False);
                Assert.That(picker.Items.Select(row => row.UserData), Is.EqualTo(new[] { item }));
            });

            picker.ShowAll.Value = true;
            await picker.SearchTask;
            Assert.That(picker.Items.Select(row => row.UserData), Has.Member(item));
        }
        finally
        {
            picker.ReleaseThumbnails();
        }
    }

    [AvaloniaTest]
    public async Task Confirming_a_configured_item_in_the_picker_returns_the_configured_item()
    {
        using var library = new LibraryService();
        const string id = "Beutl.HeadlessUITests.Configured.Pick";
        var item = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.FilterEffect,
            typeof(Blur),
            "Configured pick",
            null,
            id,
            () => new Blur { Sigma = { Value = new Beutl.Graphics.Size(12, 34) } }
        );
        using var registration = library.RegisterItems([item]);
        var host = new Button { Content = "Pick" };
        var window = new Window
        {
            Content = host,
            Width = 320,
            Height = 480,
        };
        var picker = new SelectLibraryItemDialogViewModel(
            TestShell.FontManager,
            library,
            KnownLibraryItemFormats.FilterEffect,
            typeof(FilterEffect)
        );
        using var showAll = picker.ShowAll;
        using var searchText = picker.SearchText;
        try
        {
            window.Show();
            Task<object?> picked = LibraryItemPickerHelper.ShowAsync(
                host,
                picker,
                KnownLibraryItemFormats.FilterEffect
            );
            await picker.SearchTask;
            HeadlessTestHelpers.Render(3);
            var presenter = window.GetVisualDescendants().OfType<LibraryItemPickerFlyoutPresenter>().Single();
            presenter.SelectedItem = picker.Items.Single(row => row.UserData == item);
            HeadlessTestHelpers.Render();
            presenter.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });

            object? result = await picked.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(result, Is.SameAs(item));
            Assert.That(((SingleTypeLibraryItem)result!).CreateInstance(), Is.TypeOf<Blur>());
        }
        finally
        {
            window.Close();
            picker.ReleaseThumbnails();
        }
    }

    [AvaloniaTest]
    public async Task A_configured_engine_object_dropped_on_the_timeline_keeps_its_settings_and_undoes_as_one_step()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("configured-timeline-drop");
        TimelineTabViewModel timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        const string id = "Beutl.HeadlessUITests.Configured.WideRect";
        var item = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.EngineObject,
            typeof(RectShape),
            "Wide rect",
            null,
            id,
            () => new RectShape { Width = { Value = 321 }, Height = { Value = 123 } }
        );
        using var registration = TestShell.Library.RegisterItems([item]);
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
                DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(typeof(RectShape)))
            );
            transfer.Add(DataTransferItem.Create(BeutlDataFormats.LibraryItemId, id));
            var dropPoint = new Point(180, timeline.CalculateLayerTop(3) + 5);
            int undoCount = editor.HistoryManager.UndoCount;
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, timelinePanel, dropPoint, KeyModifiers.None);

            Element element = await RaiseDropAndWaitForElement(editor.Scene, timelinePanel, args);
            HeadlessTestHelpers.Settle();

            RectShape shape = element.Objects.OfType<RectShape>().Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(shape.Width.Value, Is.EqualTo(321));
                Assert.That(shape.Height.Value, Is.EqualTo(123));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
            }

            Assert.That(editor.HistoryManager.Undo(), Is.True);
            Assert.That(editor.Scene.Children, Is.Empty);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            registration.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task A_configured_engine_object_dropped_on_the_player_keeps_its_settings()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("configured-player-drop");
        MediaTime frame = MediaTime.FromSeconds(4);
        editor.Player.CurrentFrame.Value = frame;
        Beutl.Media.PixelSize frameSize = editor.Scene.FrameSize.Value;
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
        const string id = "Beutl.HeadlessUITests.Configured.PlayerRect";
        var item = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.EngineObject,
            typeof(RectShape),
            "Player rect",
            null,
            id,
            () => new RectShape { Width = { Value = 210 }, Height = { Value = 99 } }
        );
        using var registration = TestShell.Library.RegisterItems([item]);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel framePanel = view.FindControl<Panel>("framePanel")!;
            var previewSize = new Size(frameSize.Width, frameSize.Height);
            view.image.Measure(previewSize);
            view.image.Arrange(new Rect(previewSize));
            using var transfer = new DataTransfer();
            transfer.Add(
                DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(typeof(RectShape)))
            );
            transfer.Add(DataTransferItem.Create(BeutlDataFormats.LibraryItemId, id));
            var dropPoint = new Point(frameSize.Width / 2.0 + 30, frameSize.Height / 2.0 - 40);
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, view.image, dropPoint, KeyModifiers.None);

            Element element = await RaiseDropAndWaitForElement(editor.Scene, framePanel, args);
            HeadlessTestHelpers.Settle();

            RectShape shape = element.Objects.OfType<RectShape>().Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(element.Start.Value, Is.EqualTo(frame));
                Assert.That(shape.Width.Value, Is.EqualTo(210));
                Assert.That(shape.Height.Value, Is.EqualTo(99));
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            registration.Dispose();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_configured_engine_object_dropped_on_the_element_property_tab_keeps_its_settings(
        bool insertAtObject
    )
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("configured-property-drop");
        ElementAddResult result = await TestShell.AddElementAsync(
            editor,
            () => new RectShape(),
            MediaTime.Zero,
            MediaTime.FromSeconds(2)
        );
        Element element = result.Elements.Single();
        using var model = new ElementPropertyTabViewModel(editor);
        model.Element.Value = element;
        var existingShape = element.Objects.OfType<RectShape>().Single();
        const string id = "Beutl.HeadlessUITests.Configured.PropertyRect";
        var item = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.EngineObject,
            typeof(RectShape),
            "Property rect",
            null,
            id,
            () => new RectShape { Width = { Value = 77 }, Height = { Value = 55 } }
        );
        using var registration = TestShell.Library.RegisterItems([item]);
        Control target = insertAtObject
            ? new EngineObjectPropertyView { DataContext = model.Items.Single() }
            : new ElementPropertyTabView { DataContext = model };
        using var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(typeof(RectShape))));
        transfer.Add(DataTransferItem.Create(BeutlDataFormats.LibraryItemId, id));
        int undoCount = editor.HistoryManager.UndoCount;
        var args = new DragEventArgs(DragDrop.DropEvent, transfer, target, default, KeyModifiers.None);

        target.RaiseEvent(args);

        RectShape dropped = element.Objects.OfType<RectShape>().Single(shape => !ReferenceEquals(shape, existingShape));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(args.Handled, Is.True);
            Assert.That(dropped.Width.Value, Is.EqualTo(77));
            Assert.That(dropped.Height.Value, Is.EqualTo(55));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
        }

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        Assert.That(element.Objects.OfType<RectShape>(), Has.Exactly(1).Items);
    }

    [AvaloniaTest]
    public void A_configured_filter_effect_dropped_on_the_filter_effect_editor_keeps_its_settings()
    {
        using var library = new LibraryService();
        const string id = "Beutl.HeadlessUITests.Configured.Blur";
        var item = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.FilterEffect,
            typeof(Blur),
            "Configured blur",
            null,
            id,
            () => new Blur { Sigma = { Value = new Beutl.Graphics.Size(12, 34) } }
        );
        using var registration = library.RegisterItems([item]);
        var shape = new RectShape();
        using var history = new HistoryScope(shape);
        using FilterEffectEditorViewModel viewModel = FilterViewModel(shape, history, library);
        var editor = new FilterEffectEditor { DataContext = viewModel };
        var window = new Window
        {
            Content = editor,
            Width = 480,
            Height = 600,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.Create(BeutlDataFormats.FilterEffect, TypeFormat.ToString(typeof(Blur))));
            transfer.Add(DataTransferItem.Create(BeutlDataFormats.LibraryItemId, id));
            Point point = HeadlessTestHelpers.Center(editor.FindControl<ToggleButton>("expandToggle")!, window);
            window.DragDrop(point, RawDragEventType.DragEnter, transfer, DragDropEffects.Copy);
            window.DragDrop(point, RawDragEventType.DragOver, transfer, DragDropEffects.Copy);
            window.DragDrop(point, RawDragEventType.Drop, transfer, DragDropEffects.Copy);
            HeadlessTestHelpers.Render();

            var group = (FilterEffectGroup)shape.FilterEffect.Value!;
            var blur = group.Children.OfType<Blur>().Single();
            Assert.That(blur.Sigma.Value, Is.EqualTo(new Beutl.Graphics.Size(12, 34)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_configured_transition_dropped_on_the_timeline_keeps_its_settings()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("configured-transition-drop");
        await TestShell.AddElementAsync(editor, () => new RectShape(), MediaTime.Zero, MediaTime.FromSeconds(2));
        await TestShell.AddElementAsync(
            editor,
            () => new RectShape(),
            MediaTime.FromSeconds(2),
            MediaTime.FromSeconds(2)
        );
        TimelineTabViewModel timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        const string id = "Beutl.HeadlessUITests.Configured.HoldFade";
        var item = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.ClipTransition,
            typeof(FadeTransition),
            "Hold fade",
            null,
            id,
            () => new FadeTransition { Easing = { Value = new HoldEasing() } }
        );
        using var registration = TestShell.Library.RegisterItems([item]);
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
            float scale = timeline.Options.Value.Scale;
            double y = timeline.CalculateLayerTop(0) + FrameNumberHelper.LayerHeight / 2;
            using var transfer = new DataTransfer();
            transfer.Add(
                DataTransferItem.Create(BeutlDataFormats.ClipTransition, TypeFormat.ToString(typeof(FadeTransition)))
            );
            transfer.Add(DataTransferItem.Create(BeutlDataFormats.LibraryItemId, id));
            var point = new Point(MediaTime.FromSeconds(2).TimeToPixel(scale), y);
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, timelinePanel, point, KeyModifiers.None);

            timelinePanel.RaiseEvent(args);
            HeadlessTestHelpers.Settle(3);

            Element outgoing = editor.Scene.Children.Single(element => element.Start.Value == MediaTime.Zero);
            Element incoming = editor.Scene.Children.Single(element => element.Start.Value == MediaTime.FromSeconds(2));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(incoming.EnterTransition.Value, Is.TypeOf<FadeTransition>());
                Assert.That(incoming.EnterTransition.Value!.Easing.Value, Is.TypeOf<HoldEasing>());
                Assert.That(outgoing.ExitTransition.Value, Is.TypeOf<FadeTransition>());
                Assert.That(outgoing.ExitTransition.Value!.Easing.Value, Is.TypeOf<HoldEasing>());
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            registration.Dispose();
        }
    }

    private static FilterEffectEditorViewModel FilterViewModel(
        RectShape shape,
        HistoryScope history,
        Beutl.Services.LibraryService library
    )
    {
        var viewModel = new FilterEffectEditorViewModel(
            new SimplePropertyAdapter<FilterEffect?>((SimpleProperty<FilterEffect?>)shape.FilterEffect, shape)
        );
        viewModel.Accept(
            new ServiceVisitor(
                (typeof(HistoryManager), history.History),
                (typeof(IPropertyEditorFactory), new PropertyEditorFactoryAdapter(TestShell.Extensions)),
                (typeof(Beutl.Api.Services.ExtensionProvider), TestShell.Extensions),
                (typeof(LibraryService), library)
            )
        );
        return viewModel;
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

    private sealed class ConfiguredOnlyProbe(int value)
    {
        public int Value { get; } = value;
    }
}
