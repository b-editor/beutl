using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The text of a field ends at its right edge, where the caret of an empty one has to fit as well.
[TestFixture]
public class PropertyFieldCaretTests
{
    [AvaloniaTest]
    public void A_field_shows_its_caret([Values] bool isEditor, [Values("", "a")] string text)
    {
        Control field = isEditor
            ? new StringEditor { EditorStyle = PropertyEditorStyle.Field, Header = "Name", Text = text }
            : new TextBox { Theme = (ControlTheme)Application.Current!.FindResource("PropertyFieldNamedTextBox")!, Tag = "Name", Text = text };
        var window = new Window { Content = field, Width = 260, Height = 60 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            TextBox box = field as TextBox ?? field.GetVisualDescendants().OfType<TextBox>().Single();
            box.CaretBrush = Brushes.Magenta;
            box.Focus();
            box.CaretIndex = text.Length;
            HeadlessTestHelpers.Render(3);

            Assert.That(CountMagentaPixels(window), Is.GreaterThan(8), "The caret is about as high as the text.");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static int CountMagentaPixels(Window window)
    {
        using WriteableBitmap frame = window.CaptureRenderedFrame()!;
        using ILockedFramebuffer pixels = frame.Lock();
        int count = 0;
        unsafe
        {
            for (int y = 0; y < pixels.Size.Height; y++)
            {
                byte* row = (byte*)pixels.Address + y * pixels.RowBytes;
                for (int x = 0; x < pixels.Size.Width; x++)
                {
                    // Red and blue change places between the formats of a frame.
                    if (row[x * 4] > 200 && row[x * 4 + 1] < 60 && row[x * 4 + 2] > 200) count++;
                }
            }
        }

        return count;
    }
}
