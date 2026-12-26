using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.Services;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

// What every filter effect of the library owes the renderer, checked on the effects that draw on the CPU with Skia:
// a part of its picture is the same part of the whole picture, an effect set to change nothing changes nothing, and
// what it declares about placement is written down, so that a change to it shows up in a review.
[TestFixture]
public sealed class BuiltInFilterEffectContractTests
{
    private const float Tolerance = 2f / 255f;
    private static readonly Size s_frame = new(64, 48);

    // The color the gradient of the shape starts with.
    private static readonly Color s_shapeColor = Color.FromArgb(255, 220, 80, 40);

    // Parts of the frame with edges at fractions of a pixel: inside the content, and across its two corners.
    private static readonly Rect[] s_regions =
    [
        new(27.3f, 20.6f, 8.4f, 6.2f),
        new(18.4f, 13.5f, 11.3f, 9.8f),
        new(33.7f, 24.2f, 17.1f, 19.3f),
    ];

    private const string Gpu = "Its shader needs a GPU texture, so the CPU cannot draw it.";

    // The effects the pictures are not compared for, with the reason.
    private static readonly Dictionary<Type, string> s_leftOut = new()
    {
        [typeof(Bloom)] = Gpu,
        [typeof(Bokeh)] = Gpu,
        [typeof(EdgeDetection)] = Gpu,
        [typeof(GLSLScriptEffect)] = Gpu,
        [typeof(LensChromaticAberration)] = Gpu,
        [typeof(LightRays)] = Gpu,
        [typeof(PixelSortEffect)] = Gpu,
        [typeof(RadialBlur)] = Gpu,
        [typeof(RepeatEffect)] = Gpu,
        [typeof(Sharpen)] = Gpu,
        [typeof(WaveRefraction)] = Gpu,
        [typeof(NodeGraphFilterEffect)] = "It draws only through its own render node, from the graph a user builds.",
    };

