using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.ColorGradingProperties.Views;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class ColorGradingPropertiesEditorTests
{
    // A new editor takes its first state without motion: collapsed, its list is hidden from the first frame instead of
    // being drawn and fading out. Opening and closing it then works as in the property tab's other editors.
    [AvaloniaTest]
    public async Task A_new_editor_starts_collapsed_without_fading_and_then_opens_and_closes()
    {
        var editor = new ColorGradingPropertiesEditor();
        ToggleButton toggle = editor.FindControl<ToggleButton>("expandProps")!;
        ItemsControl list = editor.FindControl<ItemsControl>("propsItemsControl")!;
        var window = new Window
        {
            Content = editor,
            Width = 400,
            Height = 400,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(list.IsVisible, Is.False, "The collapsed list was drawn.");
                Assert.That(list.Opacity, Is.EqualTo(1), "The list was left part way through a fade.");
            });

            toggle.IsChecked = true;
            HeadlessTestHelpers.Render();
            Assert.That(list.IsVisible, Is.True, "The list did not open.");

            toggle.IsChecked = false;
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return !list.IsVisible;
                },
                message: "The list did not close."
            );
            Assert.That(list.Opacity, Is.EqualTo(1), "The closed list kept its faded opacity.");
        }
        finally
        {
            window.Close();
        }
    }
}
