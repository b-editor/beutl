using System.Numerics;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Particles;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.Editor.Services.LibraryThumbnails;

// The recipes of the built-in objects, in a frame of 1920 x 1080 units. Each moves what one sets on the object. An object
// left out has no look of its own, such as a video, a group or a script, and shows an icon.
internal static partial class BuiltInLibraryThumbnailRecipes
{
    private static readonly Color s_white = Color.FromRgb(0xEA, 0xEB, 0xED);

    private static void RegisterObjects()
    {
        RegisterFlatObjects();
        RegisterVisualizers();
        RegisterSolids();
        RegisterLights();
    }

    private static void RegisterFlatObjects()
    {
        LibraryThumbnailRecipes.Register<EllipseShape>((shape, context) =>
        {
            Center(shape, shape.Fill);
            context.Animate(shape.Width, p => 620 + (340 * Wave(p)));
            context.Animate(shape.Height, p => 620 - (100 * Wave(p)));
        });

        LibraryThumbnailRecipes.Register<RectShape>((shape, context) =>
        {
            Center(shape, shape.Fill);
            context.Animate(shape.Width, p => 560 + (420 * Wave(p)));
            context.Animate(shape.Height, p => 560 - (30 * Wave(p)));
        });

        LibraryThumbnailRecipes.Register<RoundedRectShape>((shape, context) =>
        {
            Center(shape, shape.Fill);
            shape.Width.Value = 980;
            shape.Height.Value = 530;
            context.Animate(shape.CornerRadius, p => new CornerRadius(230 * Wave(p)));
        });

        // A star that turns by one of its points, so that it starts over without a jump.
        LibraryThumbnailRecipes.Register<GeometryShape>((shape, context) =>
        {
            Center(shape, shape.Fill);
            shape.Data.Value = PathGeometry.Parse(CreateStar(340, 150));
            var turn = new RotationTransform();
            context.Animate(turn.Rotation, p => 72 * (p - 0.5f));
            shape.Transform.Value = turn;
        });

        // Its name in the user's language, typed letter by letter.
        LibraryThumbnailRecipes.Register<TextBlock>((text, context) =>
        {
            string name = GraphicsStrings.TextBlock;
            Center(text, text.Fill);
            text.FontWeight.Value = FontWeight.Bold;
            text.Size.Value = 330;
            context.Animate(text.Text, p => name[..Math.Clamp((int)(p * 3 * name.Length) + 1, 1, name.Length)]);
        });

        LibraryThumbnailRecipes.Register<ParticleEmitter>((emitter, _) =>
        {
            emitter.PrewarmDuration.Value = MediaTime.FromSeconds(3);
            emitter.EmissionRate.Value = 110;
            emitter.Lifetime.Value = 1.6f;
            emitter.LifetimeRandom.Value = 0.4f;
            emitter.Speed.Value = 1150;
            emitter.SpeedRandom.Value = 320;
            emitter.Direction.Value = -90;
            emitter.Spread.Value = 64;
            emitter.Gravity.Value = 1000;
            emitter.ParticleSize.Value = 84;
            emitter.SizeRandom.Value = 40;
            emitter.EndSizeMultiplier.Value = 0.3f;
            emitter.EndOpacityMultiplier.Value = 0;
            emitter.ParticleColor.Value = Color.FromRgb(0xFF, 0xD0, 0x6A);
            emitter.UseEndColor.Value = true;
            emitter.EndColor.Value = Color.FromRgb(0xF4, 0x3F, 0x5E);
            emitter.Transform.Value = new TranslateTransform(0, 430);
        });
    }

    private static void RegisterVisualizers()
    {
        LibraryThumbnailRecipes.Register<AudioWaveformDrawable>((waveform, _) =>
        {
            Center(waveform, waveform.Fill);
            waveform.Source.Value = new SampleMusic();
            waveform.Width.Value = 1500;
            waveform.Height.Value = 680;
            waveform.BarCount.Value = 56;
            waveform.Shape.Value = new MinMaxBarWaveformShape { BarWidth = { Value = 14 } };
        });

        LibraryThumbnailRecipes.Register<AudioSpectrumDrawable>((spectrum, _) =>
        {
            Center(spectrum, spectrum.Fill);
            spectrum.Source.Value = new SampleMusic();
            spectrum.Width.Value = 1500;
            spectrum.Height.Value = 680;
            spectrum.BarCount.Value = 26;
            spectrum.Shape.Value = new BarSpectrumShape { BarWidth = { Value = 38 } };
        });

        LibraryThumbnailRecipes.Register<AudioSpectrogramDrawable>((spectrogram, _) =>
        {
            Center(spectrogram, spectrogram.Fill);
            spectrogram.Source.Value = new SampleMusic();
            spectrogram.Width.Value = 1500;
            spectrogram.Height.Value = 760;
            spectrogram.WindowSeconds.Value = 2;
            spectrogram.TimeColumns.Value = 96;
        });
    }

