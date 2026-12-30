using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;

namespace Beutl.Controls;

// The automation peer of FAItemsRepeater throws when it is asked for its children while the repeater has none, as the ones
// in the templates of FANavigationView and FABreadcrumbBar often do. On macOS, where VoiceOver and other apps read the
// windows, that ends Beutl. So each repeater gets a peer that answers.
internal static class RepeaterAutomation
{
    private static bool s_installed;

    public static void Install()
    {
        if (s_installed) return;

        s_installed = true;
        // A repeater comes into its parent before anything can ask for its peer.
        Visual.VisualParentProperty.Changed.AddClassHandler<FAItemsRepeater>((repeater, _) => GetPeer(repeater) ??= new Peer(repeater));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_automationPeer")]
    private static extern ref AutomationPeer? GetPeer(Control control);

    private sealed class Peer(FAItemsRepeater owner) : FAItemsRepeaterAutomationPeer(owner)
    {
        protected override IReadOnlyList<AutomationPeer> GetChildrenCore()
            => Owner.GetVisualChildren().Any() ? base.GetChildrenCore() : [];
    }
}
