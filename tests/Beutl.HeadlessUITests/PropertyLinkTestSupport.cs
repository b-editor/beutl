using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

internal static class PropertyLinkTestSupport
{
    public static IPropertyLinkSelection Selection(EditViewModel editor) =>
        (IPropertyLinkSelection)editor.GetService(typeof(IPropertyLinkSelection))!;

    private static bool HasOwnProperty(PropertyEditorViewModel viewModel, IProperty property) =>
        viewModel.LinkedFrom is null
        && viewModel.EngineProperties.Any(candidate => ReferenceEquals(candidate, property));

    private static bool ShowsOwnProperty(PropertyEditorViewModel viewModel, IProperty property) =>
        viewModel.LinkedFrom is null
            ? viewModel.EngineProperties.Any(candidate => ReferenceEquals(candidate, property))
            : viewModel.LinkedFrom.EngineProperties.Any(candidate => ReferenceEquals(candidate, property));

    public static PropertyEditor RowOf(Visual scope, IProperty property) =>
        scope
            .GetVisualDescendants()
            .OfType<PropertyEditor>()
            .Single(row => row.DataContext is PropertyEditorViewModel viewModel && HasOwnProperty(viewModel, property));

    public static PropertyEditor DisplayedRowOf(Visual scope, IProperty property) =>
        scope
            .GetVisualDescendants()
            .OfType<PropertyEditor>()
            .Single(row =>
                row.IsEffectivelyVisible
                && row.DataContext is PropertyEditorViewModel viewModel
                && ShowsOwnProperty(viewModel, property)
            );

    public static PropertyLinkSelectionOverlay OverlayOf(Control row) =>
        row.GetVisualAncestors()
            .OfType<PropertyLinkRow>()
            .First()
            .Children.OfType<PropertyLinkSelectionOverlay>()
            .Single();

    public static PropertyLinkRow RowWrapperOf(Visual scope, IProperty property) =>
        scope
            .GetVisualDescendants()
            .OfType<PropertyLinkRow>()
            .Single(row =>
                row.Editor.DataContext is PropertyEditorViewModel viewModel && HasOwnProperty(viewModel, property)
            );

    public static Control DisplayedEditorOf(Visual scope, IProperty property) =>
        RowWrapperOf(scope, property)
            .Children.OfType<Control>()
            .First(child => child is not PropertyLinkSelectionOverlay && child.IsEffectivelyVisible);