    private static void RegisterSolids()
    {
        static Vector3 Tumble(float p) => new(28 + (360 * (p - 0.5f)), 0, 24);

        RegisterSolid<Cube3D>(2.1f, p => new Vector3(24, 38 + (90 * (p - 0.5f)), 0));
        RegisterSolid<Sphere3D>(3.4f, _ => default);
        RegisterSolid<Plane3D>(0.62f, p => new Vector3(-62, 0, 32 + (18 * MathF.Sin(p * MathF.Tau))));
        RegisterSolid<Cylinder3D>(2.6f, Tumble);
        RegisterSolid<Cone3D>(2.6f, Tumble);
        RegisterSolid<Torus3D>(3.1f, p => new Vector3(58 + (360 * (p - 0.5f)), 0, 18));
        RegisterSolid<Capsule3D>(3.7f, Tumble);

        // A picture on a card in space.
        LibraryThumbnailRecipes.Register<DrawableObject3D>((card, context) =>
        {
            card.Children.Add(LibraryThumbnailSamples.CreatePicture());
            card.Scale.Value = new Vector3(0.95f);
            context.Animate(card.Rotation, p => new Vector3(8, 34 * MathF.Cos((p - 0.5f) * MathF.Tau), 0));
        });

        LibraryThumbnailRecipes.Register<Extrusion3D>((solid, context) =>
        {
            var letters = new TextBlock
            {
                Text = { Value = "3D" },
                Size = { Value = 620 },
                FontWeight = { Value = FontWeight.Bold },
            };
            Center(letters, letters.Fill);
            context.Inputs.Add(letters);
            solid.Depth.Value = 170;
            solid.Material.Value = LibraryThumbnailSamples.CreateClay(LibraryThumbnailSamples.Clay);
            context.Animate(solid.Rotation, p => new Vector3(14, -30 + (30 * MathF.Sin((p - 0.5f) * MathF.Tau)), 0));
        });

        // Three solids that the camera goes back and forth in front of.
        LibraryThumbnailRecipes.Register<Scene3D>((scene, context) =>
        {
            static T Put<T>(T solid, float x, float z, float scale, Color color)
                where T : Object3D
            {
                solid.Position.Value = new Vector3(x, 0, z);
                solid.Scale.Value = new Vector3(scale);
                solid.Material.Value = LibraryThumbnailSamples.CreateClay(color);
                return solid;
            }

            scene.AmbientIntensity.Value = 0.3f;
            scene.Objects.Add(Put(new Cube3D(), -330, 60, 1.35f, Color.FromRgb(0x7A, 0xA7, 0xF7)));
            scene.Objects.Add(Put(new Sphere3D(), 20, -120, 1.9f, LibraryThumbnailSamples.Clay));
            scene.Objects.Add(Put(new Cone3D(), 350, 80, 1.7f, Color.FromRgb(0xF2, 0xB8, 0x5C)));
            scene.Lights.Add(LibraryThumbnailSamples.CreateStudioLight());
            var camera = new PerspectiveCamera();
            context.Animate(camera.Position, p => new Vector3(420 * MathF.Sin(p * MathF.Tau), -330, -1000 + (60 * Wave(p))));
            scene.Camera.Value = camera;
        });
    }

    private static void RegisterLights()
    {
        LibraryThumbnailRecipes.Register<DirectionalLight3D>((light, context) =>
        {
            light.Intensity.Value = 1.5f;
            context.Animate(light.Direction, p => new Vector3(1.1f * MathF.Cos(p * MathF.Tau), 1, 0.9f));
        });

        LibraryThumbnailRecipes.Register<PointLight3D>((light, context) =>
        {
            light.Intensity.Value = 2.6f;
            context.Animate(light.Position, p => new Vector3(
                420 * MathF.Cos(p * MathF.Tau), -120, -330 + (60 * MathF.Sin(p * MathF.Tau))));
        });

        LibraryThumbnailRecipes.Register<SpotLight3D>((light, context) =>
        {
            light.Intensity.Value = 6;
            light.InnerConeAngle.Value = 17;
            light.OuterConeAngle.Value = 23;
            light.Position.Value = new Vector3(0, -900, -200);
            context.Animate(light.Direction, p => new Vector3(0.22f * MathF.Cos(p * MathF.Tau), 1, 0.2f));
        });
    }

    private static void RegisterSolid<T>(float scale, Func<float, Vector3> rotation)
        where T : Object3D
    {
        LibraryThumbnailRecipes.Register<T>((solid, context) =>
        {
            solid.Material.Value = LibraryThumbnailSamples.CreateClay(LibraryThumbnailSamples.Clay);
            solid.Scale.Value = new Vector3(scale);
            context.Animate(solid.Rotation, rotation);
        });
    }

    // In the middle of the frame, in white, whatever the defaults are.
    private static void Center(Drawable drawable, IExpressionProperty<Brush?> fill)
    {
        drawable.AlignmentX.Value = AlignmentX.Center;
        drawable.AlignmentY.Value = AlignmentY.Center;
        fill.Value = new SolidColorBrush(s_white);
    }

    private static string CreateStar(double outer, double inner)
    {
        IEnumerable<string> points = Enumerable.Range(0, 10).Select(i =>
        {
            double angle = (i * Math.PI / 5) - (Math.PI / 2);
            double radius = i % 2 == 0 ? outer : inner;
            return FormattableString.Invariant(
                $"{outer + (radius * Math.Cos(angle)):0.##},{outer + (radius * Math.Sin(angle)):0.##}");
        });
        return $"M {string.Join(" L ", points)} Z";
    }
}