    // Settings under which an effect that changes nothing by default does its work, so that there is a picture to compare.
    private static readonly Dictionary<Type, Action<FilterEffect>> s_settings = new()
    {
        [typeof(Blur)] = e => ((Blur)e).Sigma.Value = new Size(2, 1.5f),
        [typeof(Brightness)] = e => ((Brightness)e).Amount.Value = 150,
        [typeof(ChromaKey)] = e =>
        {
            var effect = (ChromaKey)e;
            effect.Color.Value = s_shapeColor;
            (effect.HueRange.Value, effect.SaturationRange.Value) = (40, 40);
        },
        [typeof(Clipping)] = e => (((Clipping)e).Left.Value, ((Clipping)e).Bottom.Value) = (2.3f, 1.6f),
        [typeof(ColorGrading)] = e => ((ColorGrading)e).Contrast.Value = 50,
        // It compares brightness, which hardly changes over the shape.
        [typeof(ColorKey)] = e => (((ColorKey)e).Color.Value, ((ColorKey)e).Range.Value) = (s_shapeColor, 0.5f),
        // Even offsets: at 1.5x an odd one comes to half a pixel, and which pixel is read then depends on rounding (#6081).
        [typeof(ColorShift)] = e =>
            (((ColorShift)e).RedOffset.Value, ((ColorShift)e).BlueOffset.Value) = (
                new PixelPoint(4, 2),
                new PixelPoint(-2, -2)
            ),
        [typeof(CornerPin)] = e => ((CornerPin)e).TopLeft.Value = new RelativePoint(0.2f, 0.1f, RelativeUnit.Relative),
        [typeof(CSharpScriptEffect)] = e => ((CSharpScriptEffect)e).Script.Value = "Context.Blur(new Size(2, 2));",
        [typeof(Curves)] = e =>
            ((Curves)e).MasterCurve.Value = new CurveMap([
                new CurveControlPoint(0, 0),
                new CurveControlPoint(0.4f, 0.8f),
                new CurveControlPoint(1, 1),
            ]),
        // An effect with nothing in it does nothing, so it delays one.
        [typeof(DelayAnimationEffect)] = e =>
            ((DelayAnimationEffect)e).Effect.Value = new Blur { Sigma = { Value = new Size(2, 1.5f) } },
        [typeof(Dilate)] = e => (((Dilate)e).RadiusX.Value, ((Dilate)e).RadiusY.Value) = (2, 1),
        [typeof(DisplacementMapEffect)] = e =>
        {
            var effect = (DisplacementMapEffect)e;
            effect.DisplacementMap.Value = Brushes.White;
            effect.Transform.Value = new DisplacementMapTranslateTransform { X = { Value = 3 }, Y = { Value = 2 } };
        },
        [typeof(Erode)] = e => (((Erode)e).RadiusX.Value, ((Erode)e).RadiusY.Value) = (1, 1),
        [typeof(FlatShadow)] = e =>
        {
            var effect = (FlatShadow)e;
            effect.Brush.Value = Brushes.White;
            (effect.Angle.Value, effect.Length.Value) = (30, 5);
        },
        [typeof(Gamma)] = e => ((Gamma)e).Amount.Value = 50,
        [typeof(HighContrast)] = e => ((HighContrast)e).Contrast.Value = 50,
        [typeof(HueRotate)] = e => ((HueRotate)e).Angle.Value = 90,
        [typeof(Lighting)] = e => ((Lighting)e).Multiply.Value = Colors.Gray,
        [typeof(LutEffect)] = e => ((LutEffect)e).Source.Value = SwappingLut(),
        [typeof(MeshWarp)] = e =>
            ((MeshWarp)e).Mesh.Value = MeshWarpGrid.Default.WithPoint(2, 2, new Point(0.6f, 0.4f)),
        [typeof(OpacityEffect)] = e => ((OpacityEffect)e).Opacity.Value = 50,
        [typeof(PathFollowEffect)] = e =>
        {
            var effect = (PathFollowEffect)e;
            effect.Geometry.Value = PathGeometry.Parse("M 0 0 L 12 6");
            effect.Progress.Value = 50;
        },
        [typeof(Puppet)] = e =>
        {
            var effect = (Puppet)e;
            effect.Pins.Add(Pin(new Point(2, 6), new Point(2, 6)));
            effect.Pins.Add(Pin(new Point(13, 6), new Point(14, 9)));
        },
        [typeof(RangeAnimatorEffect)] = e => ((RangeAnimatorEffect)e).Position.Value = new Point(3, 2),
        [typeof(Saturate)] = e => ((Saturate)e).Amount.Value = 30,
        [typeof(SKSLScriptEffect)] = e =>
            ((SKSLScriptEffect)e).Script.Value =
                "uniform shader src; half4 main(float2 p) { return src.eval(p + float2(2, 1)).bgra; }",
        [typeof(StrokeEffect)] = e =>
            ((StrokeEffect)e).Pen.Value = new Pen { Brush = { Value = Brushes.White }, Thickness = { Value = 3 } },
        [typeof(Threshold)] = e => ((Threshold)e).Value.Value = 15,
        [typeof(TransformEffect)] = e => ((TransformEffect)e).Transform.Value = new RotationTransform(20),
    };

    // The effects that leave a still, plain shape as it was however they are set.
    private static readonly Dictionary<Type, string> s_leaveAShape = new()
    {
        [typeof(PartsSplitEffect)] = "A shape is one part, which it leaves as it was.",
        [typeof(DepthMask)] = "It masks by depth, which a flat shape has none of.",
        [typeof(LayerEffect)] = "It only gathers its targets into one, which a single shape already is.",
        [typeof(MotionBlur)] = "It blurs what moves, and the shape stands still.",
        [typeof(SteppedMotion)] = "It holds the time of what moves, and the shape stands still.",
    };

    // Where a part is known to differ from the whole, by the input the effect is given and whether a script follows it,
    // with the issue that tracks each.
    private static readonly Dictionary<(Type Effect, string Input, bool Followed), string> s_knownDifferences = new()
    { };

