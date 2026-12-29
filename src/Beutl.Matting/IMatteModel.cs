using Beutl.Media.Mattes;
using SkiaSharp;

namespace Beutl.Matting;

// Finds the subjects of a picture. It is used from one thread at a time.
internal interface IMatteModel : IDisposable
{
    // The side of the mattes that every model makes. Smaller ones lose people that are small in the frame altogether.
    const int Side = 768;

    // The longer side of the pictures that the models are given at most. More than the models look at gains nothing.
    const int MaxPictureSide = 1280;

    // Find looks at an opaque picture in sRGB with 8 bits a channel, red first.
    BackgroundMatte Find(SKBitmap picture);
}

// What a matte was made with. The names are in the names of the files, so they stay, and a model that finds something else gets a new one.
//
// BiRefNet has two: on a computer that can choose, what it made for the accuracy High is not what Standard shows. What it made for
// Standard comes from a computer that has no other model.
internal static class MatteModelNames
{
    public const string Vision = "vision1";
    public const string BiRefNet = "birefnet1";
    public const string BiRefNetForStandard = "birefnet1s";

    // EdgeTAM, which follows picked subjects. The mattes of picked subjects are of it and of one of the models above.
    public const string Tracker = "edgetam1";

    public static bool IsBiRefNet(string name) => name is BiRefNet or BiRefNetForStandard;

    // What a download of the model has to bring for picked subjects as well.
    public static string WithTracker(string model) => $"{model}+{Tracker}";

    public static bool NeedsTracker(string name) => name.Split('+').Contains(Tracker);

    // Whether the downloads of the two have a part in common. Vision comes with macOS, and the runtime that several of them need is
    // looked after where they are made.
    public static bool ShareDownload(string one, string other)
        => one.Split('+').Any(part => part != Vision && other.Split('+').Any(with => part == with || (IsBiRefNet(part) && IsBiRefNet(with))));
}
