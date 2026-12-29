using Avalonia;
using FluentAvalonia.UI.Controls;

namespace Beutl.Controls;

/// <summary>
/// A content dialog for content that needs more room than <see cref="FAContentDialog"/> gives it. The dialog takes
/// <see cref="DialogWidth"/> by <see cref="DialogHeight"/> and shrinks with a smaller window, and its content fills
/// that size and scrolls its own parts. With <see cref="FitsContentHeight"/> it is only as high as its content.
/// <see cref="FooterContent"/> sits at the left of the buttons, which keep to the right with the primary button last.
/// </summary>
public partial class LargeContentDialog : FAContentDialog
{
    /// <summary>Gets or sets the width the dialog takes when the window has room for it.</summary>
    [GeneratedStyledProperty(DefaultValue = 800d)]
    public partial double DialogWidth { get; set; }

    /// <summary>Gets or sets the height the dialog takes when the window has room for it.</summary>
    [GeneratedStyledProperty(DefaultValue = 600d)]
    public partial double DialogHeight { get; set; }

    /// <summary>
    /// Gets or sets whether the dialog is only as high as its content, up to <see cref="DialogHeight"/>.
    /// </summary>
    [GeneratedStyledProperty]
    public partial bool FitsContentHeight { get; set; }

    /// <summary>Gets or sets what the dialog shows at the left of its buttons, such as an option for the action.</summary>
    [GeneratedStyledProperty]
    public partial object? FooterContent { get; set; }

    protected override Type StyleKeyOverride => typeof(LargeContentDialog);
}