    // Settings under which each effect changes nothing, where its default instance does not already.
    private static readonly Dictionary<Type, Action<FilterEffect>> s_changingNothing = new()
    {
        [typeof(BlendEffect)] = e => ((BlendEffect)e).BlendMode.Value = BlendMode.Dst,
        [typeof(DiagonalClipping)] = e => ((DiagonalClipping)e).Width.Value = 1000,
        [typeof(DropShadow)] = e => ((DropShadow)e).Color.Value = Colors.Transparent,
        [typeof(Echo)] = e => ((Echo)e).Count.Value = 0,
        [typeof(FilmGrain)] = e => ((FilmGrain)e).Amount.Value = 0,
        [typeof(InnerShadow)] = e => ((InnerShadow)e).Color.Value = Colors.Transparent,
        [typeof(Invert)] = e => ((Invert)e).Amount.Value = 0,
        [typeof(LumaKey)] = e => (((LumaKey)e).Lower.Value, ((LumaKey)e).Softness.Value) = (0, 0),
        [typeof(MosaicEffect)] = e => ((MosaicEffect)e).TileSize.Value = default,
        [typeof(Negaposi)] = e => ((Negaposi)e).Strength.Value = 0,
        [typeof(PolarCoordinates)] = e => ((PolarCoordinates)e).Amount.Value = 0,
        [typeof(ShakeEffect)] = e => (((ShakeEffect)e).StrengthX.Value, ((ShakeEffect)e).StrengthY.Value) = (0, 0),
        [typeof(SplitEffect)] = e =>
            (((SplitEffect)e).HorizontalDivisions.Value, ((SplitEffect)e).VerticalDivisions.Value) = (1, 1),
        [typeof(Vignette)] = e => ((Vignette)e).Amount.Value = 0,
    };

    // The effects that no setting makes change nothing, with the reason.
    private static readonly Dictionary<Type, string> s_alwaysChanges = new()
    {
        [typeof(TextOnPathEffect)] = "It moves text only, and redraws anything else on whole pixels.",
        [typeof(LumaColor)] = "It has no setting: it always writes the luminance.",
        [typeof(Threshold)] = "It writes a grey as both color and alpha, at a Strength of zero too.",
        [typeof(ToneMapping)] = "Every operator maps the tones.",
    };

    // The effects known to change their input when they are set to change nothing, with the issue that tracks each.
    private static readonly Dictionary<Type, string> s_knownToChange = new() { };