    public static async Task<Control> ScrollToEditorAsync(Visual scope, IProperty property)
    {
        Control? editor = null;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                editor = scope
                    .GetVisualDescendants()
                    .OfType<PropertyLinkRow>()
                    .Where(row =>
                        row.Editor.DataContext is PropertyEditorViewModel viewModel
                        && HasOwnProperty(viewModel, property)
                    )
                    .SelectMany(row => row.Children.OfType<Control>())
                    .FirstOrDefault(child => child is not PropertyLinkSelectionOverlay && child.IsEffectivelyVisible);
                return editor is { IsEffectivelyVisible: true, Bounds.Width: > 0 };
            },
            message: $"The row of {property.Name} did not appear."
        );
        editor!.BringIntoView();
        HeadlessTestHelpers.Render(3);
        return editor!;
    }

    public static async Task<PropertyEditor> ScrollToRowAsync(Visual scope, IProperty property)
    {
        PropertyEditor? row = null;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                row = scope
                    .GetVisualDescendants()
                    .OfType<PropertyEditor>()
                    .FirstOrDefault(candidate =>
                        candidate.IsEffectivelyVisible
                        && candidate.DataContext is PropertyEditorViewModel viewModel
                        && ShowsOwnProperty(viewModel, property)
                    );
                return row is { IsEffectivelyVisible: true, Bounds.Width: > 0 };
            },
            message: $"The row of {property.Name} did not appear."
        );
        row!.BringIntoView();
        HeadlessTestHelpers.Render(3);
        return row!;
    }

    public static PropertyEditorMenu MenuOf(Control editor) =>
        editor is PropertyEditor { MenuContent: PropertyEditorMenu menu }
            ? menu
            : editor.GetVisualDescendants().OfType<PropertyEditorMenu>().Single();

    public static Button MenuButtonOf(PropertyEditorMenu menu) => menu.GetVisualDescendants().OfType<Button>().First();

    public static FAMenuFlyout OpenMenu(PropertyEditorMenu menu)
    {
        Button button = MenuButtonOf(menu);
        button.ContextFlyout!.ShowAt(button);
        HeadlessTestHelpers.Render(2);
        return (FAMenuFlyout)button.ContextFlyout;
    }

    public static void OpenSubmenu(FAMenuFlyoutSubItem submenu)
    {
        Assert.That(submenu.Focus(), Is.True);
        TopLevel topLevel = TopLevel.GetTopLevel(submenu)!;
        topLevel.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        topLevel.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        HeadlessTestHelpers.Render(3);
    }

    public static async Task TypeNumberAsync(Window window, PropertyEditor editor, string text)
    {
        TextBox box = editor
            .GetVisualDescendants()
            .OfType<TextBox>()
            .Single(candidate => candidate.Name == "PART_InnerTextBox");
        box.Focus();
        HeadlessTestHelpers.Render();
        box.SelectAll();
        window.KeyTextInput(text);
        editor.EndTextEditing();
        HeadlessTestHelpers.Settle();
    }

    public static async Task TypeComponentAsync(Window window, PropertyEditor editor, string part, string text)
    {
        TextBox box = editor.GetVisualDescendants().OfType<TextBox>().Single(candidate => candidate.Name == part);
        box.Focus();
        HeadlessTestHelpers.Render();
        box.SelectAll();
        window.KeyTextInput(text);
        editor.EndTextEditing();
        HeadlessTestHelpers.Settle();
    }

    public static async Task HoverAsync(Window window, Control control)
    {
        Point point = HeadlessTestHelpers.Center(control, window);
        window.MouseMove(point);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => control.IsPointerOver,
            message: $"The pointer did not reach {control}."
        );
        HeadlessTestHelpers.Render();
    }

    public static async Task StartLinkAsync(Visual scope, IProperty sourceProperty)
    {
        Control sourceRow = await ScrollToEditorAsync(scope, sourceProperty);
        PropertyEditorMenu menu = sourceRow.GetVisualDescendants().OfType<PropertyEditorMenu>().Single();
        Button button = menu.GetVisualDescendants().OfType<Button>().First();
        var flyout = (FAMenuFlyout)button.ContextFlyout!;
        flyout.ShowAt(button);
        HeadlessTestHelpers.Render();

        FAMenuFlyoutItem item = flyout
            .Items.OfType<FAMenuFlyoutItem>()
            .Single(menuItem => menuItem.Name == "linkToAnotherPropertyItem");
        Assert.That(item.IsVisible, Is.True, "The menu offers linking where it offers an expression.");
        item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
        flyout.Hide();
        // The prompt pushes the list down, so the clicks that follow wait for it.
        await RevealHostTests.UntilSettled(scope);
    }

    public static async Task LinkAsync(Visual scope, IProperty sourceProperty, IProperty targetProperty)
    {
        await StartLinkAsync(scope, sourceProperty);
        Control targetRow = await ScrollToEditorAsync(scope, targetProperty);
        HeadlessTestHelpers.Click(targetRow);
        // The prompt that closes moves the rows up, so the clicks that follow wait for it too.
        await RevealHostTests.UntilSettled(scope);
    }

    public static void PressEscape(Window window)
    {
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        HeadlessTestHelpers.Render(3);
    }
}

// Opens the property panel of an element that holds the source and the target object, and picks through it.
internal sealed class LinkHost : IDisposable
{
    private LinkHost(
        Project project,
        Window window,
        EditViewModel editor,
        Element element,
        RectShape source,
        RectShape target,
        ElementPropertyTabViewModel tab,
        ElementPropertyTabView view
    )
    {
        Project = project;
        Window = window;
        Editor = editor;
        Element = element;
        Source = source;
        Target = target;
        Tab = tab;
        View = view;
    }

    public Project Project { get; }
    public Window Window { get; }
    public EditViewModel Editor { get; }
    public Element Element { get; }
    public RectShape Source { get; }
    public RectShape Target { get; }
    public ElementPropertyTabViewModel Tab { get; }
    public ElementPropertyTabView View { get; }

