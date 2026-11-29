using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Collections;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class PropertyTabRowMotionTests
{
    [AvaloniaTest]
    public async Task Rows_below_an_expander_that_opens_move_down_while_the_list_itself_stays_put()
    {
        var shape = new RectShape
        {
            Width = { Value = 200 },
            Height = { Value = 100 },
            FilterEffect = { Value = new FilterEffectGroup { Children = { new Blur() } } }
        };
        var element = new Element
        {
            Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"row-motion-{Guid.NewGuid():N}.belm")),
            // A second object, so the first one's expander has a whole group below it.
            Objects = { shape, new RectShape() }
        };
        using var tab = new Tab(element);
        ElementPropertyTabView view = tab.View;
        await UntilEveryRowMoves(view);

        // The scroll viewer moves the list as a whole; it must follow the scroll at once.
        ItemsControl groups = view.GetVisualDescendants().OfType<ItemsControl>().First(c => c.Name == "itemsControl");
        Assert.That(ImplicitMotion.GetAnimatesOffset(groups), Is.False);

        FilterEffectEditor filterEditor = view.GetVisualDescendants().OfType<FilterEffectEditor>().First();
        var below = (ContentPresenter)groups.ContainerFromIndex(1)!;
        double before = below.Bounds.Y;

        ((FilterEffectEditorViewModel)filterEditor.DataContext!).IsExpanded.Value = true;
        HeadlessTestHelpers.Render();

        // It moved with the animation on, rather than having it turned off for the move.
        Assert.That(below.Bounds.Y, Is.GreaterThan(before));
        Assert.That(ImplicitMotion.IsActive(below), Is.True);

        // The rows the expander shows move too, once they have been drawn in place.
        await UntilEveryRowMoves(view);

        // Closing it shrinks the group at once while the rows below it move up: nothing between them and the
        // viewport may cut them off, but the viewport still clips.
        ((FilterEffectEditorViewModel)filterEditor.DataContext!).IsExpanded.Value = false;
        HeadlessTestHelpers.Render();
        ContentPresenter row = Rows(view).First(r => ItemsControl.ItemsControlFromItemContainer(r) is { Name: "propertiesList" });
        Visual[] between = row.GetVisualAncestors().TakeWhile(v => v is not ScrollContentPresenter).ToArray();
        Assert.That(between.Where(v => v.ClipToBounds), Is.Empty);
        Assert.That(row.FindAncestorOfType<ScrollContentPresenter>()!.ClipToBounds, Is.True);
    }

    // The element property tab showing the element, in a window.
    private sealed class Tab : IDisposable
    {
        private readonly HistoryManager _history = new(new OperationSequenceGenerator());
        private readonly ReactivePropertySlim<CoreObject?> _selected = new(null);
        private readonly ElementPropertyTabViewModel _model;
        private readonly Window _window;

        public Tab(Element element)
        {
            var selection = new Mock<IEditorSelection>();
            selection.SetupGet(s => s.SelectedObject).Returns(_selected);
            selection.SetupGet(s => s.SelectedElements).Returns(new CoreList<Element>());
            var extensions = TestShell.Extensions;
            var factory = new PropertyEditorFactoryAdapter(extensions);
            var host = TestShell.CreateEditorContextMock();
            host.Setup(h => h.GetService(It.IsAny<Type>())).Returns((Type type) =>
                type == typeof(IEditorSelection) ? selection.Object :
                type == typeof(IPropertyEditorFactory) ? factory :
                type == typeof(ExtensionProvider) ? extensions :
                type == typeof(HistoryManager) ? _history :
                type == typeof(Beutl.Configuration.GlobalConfiguration) ? TestShell.Configuration :
                type == typeof(Beutl.Media.FontManager) ? TestShell.FontManager :
                type == typeof(Beutl.Media.Decoding.DecoderRegistry) ? TestShell.Decoders :
                type == typeof(Beutl.Services.INotificationService) ? TestShell.Notifications : null);
            _model = new ElementPropertyTabViewModel(host.Object);
            View = new ElementPropertyTabView { DataContext = _model };
            _window = new Window { Content = View, Width = 400, Height = 1050 };
            _model.Element.Value = element;
            _window.Show();
        }

        public ElementPropertyTabView View { get; }

        public void Dispose()
        {
            _window.Close();
            _model.Dispose();
            _selected.Dispose();
            _history.Dispose();
        }
    }

    // Every row of every plain list in the tab, the groups and the property rows in them alike.
    private static ContentPresenter[] Rows(ElementPropertyTabView view)
    {
        return view.GetVisualDescendants()
            .OfType<ItemsControl>()
            .Where(list => list.GetType() == typeof(ItemsControl))
            .SelectMany(list => Enumerable.Range(0, list.ItemCount).Select(list.ContainerFromIndex))
            .OfType<ContentPresenter>()
            .Where(row => row.IsEffectivelyVisible)
            .ToArray();
    }

    private static Task UntilEveryRowMoves(ElementPropertyTabView view)
    {
        return HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            ContentPresenter[] rows = Rows(view);
            return rows.Length > 1 && rows.All(row => ImplicitMotion.GetAnimatesOffset(row) && ImplicitMotion.IsActive(row));
        }, message: "Not every row of the property tab moves with its layout.");
    }
}
