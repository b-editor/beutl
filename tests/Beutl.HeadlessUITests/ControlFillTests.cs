using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Beutl.Configuration;
using Beutl.Controls.Styling;
using FluentAvalonia.Styling;

namespace Beutl.HeadlessUITests;

// The boxes, buttons and switches of every screen take the faint fills of the fields in the property panel. Dark is the border
// theme here, whose own keys would win over these.
[TestFixture]
public sealed class ControlFillTests
{
    private static FluentAvaloniaTheme Fluent => Application.Current!.Styles.OfType<FluentAvaloniaTheme>().Single();

    [AvaloniaTest]
    public void Every_key_is_one_that_FluentAvalonia_has_and_gives_the_brush_of_a_field([Values] bool light)
    {
        ThemeVariant theme = light ? ThemeVariant.Light : ThemeVariant.Dark;
        Application app = Application.Current!;
        Assert.Multiple(() =>
        {
            foreach ((string key, string brush) in ControlFillResources.Brushes)
            {
                Assert.That(Fluent.TryGetResource(key, theme, out _), Is.True, $"FluentAvalonia has no {key}.");
                Assert.That(app.TryGetResource(brush, theme, out object? expected), Is.True, brush);
                Assert.That(app.TryGetResource(key, theme, out object? actual), Is.True, key);
                Assert.That(actual, Is.SameAs(expected), key);
            }
        });
    }

    // It draws borders, which are all that shows a box there. Only the outline of the box being edited is not its own.
    [AvaloniaTest]
    public void High_contrast_keeps_the_brushes_of_FluentAvalonia()
    {
        ThemeVariant theme = FluentAvaloniaTheme.HighContrastTheme;
        Assert.Multiple(() =>
        {
            foreach (string key in ControlFillResources.Brushes.Keys.Except(["TextControlBorderBrushFocused"]))
            {
                Fluent.TryGetResource(key, theme, out object? expected);
                Application.Current!.TryGetResource(key, theme, out object? actual);
                Assert.That(actual, Is.Not.Null.And.SameAs(expected), key);
            }
        });
    }

    // They include only a part of Beutl's styles.
    [AvaloniaTest]
    public void The_package_tools_have_the_same_fills()
    {
        var tools = new PackageTools.UI.App(new GlobalConfiguration());
        tools.Initialize();
        Assert.Multiple(() =>
        {
            foreach ((string key, string brush) in ControlFillResources.Brushes)
            {
                Assert.That(tools.Resources.TryGetResource(key, ThemeVariant.Dark, out object? actual), Is.True, key);
                // The fills take the brushes of the running app, which is that of the tests here.
                Assert.That(tools.TryGetResource(brush, ThemeVariant.Dark, out _), Is.True, brush);
                Application.Current!.TryGetResource(brush, ThemeVariant.Dark, out object? expected);
                Assert.That(actual, Is.SameAs(expected), key);
            }
        });
    }
}