    // What each effect records under the settings above, each item with what it declares. The executor relies on these
    // to keep content in place and to draw only a part, so a change here needs the two tests above to hold.
    private static readonly Dictionary<Type, string> s_declarations = new()
    {
        [typeof(BlendEffect)] = "CustomEffect(KeepsPlacement, Options=KeepsPlacement)",
        [typeof(Bloom)] = "ShaderGraph",
        [typeof(Blur)] = "Skia(KeepsPlacement, SamplingBounds)",
        [typeof(Bokeh)] = "ShaderGraph",
        [typeof(Brightness)] = "Shader(KeepsPlacement)",
        [typeof(CSharpScriptEffect)] = "Skia(KeepsPlacement, SamplingBounds)",
        [typeof(ChromaKey)] = "Shader(KeepsPlacement)",
        [typeof(Clipping)] = "CustomEffect(KeepsPlacement, Options=KeepsPlacement)",
        [typeof(ColorGrading)] = "Shader(KeepsPlacement)",
        [typeof(ColorKey)] = "Shader(KeepsPlacement)",
        [typeof(ColorShift)] = "Shader",
        [typeof(CornerPin)] = "CustomEffect(Options=AcceptsMaterializedTargets)",
        [typeof(Curves)] = "Shader(KeepsPlacement)",
        [typeof(DelayAnimationEffect)] = "CustomEffect(Options=AcceptsMaterializedTargets)",
        [typeof(DepthMask)] = "",
        [typeof(DiagonalClipping)] = "Shader",
        [typeof(Dilate)] = "Skia(KeepsPlacement, SamplingBounds)",
        [typeof(DisplacementMapEffect)] = "Shader",
        [typeof(DropShadow)] = "Skia(KeepsPlacement, SamplingBounds)",
        [typeof(Echo)] = "",
        [typeof(EdgeDetection)] = "ShaderGraph",
        [typeof(Erode)] = "Skia(KeepsPlacement, SamplingBounds)",
        [typeof(FilmGrain)] = "Shader",
        [typeof(FlatShadow)] = "CustomEffect(KeepsPlacement, Options=KeepsPlacement, ReusesWorkForUnchangedInput)",
        [typeof(GLSLScriptEffect)] = "ShaderGraph",
        [typeof(Gamma)] = "Shader(KeepsPlacement)",
        [typeof(HighContrast)] = "Shader(KeepsPlacement)",
        [typeof(HueRotate)] = "Shader(KeepsPlacement)",
        [typeof(InnerShadow)] = "CustomEffect(KeepsPlacement, Options=KeepsPlacement)",
        [typeof(Invert)] = "Shader(KeepsPlacement)",
        [typeof(LayerEffect)] = "CustomEffect(KeepsPlacement, Options=KeepsPlacement)",
        [typeof(LensChromaticAberration)] = "ShaderGraph",
        [typeof(LightRays)] = "ShaderGraph",
        [typeof(Lighting)] = "Shader(KeepsPlacement)",
        [typeof(LumaColor)] = "Shader(KeepsPlacement)",
        [typeof(LumaKey)] = "Shader(KeepsPlacement)",
        [typeof(LutEffect)] = "Shader(KeepsPlacement)",
        [typeof(MeshWarp)] = "CustomEffect",
        [typeof(MosaicEffect)] = "Shader",
        [typeof(MotionBlur)] = "",
        [typeof(Negaposi)] = "Shader(KeepsPlacement)",
        [typeof(OpacityEffect)] = "Shader(KeepsPlacement)",
        [typeof(PartsSplitEffect)] =
            "CustomEffect(KeepsPlacement, Options=KeepsPlacement, ReusesWorkForUnchangedInput)",
        [typeof(PathFollowEffect)] = "CustomEffect",
        [typeof(PixelSortEffect)] = "ShaderGraph",
        [typeof(PolarCoordinates)] = "Shader",
        [typeof(Puppet)] = "CustomEffect(Options=ReusesWorkForUnchangedInput)",
        [typeof(RadialBlur)] = "ShaderGraph",
        [typeof(RangeAnimatorEffect)] = "CustomEffect(Options=AcceptsMaterializedTargets)",
        [typeof(RepeatEffect)] = "ShaderGraph",
        [typeof(SKSLScriptEffect)] = "Shader",
        [typeof(Saturate)] = "Shader(KeepsPlacement)",
        [typeof(ShakeEffect)] = "CustomEffect(SamplingBounds)",
        [typeof(Sharpen)] = "ShaderGraph",
        [typeof(SplitEffect)] = "CustomEffect",
        [typeof(SteppedMotion)] = "",
        [typeof(StrokeEffect)] = "CustomEffect(KeepsPlacement, Options=KeepsPlacement, ReusesWorkForUnchangedInput)",
        [typeof(TextOnPathEffect)] = "CustomEffect",
        [typeof(Threshold)] = "Shader(KeepsPlacement)",
        [typeof(ToneMapping)] = "Shader(KeepsPlacement)",
        [typeof(TransformEffect)] = "CustomEffect",
        [typeof(Vignette)] = "Shader",
        [typeof(WaveRefraction)] = "ShaderGraph",
    };

