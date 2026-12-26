using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace Beutl.Controls;

/// <summary>
/// Keeps live-region announcements enabled without passing an empty name to
/// Avalonia.Native on macOS, where that name becomes a nil NSDictionary value.
/// </summary>
public partial class SafeLiveRegionTextBlock : TextBlock
{
    // Set in place of Text for a message that goes as the block leaves over a moment: the text stays until the block has
    // hidden, and goes then, so that the same message is announced when it comes again.
    [GeneratedStyledProperty]
    public partial string? Message { get; set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (
            change.Property == MessageProperty
                ? !string.IsNullOrEmpty(Message) || !IsVisible
                : change.Property == IsVisibleProperty && !IsVisible && IsSet(MessageProperty)
        )
        {
            // A message that comes back before the block has hidden finds its own text there. Only a change is announced.
            if (change.Property == MessageProperty && Text == Message)
                SetCurrentValue(TextProperty, null);
            SetCurrentValue(TextProperty, Message);
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new SafeLiveRegionTextBlockAutomationPeer(this);

    private sealed class SafeLiveRegionTextBlockAutomationPeer(TextBlock owner) : TextBlockAutomationPeer(owner)
    {
        protected override string? GetNameCore()
        {
            string? name = base.GetNameCore();
            return OperatingSystem.IsMacOS() && string.IsNullOrEmpty(name) ? "\u200B" : name;
        }
    }
}
