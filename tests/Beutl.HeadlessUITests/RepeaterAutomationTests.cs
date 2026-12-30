using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Pages;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// VoiceOver reads the controls of a window through their automation peers, and so do apps that arrange windows on macOS.
[TestFixture, NonParallelizable]
public sealed class RepeaterAutomationTests
{
    [AvaloniaTest]
    public void The_settings_can_be_read()
    {
        using var model = TestShell.MainViewModel.CreateSettingsDialog();
        var dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = model;
        try
        {
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            FAItemsRepeater[] repeaters = [.. dialog.GetVisualDescendants().OfType<FAItemsRepeater>()];
            Assert.That(repeaters.Any(repeater => !repeater.GetVisualChildren().Any()), Is.True, "Nothing here is empty any more.");
            // Those that are out of sight are asked too, once they have been in sight.
            foreach (FAItemsRepeater repeater in repeaters)
                ReadAll(repeater);
            ReadAll(dialog);
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void A_repeater_can_be_read_before_its_first_layout()
    {
        var bar = new FABreadcrumbBar { ItemsSource = new[] { "a" } };
        var window = new Window { Content = bar, Width = 300, Height = 100 };
        try
        {
            window.ApplyTemplate();
            bar.ApplyTemplate();
            AutomationPeer repeater = ControlAutomationPeer.CreatePeerForElement(bar.GetVisualDescendants().OfType<FAItemsRepeater>().Single());
            Assert.That(repeater.GetChildren(), Is.Empty);

            window.Show();
            HeadlessTestHelpers.Render(3);
            Assert.That(repeater.GetChildren(), Is.Not.Empty);
        }
        finally
        {
            window.Close();
        }
    }

    internal static void ReadAll(Control control) => ReadAll(ControlAutomationPeer.CreatePeerForElement(control));

    private static void ReadAll(AutomationPeer peer)
    {
        foreach (AutomationPeer child in peer.GetChildren())
            ReadAll(child);
    }
}