    private static Type[] Effects()
    {
        using var library = new LibraryService();
        LibraryRegistrar.RegisterAll(library);
        return
        [
            .. library
                .GetTypesFromFormat(KnownLibraryItemFormats.FilterEffect)
                .Where(type => type.Assembly == typeof(FilterEffect).Assembly)
                .Distinct()
                .OrderBy(type => type.Name, StringComparer.Ordinal),
        ];
    }

    private static IEnumerable<TestCaseData> ComparedEffects() =>
        Effects()
            .Where(type => !s_leftOut.ContainsKey(type))
            .Select(type => new TestCaseData(type).SetArgDisplayNames(type.Name));

    [TestCaseSource(nameof(ComparedEffects))]
    public void A_part_of_the_picture_is_the_same_part_of_the_whole_picture(Type type)
    {
        FilterEffect effect = Create(type, s_settings);
        var failures = new List<string>();
        bool acts = false;
        foreach (string input in new[] { "shape", "group", "split" })
        {
            foreach (float scale in new[] { 1f, 1.5f })
            {
                foreach (bool followed in new[] { false, true })
                {
                    if (s_knownDifferences.ContainsKey((type, input, followed)))
                        continue;

                    Picture whole = Draw(effect, input, followed, scale, region: null);
                    if (!followed && input == "shape" && scale == 1)
                    {
                        acts =
                            whole.ShowsSomething
                            && whole.Difference(Draw(null, input, followed, scale, region: null)) > Tolerance;
                    }

                    foreach (Rect region in s_regions)
                    {
                        float difference = Draw(effect, input, followed, scale, region)
                            .DifferenceInside(region, scale, whole);
                        if (difference > Tolerance)
                        {
                            failures.Add(
                                $"{input} at {scale}x{(followed ? ", followed by a script" : "")}, region {region}: "
                                    + $"off by {difference:0.000}"
                            );
                        }
                    }
                }
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(
                failures,
                Is.Empty,
                "A part of the picture differs from the same part of the whole one. Fix what the effect declares about "
                    + "where it reads and keeps its input, or file an issue and list the case in s_knownDifferences."
            );
            Assert.That(
                acts || s_leaveAShape.ContainsKey(type),
                Is.True,
                "The effect does nothing on the input or leaves nothing of it. Give it settings in s_settings under "
                    + "which it does its work, or list it in s_leaveAShape with the reason."
            );
        });
    }

    [TestCaseSource(nameof(ComparedEffects))]
    public void An_effect_set_to_change_nothing_draws_its_input_as_it_was(Type type)
    {
        if (s_alwaysChanges.TryGetValue(type, out string? reason) || s_knownToChange.TryGetValue(type, out reason))
        {
            Assert.Ignore(reason);
        }

        FilterEffect effect = Create(type, s_changingNothing);
        foreach (float scale in new[] { 1f, 2f })
        {
            float difference = Draw(effect, "shape", followed: false, scale, region: null)
                .Difference(Draw(null, "shape", followed: false, scale, region: null));

            Assert.That(
                difference,
                Is.LessThanOrEqualTo(Tolerance),
                $"At {scale}x. An effect that changes nothing must leave the content as it was. Give it such settings in "
                    + "s_changingNothing, or list it in s_alwaysChanges with the reason."
            );
        }
    }

    private static IEnumerable<TestCaseData> RecordedEffects() =>
        Effects()
            .Where(type => type != typeof(NodeGraphFilterEffect))
            .Select(type => new TestCaseData(type).SetArgDisplayNames(type.Name));

    [TestCaseSource(nameof(RecordedEffects))]
    public void An_effect_records_what_is_written_down(Type type)
    {
        Assert.That(
            Records(Create(type, s_settings)),
            Is.EqualTo(s_declarations.GetValueOrDefault(type)),
            "What the effect records changed, or the effect is new. Check that the pictures above hold for it, then write "
                + "what it records into s_declarations."
        );
    }

