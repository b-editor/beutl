using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// Whatever opens a SimpleColorPickerFlyout, what it applies joins the recent colors.
[TestFixture]
public sealed class SimpleColorPickerFlyoutTests
{
    public enum End
    {
        Accept,
        Enter,
        Cancel,
    }

    [AvaloniaTest]
    [TestCase(true, End.Accept, true)]
    [TestCase(true, End.Enter, true)]
    [TestCase(true, End.Cancel, false)]
    [TestCase(false, End.Cancel, true)]
    public void The_applied_color_joins_the_recent_colors(bool buttons, End end, bool recorded)
    {
        var palettes = new ColorPaletteService(new ColorPaletteServiceTests.TestPreferences());
        var anchor = new Button { Content = "Color" };
        var window = new Window
        {
            Content = anchor,
            Width = 400,
            Height = 700,
        };
        ColorPaletteService.SetService(window, palettes);
        var flyout = new SimpleColorPickerFlyout();
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            flyout.ColorPicker.Color = Colors.Red;
            flyout.ShowHideButtons(buttons);
            flyout.ShowAt(anchor);
            HeadlessTestHelpers.Render(3);
            SimpleColorPickerFlyoutPresenter presenter = window
                .OpenedPopups.Select(popup => popup.Child)
                .OfType<SimpleColorPickerFlyoutPresenter>()
                .Single();

            flyout.ColorPicker.Color = Colors.Teal;
            switch (end)
            {
                case End.Accept:
                    Click("AcceptButton");
                    break;
                case End.Enter:
                    Assert.That(flyout.ColorPicker.Focus(), Is.True);
                    window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                    break;
                default:
                    Click(buttons ? "DismissButton" : "CloseButton");
                    break;
            }

            HeadlessTestHelpers.Render(3);

            Assert.Multiple(() =>
            {
                Assert.That(flyout.IsOpen, Is.False);
                Assert.That(palettes.RecentColors, Is.EqualTo(recorded ? new[] { Colors.Teal } : []));
            });

            void Click(string name) =>
                HeadlessTestHelpers.Click(
                    presenter.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name)
                );
        }
        finally
        {
            window.Close();
        }
    }
}
