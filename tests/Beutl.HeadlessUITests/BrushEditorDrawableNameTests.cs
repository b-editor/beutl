using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class BrushEditorDrawableNameTests
{
    [AvaloniaTest]
    public void The_window_names_what_the_brush_draws_and_asks_for_a_file_once_that_is_nothing()
    {
        var brush = new DrawableBrush { Drawable = { Value = new EllipseShape() } };
        var shape = new RectShape { Fill = { Value = brush } };
        using var history = new HistoryScope(shape);
        using var viewModel = new BrushEditorViewModel(
            new SimplePropertyAdapter<Brush?>((SimpleProperty<Brush?>)shape.Fill, shape));
        viewModel.Accept(ServiceVisitor.WithExtensions(history.History));
        var editor = new BrushEditor { DataContext = viewModel };
        var window = new Window { Content = editor, Width = 480, Height = 600 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            editor.BrushPreviewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render();
            Assert.That(Shown(), Is.EqualTo((GraphicsStrings.EllipseShape, false)));

            brush.Drawable.Value = null;
            Assert.That(Shown(), Is.EqualTo((StatusStrings.None, true)));

            // A brush set while the window is open is followed as well.
            var next = new DrawableBrush { Drawable = { Value = new EllipseShape() } };
            shape.Fill.Value = next;
            Assert.That(Shown(), Is.EqualTo((GraphicsStrings.EllipseShape, false)));
            next.Drawable.Value = null;
            Assert.That(Shown(), Is.EqualTo((StatusStrings.None, true)));
        }
        finally
        {
            window.Close();
        }

        (object? Name, bool AsksForFile) Shown()
        {
            HeadlessTestHelpers.Render();
            BrushFieldsView fields = window.GetVisualDescendants().OfType<BrushFieldsView>().Single();
            return (fields.FindControl<DropDownButton>("drawableButton")!.Content, fields.FindControl<Button>("chooseFileButton")!.IsEffectivelyVisible);
        }
    }
}