    private static FilterEffect Create(Type type, Dictionary<Type, Action<FilterEffect>> settings)
    {
        var effect = (FilterEffect)Activator.CreateInstance(type)!;
        // Some effects seed what they draw with their Id.
        effect.Id.Value = new Guid("00000000-0000-0000-0000-00000000c0de");
        if (settings.TryGetValue(type, out Action<FilterEffect>? apply))
            apply(effect);

        return effect;
    }

    // The items the effect records for content at a fraction of a pixel, each with what it declares.
    private static string Records(FilterEffect effect)
    {
        using FilterEffect.Resource resource = effect.ToResource(CompositionContext.Default);
        using var context = new FilterEffectContext(new Rect(8.3f, 10.15f, 15.4f, 11.7f));
        context.ApplyTransactional(resource);
        return string.Join(", ", context.GetOrderedItems().Select(Describe));
    }

    private static string Describe(IFEItem item)
    {
        Type type = item.GetType();
        object? Read(string name) => type.GetProperty(name)?.GetValue(item);
        var declared = new List<string>();
        if (item.KeepsPlacement)
            declared.Add("KeepsPlacement");
        if (Read("NeedsBoundsCoordinates") is true)
            declared.Add("NeedsBoundsCoordinates");
        if (Read("NeedsOneTarget") is true)
            declared.Add("NeedsOneTarget");
        if (Read("TransformSamplingBounds") is not null)
            declared.Add("SamplingBounds");
        if (Read("Options") is CustomFilterEffectOptions options && options != CustomFilterEffectOptions.None)
            declared.Add($"Options={options}");

        string name = type.Name.Split('`')[0].Replace("FEItem_", "");
        return declared.Count > 0 ? $"{name}({string.Join(", ", declared)})" : name;
    }

    private static PuppetPin Pin(Point rest, Point position)
    {
        var pin = new PuppetPin();
        pin.RestPosition.Value = rest;
        pin.Position.Value = position;
        return pin;
    }