    public static async Task<LinkHost> OpenAsync()
    {
        (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "property-link",
            duration: MediaTime.FromSeconds(6)
        );
        await TestShell.AddElementAsync(
            editor,
            () => new RectShape { Opacity = { Value = 100 } },
            MediaTime.Zero,
            MediaTime.FromSeconds(5)
        );
        Element element = scene.Children.Single();
        var source = (RectShape)element.Objects[0];
        var target = new RectShape { Opacity = { Value = 25 } };
        element.AddObject(target);
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        editor.GetRequiredService<IEditorSelection>().Select(element);
        HeadlessTestHelpers.Settle();

        var tab = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
        tab.Element.Value = element;
        var view = new ElementPropertyTabView { DataContext = tab };
        var window = new Window
        {
            Content = view,
            Width = 720,
            Height = 860,
            RequestedThemeVariant = ThemeVariant.Light,
        };
        try
        {
            window.Show();
            if (HeadlessCapture.IsRequested)
                window.SetRenderScaling(1.5);
            HeadlessTestHelpers.Render(3);
            return new(project, window, editor, element, source, target, tab, view);
        }
        catch
        {
            window.Close();
            tab.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        Window.Close();
        Tab.Dispose();
    }

    public void Deconstruct(
        out Window window,
        out EditViewModel editor,
        out Element element,
        out RectShape source,
        out RectShape target,
        out ElementPropertyTabViewModel tab,
        out ElementPropertyTabView view
    )
    {
        window = Window;
        editor = Editor;
        element = Element;
        source = Source;
        target = Target;
        tab = Tab;
        view = View;
    }
}

// Two elements of the same scene, with the property panel following the selection as the editor's does.
internal sealed class CrossElementHost : IDisposable
{
    private readonly IDisposable _followSelection;

    private CrossElementHost(
        Project project,
        Window window,
        EditViewModel editor,
        Element sourceElement,
        RectShape source,
        Element targetElement,
        RectShape target,
        ElementPropertyTabViewModel tab,
        ElementPropertyTabView view
    )
    {
        Project = project;
        Window = window;
        Editor = editor;
        SourceElement = sourceElement;
        Source = source;
        TargetElement = targetElement;
        Target = target;
        Tab = tab;
        View = view;
        _followSelection = editor
            .GetRequiredService<IEditorSelection>()
            .SelectedObject.Subscribe(selected =>
            {
                if (selected is Element element)
                    tab.Element.Value = element;
            });
    }

    public Project Project { get; }
    public Window Window { get; }
    public EditViewModel Editor { get; }
    public Element SourceElement { get; }
    public RectShape Source { get; }
    public Element TargetElement { get; }
    public RectShape Target { get; }
    public ElementPropertyTabViewModel Tab { get; }
    public ElementPropertyTabView View { get; }

    public static async Task<CrossElementHost> OpenAsync()
    {
        (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "property-link-cross",
            duration: MediaTime.FromSeconds(6)
        );
        ElementAddResult sourceResult = await TestShell.AddElementAsync(
            editor,
            () => new RectShape { Opacity = { Value = 100 } },
            MediaTime.Zero,
            MediaTime.FromSeconds(5),
            layer: 1
        );
        ElementAddResult targetResult = await TestShell.AddElementAsync(
            editor,
            () => new RectShape { Opacity = { Value = 25 } },
            MediaTime.Zero,
            MediaTime.FromSeconds(5),
            layer: 2
        );
        Element sourceElement = sourceResult.Elements.Single();
        Element targetElement = targetResult.Elements.Single();
        var source = (RectShape)sourceElement.Objects[0];
        var target = (RectShape)targetElement.Objects[0];
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        editor.GetRequiredService<IEditorSelection>().Select(sourceElement);
        HeadlessTestHelpers.Settle();

        var tab = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
        tab.Element.Value = sourceElement;
        var view = new ElementPropertyTabView { DataContext = tab };
        var window = new Window
        {
            Content = view,
            Width = 720,
            Height = 860,
            RequestedThemeVariant = ThemeVariant.Light,
        };
        try
        {
            window.Show();
            if (HeadlessCapture.IsRequested)
                window.SetRenderScaling(1.5);
            HeadlessTestHelpers.Render(3);
            return new(project, window, editor, sourceElement, source, targetElement, target, tab, view);
        }
        catch
        {
            window.Close();
            tab.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        Window.Close();
        _followSelection.Dispose();
        Tab.Dispose();
    }

    public void Deconstruct(
        out Window window,
        out EditViewModel editor,
        out Element sourceElement,
        out RectShape source,
        out Element targetElement,
        out RectShape target,
        out ElementPropertyTabViewModel tab,
        out ElementPropertyTabView view
    )
    {
        window = Window;
        editor = Editor;
        sourceElement = SourceElement;
        source = Source;
        targetElement = TargetElement;
        target = Target;
        tab = Tab;
        view = View;
    }
}
