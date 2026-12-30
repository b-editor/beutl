using Beutl.Media;
using Beutl.Media.Source;

namespace Beutl.Editor.Services;

// How a picture that a person puts on the frame starts: all of a video is to be seen, and all of an image or a scene that is larger
// than the frame. A smaller one, such as a logo, keeps the size it was made in.
internal static class InitialFrameFit
{
    public const FrameFit Video = FrameFit.Fit;

    public static FrameFit Of(ImageSource image, PixelSize frame)
        => image.ReadSize() is { } size ? Of(size, frame) : FrameFit.None;

    public static FrameFit Of(PixelSize picture, PixelSize frame)
        => picture.Width > frame.Width || picture.Height > frame.Height ? FrameFit.Fit : FrameFit.None;
}