    // A table that swaps red and blue.
    private static CubeSource SwappingLut()
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, "swap-red-and-blue.cube");
        File.WriteAllLines(
            path,
            ["LUT_3D_SIZE 2", "0 0 0", "0 0 1", "0 1 0", "0 1 1", "1 0 0", "1 0 1", "1 1 0", "1 1 1"]
        );
        var source = new CubeSource();
        source.ReadFrom(new Uri(path));
        return source;
    }

    // A shape at a fraction of a pixel, filled so that moving it or changing its colors shows.
    private static RectShape Shape(float x, float width)
    {
        var fill = new LinearGradientBrush
        {
            StartPoint = { Value = new RelativePoint(0, 0, RelativeUnit.Relative) },
            EndPoint = { Value = new RelativePoint(1, 1, RelativeUnit.Relative) },
        };
        fill.GradientStops.Add(new GradientStop(s_shapeColor, 0));
        fill.GradientStops.Add(new GradientStop(Color.FromArgb(160, 30, 120, 230), 1));
        var shape = new RectShape();
        shape.Width.Value = width;
        shape.Height.Value = 11.7f;
        shape.Fill.Value = fill;
        shape.Transform.Value = new TranslateTransform(x, 0.2f);
        return shape;
    }

    private static Picture Draw(FilterEffect? effect, string input, bool followed, float scale, Rect? region) =>
        RenderThread.Dispatcher.Invoke(() =>
        {
            var chain = new FilterEffectGroup();
            if (input == "split")
                chain.Children.Add(new SplitEffect { HorizontalSpacing = { Value = 3.3f } });
            if (effect != null)
                chain.Children.Add(effect);
            if (followed)
            {
                var script = new SKSLScriptEffect();
                script.Script.Value = """
                    uniform shader src;
                    uniform float width;
                    uniform float height;
                    half4 main(float2 p) { return src.eval(p) * half4(p.x / width, p.y / height, 1, 1); }
                    """;
                chain.Children.Add(script);
            }

            Drawable drawable;
            if (input == "group")
            {
                var group = new DrawableGroup();
                group.Children.Add(Shape(-9.3f, 9.4f));
                group.Children.Add(Shape(7.7f, 9.4f));
                drawable = group;
            }
            else
            {
                drawable = Shape(0.3f, 15.4f);
            }

            if (chain.Children.Count > 0)
                drawable.FilterEffect.Value = chain;

            using Drawable.Resource resource = drawable.ToResource(CompositionContext.Default);
            using var node = new DrawableRenderNode(resource);
            using (var context = new GraphicsContext2D(node, s_frame, outputScale: scale))
            {
                resource.Render(context);
            }

            using var renderer = new RenderNodeRenderer(
                node,
                new RenderNodeRenderRequest
                {
                    Intent = RenderIntent.Delivery,
                    OutputScale = scale,
                    RequestedRegion = region,
                    TargetDomain = new Rect(s_frame),
                    CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
                },
                new CpuRenderTargetFactory()
            );
            using RenderNodeRasterization rasterization = renderer.Rasterize();
            return Picture.Of(rasterization, scale);
        });

    // The device pixels of a rasterization, where they lie on the frame. Outside them the picture is transparent.
    private sealed record Picture(int Left, int Top, int Width, int Height, Rgba[] Pixels)
    {
        public static Picture Of(RenderNodeRasterization rasterization, float scale)
        {
            if (rasterization.Bitmap is not { } bitmap)
                return new(0, 0, 0, 0, []);

            var pixels = new Rgba[bitmap.Width * bitmap.Height];
            for (int y = 0; y < bitmap.Height; y++)
            {
                for (int x = 0; x < bitmap.Width; x++)
                    pixels[(y * bitmap.Width) + x] = ImageMetrics.ReadPixel(bitmap, x, y);
            }

            return new(
                (int)MathF.Floor(rasterization.Bounds.X * scale),
                (int)MathF.Floor(rasterization.Bounds.Y * scale),
                bitmap.Width,
                bitmap.Height,
                pixels
            );
        }

        public bool ShowsSomething => Pixels.Any(pixel => pixel.Alpha > Tolerance);

        private Rgba At(int x, int y) =>
            x >= Left && x < Left + Width && y >= Top && y < Top + Height
                ? Pixels[((y - Top) * Width) + x - Left]
                : default;

        // The largest difference of a channel over the whole frame.
        public float Difference(Picture other) =>
            Difference(
                other,
                new PixelRect(
                    Math.Min(Left, other.Left) - 1,
                    Math.Min(Top, other.Top) - 1,
                    Math.Max(Left + Width, other.Left + other.Width) - Math.Min(Left, other.Left) + 2,
                    Math.Max(Top + Height, other.Top + other.Height) - Math.Min(Top, other.Top) + 2
                )
            );

        // Over the pixels wholly inside the region: the ones its edges cross are only partly asked for.
        public float DifferenceInside(Rect region, float scale, Picture whole)
        {
            int left = (int)MathF.Ceiling(region.Left * scale);
            int top = (int)MathF.Ceiling(region.Top * scale);
            return Difference(
                whole,
                new PixelRect(
                    left,
                    top,
                    (int)MathF.Floor(region.Right * scale) - left,
                    (int)MathF.Floor(region.Bottom * scale) - top
                )
            );
        }

        private float Difference(Picture other, PixelRect area)
        {
            float largest = 0;
            for (int y = area.Y; y < area.Bottom; y++)
            {
                for (int x = area.X; x < area.Right; x++)
                {
                    Rgba a = At(x, y);
                    Rgba b = other.At(x, y);
                    largest = Math.Max(
                        largest,
                        Math.Max(
                            Math.Max(Math.Abs(a.Red - b.Red), Math.Abs(a.Green - b.Green)),
                            Math.Max(Math.Abs(a.Blue - b.Blue), Math.Abs(a.Alpha - b.Alpha))
                        )
                    );
                }
            }

            // NaN is neither above nor below the tolerance, so a pixel that is not a number counts as off by any amount.
            return float.IsNaN(largest) ? float.PositiveInfinity : largest;
        }
    }
}
