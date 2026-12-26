using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class ElementPropertyHeaderTests
{
    [AvaloniaTest]
    [TestCase(320, false)]
    [TestCase(640, false)]
    [TestCase(320, true)]
    [TestCase(640, true)]
    public async Task HeadersMatchToolBarsAndPreserveExpansionVisibilityAndReordering(int width, bool light)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"element-headers-{Guid.NewGuid():N}");
        Scene scene = editor.Scene;
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        await adder.AddAsync(
            [
                new ElementDescription(
                    MediaTime.Zero,
                    MediaTime.FromSeconds(2),
                    0,
                    new ElementSource.EngineObject(() => new RectShape())
                ),
            ],
            CancellationToken.None
        );
        Element element = scene.Children.First();
        var firstObject = element.Objects[0];
        var secondObject = new EllipseShape();
        ((IElementObjectService)editor.GetService(typeof(IElementObjectService))!).Add(element, secondObject);
        ((IEditorSelection)editor.GetService(typeof(IEditorSelection))!).Select(element);
        using var model = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
        model.Element.Value = element;
        foreach (EngineObjectPropertyViewModel item in model.Items)
            item.IsExpanded.Value = false;
        var view = new ElementPropertyTabView { DataContext = model };
        var referenceBar = new ToolTabBar { Content = new TextBlock { Text = Strings.ElementProperty } };
        var window = new Window
        {
            Content = referenceBar,
            SizeToContent = SizeToContent.Height,
            Width = width,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            double referenceHeight = referenceBar.Bounds.Height;
            double referenceRightInset = referenceBar.Padding.Right;
            Thickness referenceThickness = referenceBar.BorderThickness;
            var referenceStroke = ((Avalonia.Media.ISolidColorBrush)referenceBar.BorderBrush!).Color;
            window.SizeToContent = SizeToContent.Manual;
            window.Height = 500;
            window.Content = view;
            HeadlessTestHelpers.Render();

            EngineObjectPropertyView[] entries = view.GetVisualDescendants()
                .OfType<EngineObjectPropertyView>()
                .ToArray();
            Assert.That(entries, Has.Length.EqualTo(2));
            var first = entries[0];
            Expander expander = first.GetLogicalDescendants().OfType<Expander>().First();
            ToggleButton header = expander
                .GetVisualDescendants()
                .OfType<ToggleButton>()
                .First(b => b.Name == "ExpanderHeader");
            TextBlock title = first.FindControl<TextBlock>("headerText")!;
            ToggleButton visibility = first.FindControl<ToggleButton>("VisibilityButton")!;
            Border headerBorder = header.GetVisualChildren().OfType<Border>().Single();
            var last = entries[1].FindControl<Expander>("objectExpander")!;
            var lastHeader = last.GetVisualDescendants().OfType<ToggleButton>().First(b => b.Name == "ExpanderHeader");
            Assert.That(lastHeader.BorderThickness, Is.EqualTo(referenceThickness));
            model.Items[1].IsExpanded.Value = true;
            HeadlessTestHelpers.Render();
            Assert.That(lastHeader.BorderThickness, Is.EqualTo(referenceThickness));
            Assert.That(last.BorderThickness, Is.EqualTo(default(Thickness)));
            model.Items[1].IsExpanded.Value = false;
            Border chevron = header
                .GetVisualDescendants()
                .OfType<Border>()
                .First(b => b.Name == "ExpandCollapseChevronBorder");
            Assert.That(header.Bounds.Height, Is.EqualTo(referenceHeight));
            Assert.That(
                header.Bounds.Width - chevron.TranslatePoint(default, header)!.Value.X - chevron.Bounds.Width,
                Is.EqualTo(referenceRightInset)
            );
            Assert.That(((Avalonia.Media.ISolidColorBrush)headerBorder.Background!).Color.A, Is.Zero);

            Click(title);
            Assert.That(model.Items[0].IsExpanded.Value, Is.True);
            HeadlessTestHelpers.Render();
            Assert.That(header.Bounds.Height, Is.EqualTo(referenceHeight));
            Assert.That(
                ((Avalonia.Media.ISolidColorBrush)headerBorder.BorderBrush!).Color,
                Is.EqualTo(referenceStroke)
            );
            Assert.That(expander.BorderBrush, Is.EqualTo(headerBorder.BorderBrush));
            Assert.That(expander.BorderThickness, Is.EqualTo(referenceThickness));
            Click(title);
            Assert.That(model.Items[0].IsExpanded.Value, Is.False);
            Assert.That(header.Focus(), Is.True);
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            HeadlessTestHelpers.Settle();
            Assert.That(model.Items[0].IsExpanded.Value, Is.True);
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            HeadlessTestHelpers.Settle();
            Assert.That(model.Items[0].IsExpanded.Value, Is.False);
            Click(visibility);
            Assert.Multiple(() =>
            {
                Assert.That(firstObject.IsEnabled.Value, Is.False);
                Assert.That(
                    model.Items[0].IsExpanded.Value,
                    Is.False,
                    "the visibility button must not toggle expansion"
                );
            });
            Click(visibility);
            Assert.That(firstObject.IsEnabled.Value, Is.True);

            string originalTitle = title.Text!;
            title.Text = string.Join(" ", Enumerable.Repeat(originalTitle, 20));
            HeadlessTestHelpers.Render();
            Assert.That(header.Bounds.Height, Is.GreaterThan(referenceHeight));
            Point titlePosition = title.TranslatePoint(default, header)!.Value;
            Assert.That(titlePosition.Y + title.Bounds.Height, Is.LessThanOrEqualTo(header.Bounds.Height));
            title.Text = originalTitle;
            HeadlessTestHelpers.Render();

            FAMenuFlyout menu = (FAMenuFlyout)first.FindControl<Grid>("headerPanel")!.ContextFlyout!;
            Click(title, MouseButton.Right);
            Assert.That(menu.IsOpen, Is.True);
            Assert.That(
                menu.Items.OfType<FAMenuFlyoutItem>().Select(item => item.Text),
                Does.Contain(Strings.Remove).And.Contain(Strings.SaveAsTemplateMenu)
            );
            menu.Hide();
            HeadlessTestHelpers.Settle();

            Border grip = first.FindControl<Border>("dragBorder")!;
            Point start = HeadlessTestHelpers.Center(grip, window);
            Point end = HeadlessTestHelpers.Center(entries[1].FindControl<Border>("dragBorder")!, window);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(start + new Vector(0, 8), RawInputModifiers.LeftMouseButton);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            HeadlessTestHelpers.Render();
            Assert.That(element.Objects[0], Is.SameAs(secondObject));
            Assert.That(element.Objects[1], Is.SameAs(firstObject));
            Assert.That(model.Items.All(item => !item.IsExpanded.Value), Is.True);
            Assert.That(model.Items.Select(item => item.IsLastShown.Value), Is.EqualTo(new[] { false, true }));
        }
        finally
        {
            window.Close();
        }

        void Click(Control control, MouseButton button = MouseButton.Left)
        {
            Point center = HeadlessTestHelpers.Center(control, window);
            window.MouseDown(center, button);
            window.MouseUp(center, button);
            HeadlessTestHelpers.Settle();
        }
    }
}
