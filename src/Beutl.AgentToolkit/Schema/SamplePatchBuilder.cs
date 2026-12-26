using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.JsonConverters;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Schema;

internal static class SamplePatchBuilder
{
    public static LinearGradientBrush CreateLinearGradient(string startColor, string endColor)
    {
        return new LinearGradientBrush
        {
            StartPoint = { Value = new RelativePoint(0, 0.5f, RelativeUnit.Relative) },
            EndPoint = { Value = new RelativePoint(1, 0.5f, RelativeUnit.Relative) },
            GradientStops =
            {
                new GradientStop(Color.Parse(startColor), 0),
                new GradientStop(Color.Parse(endColor), 1),
            },
        };
    }

    public static Pen CreatePen(string color, float thickness)
    {
        return new Pen
        {
            Brush = { Value = new SolidColorBrush(Color.Parse(color)) },
            Thickness = { Value = thickness },
        };
    }

    public static Element CreateElement(string name, int zIndex, TimeSpan length, EngineObject obj)
    {
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromTimeSpan(length) },
            ZIndex = { Value = zIndex },
        };
        element.AddObject(obj);
        return element;
    }

    public static Blur CreateBlur(float sigma)
    {
        var blur = new Blur();
        blur.Sigma.Value = new Size(sigma, sigma);
        return blur;
    }

    public static Brightness CreateBrightness(float amount)
    {
        var brightness = new Brightness();
        brightness.Amount.Value = amount;
        return brightness;
    }

    public static DropShadow CreateDropShadow(float x, float y, float sigma, string color)
    {
        var dropShadow = new DropShadow();
        dropShadow.Position.Value = new Point(x, y);
        dropShadow.Sigma.Value = new Size(sigma, sigma);
        dropShadow.Color.Value = Color.Parse(color);
        return dropShadow;
    }

    public static Saturate CreateSaturate(float amount)
    {
        var saturate = new Saturate();
        saturate.Amount.Value = amount;
        return saturate;
    }

    public static HueRotate CreateHueRotate(float angle)
    {
        var hueRotate = new HueRotate();
        hueRotate.Angle.Value = angle;
        return hueRotate;
    }

    public static HighContrast CreateHighContrast(float contrast)
    {
        var highContrast = new HighContrast();
        highContrast.Contrast.Value = contrast;
        return highContrast;
    }

    public static MosaicEffect CreateMosaic(float tileSize)
    {
        var mosaic = new MosaicEffect();
        mosaic.TileSize.Value = new Size(tileSize, tileSize);
        return mosaic;
    }

    public static ColorShift CreateColorShift(int offset) => CreateColorShift(offset, 0, -offset, 0);

    public static ColorShift CreateColorShift(int redX, int redY, int blueX, int blueY)
    {
        var colorShift = new ColorShift();
        colorShift.RedOffset.Value = new PixelPoint(redX, redY);
        colorShift.GreenOffset.Value = new PixelPoint(0, 0);
        colorShift.BlueOffset.Value = new PixelPoint(blueX, blueY);
        colorShift.AlphaOffset.Value = new PixelPoint(0, 0);
        return colorShift;
    }

    public static LensChromaticAberration CreateLensChromaticAberration(float amount)
    {
        var effect = new LensChromaticAberration();
        effect.Amount.Value = amount;
        return effect;
    }

    public static JsonObject SerializeWithoutIds(ICoreSerializable value)
    {
        JsonObject json;
        using (MediaTimeJsonConverter.WriteTimeSpanStrings())
        {
            json = CoreSerializer.SerializeToJsonObject(value);
        }

        CollectionReconciler.RemoveIds(json);
        return json;
    }

    public static JsonObject GetFirstObjectJson(JsonObject element)
    {
        return (JsonObject)((JsonArray)element[nameof(Element.Objects)]!)[0]!;
    }

    public static JsonObject GetTransformChildJson(JsonObject drawable, Type transformType)
    {
        string discriminator = IdentityHelper.WriteDiscriminator(transformType);
        JsonArray children = (JsonArray)drawable[nameof(Drawable.Transform)]![nameof(TransformGroup.Children)]!;
        return children
            .OfType<JsonObject>()
            .Single(child =>
                string.Equals(child["$type"]?.GetValue<string>(), discriminator, StringComparison.Ordinal)
            );
    }

    public static void AddFloatAnimation(
        JsonObject target,
        string property,
        params (double Seconds, float Value, Type Easing)[] keyframes
    )
    {
        JsonObject animations = target["Animations"] as JsonObject ?? [];
        animations[property] = CreateFloatAnimation(keyframes);
        target["Animations"] = animations;
    }

    public static void AddVector3Animation(
        JsonObject target,
        string property,
        params (double Seconds, Vector3 Value, Type Easing)[] keyframes
    )
    {
        JsonObject animations = target["Animations"] as JsonObject ?? [];
        animations[property] = CreateVector3Animation(keyframes);
        target["Animations"] = animations;
    }

    public static JsonObject CreateVector3Animation(params (double Seconds, Vector3 Value, Type Easing)[] keyframes)
    {
        string animationType = IdentityHelper.WriteDiscriminator(typeof(KeyFrameAnimation<Vector3>));
        string keyFrameType = IdentityHelper.WriteDiscriminator(typeof(KeyFrame<Vector3>));
        return new JsonObject
        {
            ["$type"] = animationType,
            [nameof(IKeyFrameAnimation.UseGlobalClock)] = false,
            [nameof(IKeyFrameAnimation.KeyFrames)] = new JsonArray(
                keyframes
                    .Select(keyframe => new JsonObject
                    {
                        ["$type"] = keyFrameType,
                        [nameof(KeyFrame.KeyTime)] = TimeSpan.FromSeconds(Math.Max(0, keyframe.Seconds)).ToString("c"),
                        [nameof(KeyFrame<Vector3>.Value)] = JsonSerializer
                            .SerializeToElement(keyframe.Value, JsonHelper.SerializerOptions)
                            .GetString(),
                        [nameof(KeyFrame.Easing)] = IdentityHelper.WriteDiscriminator(keyframe.Easing),
                    })
                    .ToArray<JsonNode?>()
            ),
        };
    }

    public static JsonObject CreateFloatAnimation(params (double Seconds, float Value, Type Easing)[] keyframes)
    {
        string animationType = IdentityHelper.WriteDiscriminator(typeof(KeyFrameAnimation<float>));
        string keyFrameType = IdentityHelper.WriteDiscriminator(typeof(KeyFrame<float>));
        return new JsonObject
        {
            ["$type"] = animationType,
            [nameof(IKeyFrameAnimation.KeyFrames)] = new JsonArray(
                keyframes
                    .Select(keyframe => new JsonObject
                    {
                        ["$type"] = keyFrameType,
                        [nameof(KeyFrame.KeyTime)] = TimeSpan.FromSeconds(Math.Max(0, keyframe.Seconds)).ToString("c"),
                        [nameof(KeyFrame<float>.Value)] = keyframe.Value,
                        [nameof(KeyFrame.Easing)] = IdentityHelper.WriteDiscriminator(keyframe.Easing),
                    })
                    .ToArray<JsonNode?>()
            ),
        };
    }

    public static JsonObject CreateFloatAnimation(params (double Seconds, float Value, Easing Easing)[] keyframes)
    {
        string animationType = IdentityHelper.WriteDiscriminator(typeof(KeyFrameAnimation<float>));
        string keyFrameType = IdentityHelper.WriteDiscriminator(typeof(KeyFrame<float>));
        return new JsonObject
        {
            ["$type"] = animationType,
            [nameof(IKeyFrameAnimation.KeyFrames)] = new JsonArray(
                keyframes
                    .Select(keyframe => new JsonObject
                    {
                        ["$type"] = keyFrameType,
                        [nameof(KeyFrame.KeyTime)] = TimeSpan.FromSeconds(Math.Max(0, keyframe.Seconds)).ToString("c"),
                        [nameof(KeyFrame<float>.Value)] = keyframe.Value,
                        [nameof(KeyFrame.Easing)] = CreateEasingNode(keyframe.Easing),
                    })
                    .ToArray<JsonNode?>()
            ),
        };
    }

    private static JsonNode CreateEasingNode(Easing easing)
    {
        if (easing is SpringEasing spring)
        {
            return new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(SpringEasing)),
                [nameof(SpringEasing.Mass)] = spring.Mass,
                [nameof(SpringEasing.Stiffness)] = spring.Stiffness,
                [nameof(SpringEasing.Damping)] = spring.Damping,
                [nameof(SpringEasing.InitialVelocity)] = spring.InitialVelocity,
            };
        }

        return IdentityHelper.WriteDiscriminator(easing.GetType());
    }

    public static string[] SearchTokens(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        return query
            .Split(
                [' ', '-', '_', '/', ',', ';', ':', '\t', '\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
