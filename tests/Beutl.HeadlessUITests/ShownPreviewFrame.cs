using Beutl.Controls;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

// The frame that a preview view shows. The view takes a new frame by a binding of its own, on the UI thread, so it can
// come after AfterRendered and after a status that an earlier render left. Until then the view holds the frame before,
// which the new render has disposed.
internal static class ShownPreviewFrame
{
    // Waits until the view shows the player's latest frame and returns a reference to it, which the caller disposes.
    public static async Task<Ref<Bitmap>> WaitAsync(PlayerView view, PlayerViewModel player, TimeSpan? timeout = null)
    {
        var image = (BitmapView)view.image;
        Ref<Bitmap>? frame = null;
        await HeadlessTestHelpers.WaitUntilAsync(
            () => ReferenceEquals(image.Source, player.EditorPreviewImage.Value)
                  && (frame = image.Source?.TryClone()) is not null,
            timeout, "The latest preview frame should be shown.");
        return frame!;
    }
}
