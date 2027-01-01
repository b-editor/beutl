using System.Numerics;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Serialization;

namespace Beutl.Editor.Services.LibraryThumbnails;

// The pictures the library's thumbnails show types on where the project has no content: a sample of each
// LibraryThumbnailSample for filter effects, and two clips for transitions. They were generated for Beutl with an
// image model. They are drawn in a 1920 x 1080 frame, the size most projects use, so a recipe's sizes look in a
// thumbnail as they would in a project.
internal static class LibraryThumbnailSamples
{
    public static readonly PixelSize FrameSize = new(1920, 1080);

    public static readonly Color BackdropTop = Color.FromRgb(0x2E, 0x31, 0x3A);

    public static readonly Color BackdropBottom = Color.FromRgb(0x15, 0x16, 0x1A);

    // The pictures are kept at two thirds of the size they cover in the frame: a whole frame is 1280 x 720 pixels,
    // four times a thumbnail's width, as captured content is at most.
    private const float PixelsPerUnit = 2f / 3;

    private static readonly Lock s_lock = new();
    private static readonly Dictionary<string, ImageSource> s_sources = [];

    // What the samples are shown over: a dark ground the effect leaves alone, so what an effect adds around a cut-out,
    // such as a shadow or an outline, shows against it, and a transition that fades through nothing fades through it.
    public static Drawable CreateBackdrop(PixelSize frameSize)
    {
        return new RectShape
        {
            Width = { Value = frameSize.Width },
            Height = { Value = frameSize.Height },
            Fill = { Value = CreateVerticalGradient(BackdropTop, BackdropBottom) },
        };
    }

    // The picture a filter effect applies to, centred, in a group the effect goes on, so a recipe can move it as a
    // whole and the effect sees one picture.
    public static DrawableGroup CreateEffectSubject(LibraryThumbnailSample sample)
    {
        var subject = new DrawableGroup();
        subject.Children.Add(CreateImage(GetFileName(sample)));
        return subject;
    }

    // One side of a transition: a whole frame of colors of its own, so where each side is and which way a transition
    // moves read at a glance.
    public static Drawable CreateClip(bool incoming) => CreateClip(incoming, FrameSize);

    // The same, for a frame of 16:9 in another size.
    public static Drawable CreateClip(bool incoming, PixelSize frame)
    {
        return CreateImage(GetClipFileName(incoming), frame.Width / (float)FrameSize.Width);
    }

    // The light and the scene that a solid is shown in.
    public static EngineObject[] CreateStage()
    {
        return [CreateStudioLight(), new Scene3D { AmbientIntensity = { Value = 0.3f } }];
    }

    public static DirectionalLight3D CreateStudioLight()
    {
        return new DirectionalLight3D
        {
            Direction = { Value = new Vector3(0.6f, 1, 0.9f) },
            Intensity = { Value = 1.6f },
        };
    }

    // A ball on a floor, lit by light alone but for a little of the surroundings.
    public static Scene3D CreateLitScene(Light3D light)
    {
        var scene = new Scene3D { AmbientIntensity = { Value = 0.13f } };
        scene.Objects.Add(new Plane3D
        {
            Scale = { Value = new Vector3(14) },
            Position = { Value = new Vector3(0, 230, 0) },
            Rotation = { Value = new Vector3(180, 0, 0) },
            Material =
            {
                Value = new PBRMaterial
                {
                    Albedo = { Value = Color.FromRgb(0x6E, 0x74, 0x82) },
                    Roughness = { Value = 0.8f },
                    DoubleSided = { Value = true },
                }
            },
        });
        scene.Objects.Add(new Sphere3D
        {
            Scale = { Value = new Vector3(2.3f) },
            Material = { Value = CreateClay(Clay) },
        });
        light.CastsShadow.Value = true;
        scene.Lights.Add(light);
        scene.Camera.Value = new PerspectiveCamera
        {
            Position = { Value = new Vector3(0, -420, -1050) },
            Target = { Value = new Vector3(0, 40, 0) },
        };
        return scene;
    }

    public static readonly Color Clay = Color.FromRgb(0xE4, 0xE7, 0xEE);

    // The plain material of the sample solids.
    public static PBRMaterial CreateClay(Color color)
    {
        return new PBRMaterial
        {
            Albedo = { Value = color },
            Roughness = { Value = 0.42f },
            DoubleSided = { Value = true },
        };
    }

    // The landscape on its own, for an object that holds a picture.
    public static SourceImage CreatePicture()
        => LibraryThumbnailRenderer.CreateImage(GetSource(LibraryThumbnailSample.Landscape), 100, 100);

    // The source of a sample's picture, for tests.
    internal static ImageSource GetSource(LibraryThumbnailSample sample) => GetSource(GetFileName(sample));

    // The source of a transition's clip, for tests.
    internal static ImageSource GetClipSource(bool incoming) => GetSource(GetClipFileName(incoming));

    private static string GetClipFileName(bool incoming) => incoming ? "transition-b.webp" : "transition-a.webp";

    private static string GetFileName(LibraryThumbnailSample sample)
    {
        return sample switch
        {
            LibraryThumbnailSample.NightLights => "night.webp",
            LibraryThumbnailSample.GreenScreen => "greenscreen.webp",
            LibraryThumbnailSample.Object => "object.webp",
            LibraryThumbnailSample.Text => "text.webp",
            LibraryThumbnailSample.Shapes => "shapes.webp",
            _ => "landscape.webp",
        };
    }

    // A picture at the size it covers in the frame, centred; thumbnails share one decoded copy while any draws it.
    private static SourceImage CreateImage(string fileName, float scale = 1)
    {
        return LibraryThumbnailRenderer.CreateImage(GetSource(fileName), scale * 100 / PixelsPerUnit, scale * 100 / PixelsPerUnit);
    }

    // The picture is read into memory once, and thumbnails decode it from there, as captured content is.
    private static ImageSource GetSource(string fileName)
    {
        lock (s_lock)
        {
            if (!s_sources.TryGetValue(fileName, out ImageSource? source))
            {
                using Stream stream = typeof(LibraryThumbnailSamples).Assembly.GetManifestResourceStream(
                        $"LibraryThumbnailSamples/{fileName}")
                    ?? throw new InvalidOperationException($"The sample picture {fileName} is not in the assembly.");
                using var bytes = new MemoryStream();
                stream.CopyTo(bytes);
                source = ImageSource.Open(UriHelper.CreateBase64DataUri("image/webp", bytes.ToArray()));
                s_sources.Add(fileName, source);
            }

            return source;
        }
    }

    private static LinearGradientBrush CreateVerticalGradient(Color top, Color bottom)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = { Value = new RelativePoint(0.5f, 0, RelativeUnit.Relative) },
            EndPoint = { Value = new RelativePoint(0.5f, 1, RelativeUnit.Relative) },
        };
        brush.GradientStops.Add(new GradientStop(top, 0));
        brush.GradientStops.Add(new GradientStop(bottom, 1));
        return brush;
    }
}
