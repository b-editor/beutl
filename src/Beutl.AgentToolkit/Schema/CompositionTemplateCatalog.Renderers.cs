using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using static Beutl.AgentToolkit.Schema.SamplePatchBuilder;

namespace Beutl.AgentToolkit.Schema;

public sealed partial class CompositionTemplateCatalog
{
    private static CompositionRender RenderKineticRibbon(CompositionContext context)
    {
        Palette palette = ResolvePalette(context, offset: 0);
        string title = ReadString(context.ResolvedProps, "title", "Beutl motion");
        string subtitle = ReadString(context.ResolvedProps, "subtitle", "Declarative composition");
        float density = ReadFloat(context.ResolvedProps, "density", 1);
        float intensity = ReadFloat(context.ResolvedProps, "intensity", 1);
        TimeSpan fullLength = TimeSpan.FromSeconds(context.Metadata.DurationSeconds);

        List<Element> elements =
        [
            CreateElement(
                "Kinetic ribbon background",
                0,
                fullLength,
                new RectShape
                {
                    Name = { Value = "Seeded gradient field" },
                    Width = { Value = context.Metadata.Width },
                    Height = { Value = context.Metadata.Height },
                    Fill = { Value = CreateLinearGradient(palette.BackgroundA, palette.BackgroundB) },
                }
            ),
        ];

        for (int i = 0; i < Math.Clamp((int)MathF.Round(3 * density), 2, 6); i++)
        {
            float y = -170 + (i * 140) + context.Random.Range(-36, 36);
            float rotation = -15 + (i * 6) + context.Random.Range(-6, 6);
            float startX = -780 + context.Random.Range(-140, 120);
            float endX = 620 + context.Random.Range(-160, 180);
            Element ribbon = CreateElement(
                $"Kinetic ribbon band {i + 1}",
                4 + i,
                fullLength,
                new RectShape
                {
                    Name = { Value = $"Seeded ribbon {i + 1}" },
                    Width = { Value = 1060 + context.Random.Range(-120, 180) },
                    Height = { Value = 58 + context.Random.Range(0, 34) },
                    Fill =
                    {
                        Value = CreateLinearGradient(
                            i % 2 == 0 ? palette.Accent : palette.SecondaryAccent,
                            i % 2 == 0 ? palette.SecondaryAccent : palette.Accent
                        ),
                    },
                    Transform =
                    {
                        Value = new TransformGroup
                        {
                            Children = { new TranslateTransform(startX, y), new RotationTransform(rotation) },
                        },
                    },
                    FilterEffect =
                    {
                        Value = new FilterEffectGroup
                        {
                            Children =
                            {
                                CreateBlur(2.5f * intensity),
                                CreateBrightness(106 + (8 * intensity)),
                                CreateDropShadow(0, 0, 14 * intensity, "#9936f0ff"),
                            },
                        },
                    },
                }
            );

            elements.Add(WithFirstObjectAnimations(ribbon, ribbonObject =>
                {
                    AddFloatAnimation(
                        ribbonObject,
                        nameof(Drawable.Opacity),
                        (0, 0, typeof(CubicEaseOut)),
                        (0.7 + (i * 0.12), 100, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, 80, typeof(SineEaseInOut))
                    );
                    AddFloatAnimation(
                        GetTransformChildJson(ribbonObject, typeof(TranslateTransform)),
                        nameof(TranslateTransform.X),
                        (0, startX, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, endX, typeof(SineEaseInOut))
                    );
                }));
        }

        Element titleElement = CreateElement(
            "Kinetic ribbon title",
            30,
            fullLength,
            new TextBlock
            {
                Name = { Value = "Seeded title" },
                Text = { Value = title },
                Size = { Value = 104 + context.Random.Range(-10, 8) },
                Spacing = { Value = 8 + context.Random.Range(0, 8) },
                Fill = { Value = new SolidColorBrush(Color.Parse(palette.Foreground)) },
                Transform =
                {
                    Value = new TransformGroup
                    {
                        Children =
                        {
                            new TranslateTransform(context.Random.Range(-80, 80), -20 + context.Random.Range(-28, 26)),
                        },
                    },
                },
                FilterEffect =
                {
                    Value = new FilterEffectGroup { Children = { CreateDropShadow(10, 16, 12, "#99000000") } },
                },
            }
        );
        elements.Add(WithFirstObjectAnimations(titleElement, titleObject =>
            {
                AddFloatAnimation(
                    titleObject,
                    nameof(Drawable.Opacity),
                    (0, 0, typeof(CubicEaseOut)),
                    (0.9, 100, typeof(CubicEaseOut)),
                    (context.Metadata.DurationSeconds - 0.6, 100, typeof(SineEaseInOut)),
                    (context.Metadata.DurationSeconds, 0, typeof(SineEaseInOut))
                );
                AddFloatAnimation(
                    titleObject,
                    nameof(TextBlock.Spacing),
                    (0, 22, typeof(CubicEaseOut)),
                    (1.4, 8, typeof(SineEaseInOut)),
                    (context.Metadata.DurationSeconds, 14, typeof(SineEaseInOut))
                );
            }));

        elements.Add(
            CreateTextElement(
                "Kinetic ribbon subtitle",
                "Seeded subtitle",
                subtitle,
                31,
                32,
                5,
                0,
                82,
                palette.Foreground,
                fullLength
            )
        );
        AddNoiseDots(
            elements,
            context,
            palette,
            fullLength,
            zStart: 16,
            count: Math.Clamp((int)MathF.Round(12 * density), 6, 24)
        );

        return CreateRender(context, elements);
    }

    private static CompositionRender RenderOrbitalRadar(CompositionContext context)
    {
        Palette palette = ResolvePalette(context, offset: 1);
        string title = ReadString(context.ResolvedProps, "title", "Orbit map");
        string subtitle = ReadString(context.ResolvedProps, "subtitle", "Signal route notes");
        float intensity = ReadFloat(context.ResolvedProps, "intensity", 1);
        float density = ReadFloat(context.ResolvedProps, "density", 1);
        TimeSpan fullLength = TimeSpan.FromSeconds(context.Metadata.DurationSeconds);

        List<Element> elements =
        [
            CreateElement(
                "Orbital composition background",
                0,
                fullLength,
                new RectShape
                {
                    Name = { Value = "Instrument gradient field" },
                    Width = { Value = context.Metadata.Width },
                    Height = { Value = context.Metadata.Height },
                    Fill = { Value = CreateLinearGradient(palette.BackgroundA, palette.BackgroundB) },
                }
            ),
        ];

        OrbitalLayout layout = ResolveOrbitalLayout(context.Random.NextInt(3));
        float centerX = layout.CenterBaseX + context.Random.Range(-140, 80);
        float centerY = layout.CenterBaseY + context.Random.Range(-70, 60);
        AddOrbitalRings(elements, context, palette, layout, centerX, centerY, intensity, fullLength);
        elements.Add(CreateOrbitalSweep(context, palette, layout, centerX, centerY, intensity, fullLength));
        AddOrbitalSignalNodes(elements, context, palette, layout, centerX, centerY, intensity, density, fullLength);

        float titleX = Math.Clamp(layout.TitleBaseX + context.Random.Range(-20, 80), -560, 560);
        elements.Add(
            CreateTextElement(
                "Orbital title",
                "Technical title",
                title,
                30,
                88,
                10,
                titleX,
                layout.TitleBaseY,
                palette.Foreground,
                fullLength
            )
        );
        elements.Add(
            CreateTextElement(
                "Orbital subtitle",
                "Technical subtitle",
                subtitle,
                31,
                32,
                5,
                titleX,
                layout.TitleBaseY + 92,
                palette.Foreground,
                fullLength
            )
        );

        return CreateRender(context, elements);
    }

    private static OrbitalLayout ResolveOrbitalLayout(int layoutVariant)
    {
        float centerBaseX = layoutVariant switch
        {
            1 => 250,
            2 => -20,
            _ => -250,
        };
        float centerBaseY = layoutVariant switch
        {
            2 => -120,
            _ => 0,
        };
        float titleBaseX = layoutVariant switch
        {
            1 => -520,
            2 => -420,
            _ => 420,
        };
        float titleBaseY = layoutVariant == 2 ? 300 : -72;
        int ringCount = layoutVariant == 2 ? 4 : 3;
        float ringBaseSize = layoutVariant == 2 ? 300 : 360;
        float ringGap = layoutVariant == 2 ? 150 : 190;
        float sweepWidth = layoutVariant switch
        {
            1 => 760,
            2 => 1120,
            _ => 820,
        };
        float sweepStartRotation = layoutVariant switch
        {
            1 => 150,
            2 => -70,
            _ => -20,
        };
        float sweepEndRotation = sweepStartRotation + (layoutVariant == 1 ? -260 : 260);
        int nodeBaseCount = layoutVariant == 2 ? 5 : 4;
        float nodeSpreadX = layoutVariant == 2 ? 520 : 420;
        float nodeSpreadY = layoutVariant == 2 ? 250 : 300;
        return new OrbitalLayout(
            centerBaseX,
            centerBaseY,
            titleBaseX,
            titleBaseY,
            ringCount,
            ringBaseSize,
            ringGap,
            sweepWidth,
            sweepStartRotation,
            sweepEndRotation,
            nodeBaseCount,
            nodeSpreadX,
            nodeSpreadY
        );
    }

    private static void AddOrbitalRings(
        List<Element> elements,
        CompositionContext context,
        Palette palette,
        OrbitalLayout layout,
        float centerX,
        float centerY,
        float intensity,
        TimeSpan fullLength
    )
    {
        for (int i = 0; i < layout.RingCount; i++)
        {
            float size = layout.RingBaseSize + (i * layout.RingGap) + context.Random.Range(-34, 44);
            Element ring = CreateElement(
                $"Orbital radar ring {i + 1}",
                4 + i,
                fullLength,
                new EllipseShape
                {
                    Name = { Value = $"Seeded orbit ring {i + 1}" },
                    Width = { Value = size },
                    Height = { Value = size },
                    Fill = { Value = null },
                    Pen = { Value = CreatePen(i % 2 == 0 ? palette.Accent : palette.SecondaryAccent, 3 + i) },
                    Transform =
                    {
                        Value = new TransformGroup
                        {
                            Children =
                            {
                                new TranslateTransform(centerX, centerY),
                                new RotationTransform(context.Random.Range(-20, 20)),
                            },
                        },
                    },
                    FilterEffect =
                    {
                        Value = new FilterEffectGroup
                        {
                            Children =
                            {
                                CreateBlur(0.5f + (i * 0.5f)),
                                CreateDropShadow(0, 0, (12 + (i * 5)) * intensity, "#aa43e7ff"),
                            },
                        },
                    },
                }
            );

            elements.Add(WithFirstObjectAnimations(ring, ringObject =>
                {
                    AddFloatAnimation(
                        ringObject,
                        nameof(Drawable.Opacity),
                        (0, 0, typeof(CubicEaseOut)),
                        (0.5 + (i * 0.18), 92 - (i * 12), typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, 45 + (i * 8), typeof(SineEaseInOut))
                    );
                    AddFloatAnimation(
                        GetTransformChildJson(ringObject, typeof(RotationTransform)),
                        nameof(RotationTransform.Rotation),
                        (0, i * 16, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, (i % 2 == 0 ? 360 : -260), typeof(SineEaseInOut))
                    );
                }));
        }
    }

    private static Element CreateOrbitalSweep(
        CompositionContext context,
        Palette palette,
        OrbitalLayout layout,
        float centerX,
        float centerY,
        float intensity,
        TimeSpan fullLength
    )
    {
        Element sweep = CreateElement(
            "Orbital radar sweep",
            10,
            fullLength,
            new RectShape
            {
                Name = { Value = "Seeded scan sweep" },
                Width = { Value = layout.SweepWidth },
                Height = { Value = 9 },
                Fill = { Value = CreateLinearGradient("#0036f0ff", palette.Accent) },
                Transform =
                {
                    Value = new TransformGroup
                    {
                        Children =
                        {
                            new TranslateTransform(centerX, centerY),
                            new RotationTransform(layout.SweepStartRotation),
                        },
                    },
                },
                FilterEffect = { Value = new FilterEffectGroup { Children = { CreateBlur(2.2f * intensity) } } },
            }
        );
        return WithFirstObjectAnimations(sweep, sweepObject =>
        {
            AddFloatAnimation(
                sweepObject,
                nameof(Drawable.Opacity),
                (0, 0, typeof(CubicEaseOut)),
                (0.8, 78, typeof(CubicEaseOut)),
                (context.Metadata.DurationSeconds, 0, typeof(SineEaseInOut))
            );
            AddFloatAnimation(
                GetTransformChildJson(sweepObject, typeof(RotationTransform)),
                nameof(RotationTransform.Rotation),
                (0, layout.SweepStartRotation, typeof(CubicEaseOut)),
                (context.Metadata.DurationSeconds, layout.SweepEndRotation, typeof(SineEaseInOut))
            );
        });
    }

    private static void AddOrbitalSignalNodes(
        List<Element> elements,
        CompositionContext context,
        Palette palette,
        OrbitalLayout layout,
        float centerX,
        float centerY,
        float intensity,
        float density,
        TimeSpan fullLength
    )
    {
        int nodeCount = Math.Clamp((int)MathF.Round(layout.NodeBaseCount * density), 2, 9);
        for (int i = 0; i < nodeCount; i++)
        {
            float x = centerX + context.Random.Range(-layout.NodeSpreadX, layout.NodeSpreadX);
            float y = centerY + context.Random.Range(-layout.NodeSpreadY, layout.NodeSpreadY);
            Element node = CreateElement(
                $"Orbital signal node {i + 1}",
                14 + i,
                fullLength,
                new EllipseShape
                {
                    Name = { Value = $"Seeded signal node {i + 1}" },
                    Width = { Value = 48 + context.Random.Range(0, 38) },
                    Height = { Value = 48 + context.Random.Range(0, 38) },
                    Fill = { Value = CreateLinearGradient(palette.SecondaryAccent, palette.Accent) },
                    Transform = { Value = new TransformGroup { Children = { new TranslateTransform(x, y) } } },
                    FilterEffect =
                    {
                        Value = new FilterEffectGroup
                        {
                            Children = { CreateDropShadow(0, 0, 20 * intensity, "#cc36f0ff"), CreateBrightness(116) },
                        },
                    },
                }
            );

            elements.Add(WithFirstObjectAnimations(node, nodeObject =>
                {
                    AddFloatAnimation(
                        nodeObject,
                        nameof(Drawable.Opacity),
                        (0, 0, typeof(CubicEaseOut)),
                        (0.6 + (i * 0.2), 100, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds - 0.3, 100, typeof(SineEaseInOut)),
                        (context.Metadata.DurationSeconds, 0, typeof(SineEaseInOut))
                    );
                    JsonObject translate = GetTransformChildJson(nodeObject, typeof(TranslateTransform));
                    AddFloatAnimation(
                        translate,
                        nameof(TranslateTransform.X),
                        (0, x, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, x + context.Random.Range(-120, 120), typeof(SineEaseInOut))
                    );
                    AddFloatAnimation(
                        translate,
                        nameof(TranslateTransform.Y),
                        (0, y, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, y + context.Random.Range(-120, 120), typeof(SineEaseInOut))
                    );
                }));
        }
    }

    private static CompositionRender RenderSplitScreen(CompositionContext context)
    {
        Palette palette = ResolvePalette(context, offset: 2);
        string title = ReadString(context.ResolvedProps, "title", "Frame flow");
        string subtitle = ReadString(context.ResolvedProps, "subtitle", "Kinetic layout notes");
        float intensity = ReadFloat(context.ResolvedProps, "intensity", 1);
        TimeSpan fullLength = TimeSpan.FromSeconds(context.Metadata.DurationSeconds);

        List<Element> elements =
        [
            CreateElement(
                "Split composition background",
                0,
                fullLength,
                new RectShape
                {
                    Name = { Value = "Editorial gradient field" },
                    Width = { Value = context.Metadata.Width },
                    Height = { Value = context.Metadata.Height },
                    Fill = { Value = CreateLinearGradient(palette.BackgroundA, palette.BackgroundB) },
                    FilterEffect =
                    {
                        Value = new FilterEffectGroup
                        {
                            Children =
                            {
                                CreateSaturate(110 + (8 * intensity)),
                                CreateHueRotate(context.Random.Range(-8, 8)),
                            },
                        },
                    },
                }
            ),
        ];

        float panelX = -410 + context.Random.Range(-90, 110);
        Element panel = CreateElement(
            "Split screen panel",
            4,
            fullLength,
            new RoundedRectShape
            {
                Name = { Value = "Seeded editorial panel" },
                Width = { Value = 700 + context.Random.Range(-70, 110) },
                Height = { Value = 580 + context.Random.Range(-60, 80) },
                CornerRadius = { Value = new CornerRadius(48 + context.Random.Range(-12, 14)) },
                Fill = { Value = CreateLinearGradient("#eeffffff", palette.SecondaryAccent) },
                Transform = { Value = new TransformGroup { Children = { new TranslateTransform(panelX - 220, 0) } } },
                FilterEffect =
                {
                    Value = new FilterEffectGroup
                    {
                        Children = { CreateBlur(0.8f), CreateDropShadow(24, 34, 18 * intensity, "#99000000") },
                    },
                },
            }
        );
        elements.Add(WithFirstObjectAnimations(panel, panelObject =>
            {
                AddFloatAnimation(
                    panelObject,
                    nameof(Drawable.Opacity),
                    (0, 0, typeof(CubicEaseOut)),
                    (0.7, 100, typeof(CubicEaseOut)),
                    (context.Metadata.DurationSeconds, 100, typeof(SineEaseInOut))
                );
                AddFloatAnimation(
                    GetTransformChildJson(panelObject, typeof(TranslateTransform)),
                    nameof(TranslateTransform.X),
                    (0, panelX - 260, typeof(CubicEaseOut)),
                    (1.1, panelX, typeof(CubicEaseOut)),
                    (context.Metadata.DurationSeconds, panelX + 38, typeof(SineEaseInOut))
                );
            }));

        elements.Add(
            CreateTextElement(
                "Split screen headline",
                "Stacked headline",
                title,
                16,
                92 + context.Random.Range(-12, 10),
                4,
                panelX,
                -72,
                "#ff081225",
                fullLength
            )
        );
        elements.Add(
            CreateTextElement(
                "Split screen caption",
                "Panel caption",
                subtitle,
                17,
                28,
                3,
                panelX,
                48,
                "#ff10223c",
                fullLength
            )
        );

        for (int i = 0; i < 4; i++)
        {
            float x = 310 + (i * 120) + context.Random.Range(-80, 80);
            float y = -250 + (i * 135) + context.Random.Range(-50, 50);
            Element block = CreateElement(
                $"Split screen block {i + 1}",
                8 + i,
                fullLength,
                new RectShape
                {
                    Name = { Value = $"Seeded editorial block {i + 1}" },
                    Width =
                    {
                        Value = i % 2 == 0 ? 610 + context.Random.Range(-60, 90) : 82 + context.Random.Range(-12, 24),
                    },
                    Height =
                    {
                        Value = i % 2 == 0 ? 86 + context.Random.Range(-10, 24) : 420 + context.Random.Range(-60, 90),
                    },
                    Fill =
                    {
                        Value = CreateLinearGradient(
                            i % 2 == 0 ? palette.Accent : palette.SecondaryAccent,
                            i % 2 == 0 ? palette.SecondaryAccent : palette.Accent
                        ),
                    },
                    Transform = { Value = new TransformGroup { Children = { new TranslateTransform(x + 260, y) } } },
                    FilterEffect =
                    {
                        Value = new FilterEffectGroup
                        {
                            Children = { CreateBrightness(112), CreateDropShadow(18, 20, 14 * intensity, "#88000000") },
                        },
                    },
                }
            );

            elements.Add(WithFirstObjectAnimations(block, blockObject =>
                {
                    AddFloatAnimation(
                        blockObject,
                        nameof(Drawable.Opacity),
                        (0, 0, typeof(CubicEaseOut)),
                        (0.8 + (i * 0.16), 96, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, 78, typeof(SineEaseInOut))
                    );
                    AddFloatAnimation(
                        GetTransformChildJson(blockObject, typeof(TranslateTransform)),
                        nameof(TranslateTransform.X),
                        (0, x + 320, typeof(CubicEaseOut)),
                        (1.2 + (i * 0.18), x, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, x - 80, typeof(SineEaseInOut))
                    );
                }));
        }

        elements.Add(
            CreateTextElement(
                "Split screen variant label",
                "Variant label",
                $"Variant {(int)(StableHash(context.Seed) % 97):00}",
                30,
                50,
                10,
                520,
                96,
                palette.Foreground,
                fullLength
            )
        );

        return CreateRender(context, elements);
    }

    private static CompositionRender RenderLiquidGradient(CompositionContext context)
    {
        Palette palette = ResolvePalette(context, offset: 3);
        string title = ReadString(context.ResolvedProps, "title", "Liquid signal");
        string subtitle = ReadString(context.ResolvedProps, "subtitle", "Soft gradient field");
        float intensity = ReadFloat(context.ResolvedProps, "intensity", 1);
        float density = ReadFloat(context.ResolvedProps, "density", 1);
        TimeSpan fullLength = TimeSpan.FromSeconds(context.Metadata.DurationSeconds);

        List<Element> elements =
        [
            CreateElement(
                "Liquid gradient background",
                0,
                fullLength,
                new RectShape
                {
                    Name = { Value = "Soft liquid field" },
                    Width = { Value = context.Metadata.Width },
                    Height = { Value = context.Metadata.Height },
                    Fill = { Value = CreateLinearGradient(palette.BackgroundA, palette.BackgroundB) },
                    FilterEffect =
                    {
                        Value = new FilterEffectGroup
                        {
                            Children = { CreateSaturate(118 + (8 * intensity)), CreateBrightness(104) },
                        },
                    },
                }
            ),
        ];

        int blobCount = Math.Clamp((int)MathF.Round(5 * density), 4, 9);
        for (int i = 0; i < blobCount; i++)
        {
            float size = 260 + context.Random.Range(0, 260);
            float x = context.Random.Range(-760, 760);
            float y = context.Random.Range(-340, 340);
            float endX = x + context.Random.Range(-220, 220);
            float endY = y + context.Random.Range(-180, 180);
            Element blob = CreateElement(
                $"Liquid gradient blob {i + 1}",
                3 + i,
                fullLength,
                new EllipseShape
                {
                    Name = { Value = $"Seeded liquid blob {i + 1}" },
                    Width = { Value = size },
                    Height = { Value = size * context.Random.Range(0.62f, 1.18f) },
                    Fill =
                    {
                        Value = CreateRadialGradient(
                            i % 2 == 0 ? palette.Accent : palette.SecondaryAccent,
                            "#00111111"
                        ),
                    },
                    Transform =
                    {
                        Value = new TransformGroup
                        {
                            Children =
                            {
                                new TranslateTransform(x, y),
                                new RotationTransform(context.Random.Range(-24, 24)),
                            },
                        },
                    },
                    FilterEffect =
                    {
                        Value = new FilterEffectGroup
                        {
                            Children =
                            {
                                CreateBlur((6 + (i * 1.2f)) * intensity),
                                CreateDropShadow(0, 0, 28 * intensity, i % 2 == 0 ? "#7734e6ff" : "#77ff7a59"),
                            },
                        },
                    },
                }
            );

            elements.Add(WithFirstObjectAnimations(blob, blobObject =>
                {
                    AddFloatAnimation(
                        blobObject,
                        nameof(Drawable.Opacity),
                        (0, 0, typeof(CubicEaseOut)),
                        (0.5 + (i * 0.1), 84, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, 54, typeof(SineEaseInOut))
                    );
                    JsonObject translate = GetTransformChildJson(blobObject, typeof(TranslateTransform));
                    AddFloatAnimation(
                        translate,
                        nameof(TranslateTransform.X),
                        (0, x, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, endX, typeof(SineEaseInOut))
                    );
                    AddFloatAnimation(
                        translate,
                        nameof(TranslateTransform.Y),
                        (0, y, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, endY, typeof(SineEaseInOut))
                    );
                    AddFloatAnimation(
                        GetTransformChildJson(blobObject, typeof(RotationTransform)),
                        nameof(RotationTransform.Rotation),
                        (0, context.Random.Range(-18, 18), typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, context.Random.Range(90, 220), typeof(SineEaseInOut))
                    );
                }));
        }

        elements.Add(
            CreateTextElement(
                "Liquid title",
                "Floating title",
                title,
                30,
                84,
                7,
                -620 + context.Random.Range(-60, 90),
                245 + context.Random.Range(-40, 30),
                palette.Foreground,
                fullLength
            )
        );
        elements.Add(
            CreateTextElement(
                "Liquid subtitle",
                "Floating subtitle",
                subtitle,
                31,
                30,
                4,
                -618 + context.Random.Range(-60, 90),
                338,
                palette.Foreground,
                fullLength
            )
        );
        AddNoiseDots(
            elements,
            context,
            palette,
            fullLength,
            zStart: 18,
            count: Math.Clamp((int)MathF.Round(10 * density), 6, 20)
        );

        return CreateRender(context, elements);
    }

    private static CompositionRender RenderDataDashboard(CompositionContext context)
    {
        Palette palette = ResolvePalette(context, offset: 4);
        string title = ReadString(context.ResolvedProps, "title", "Signal index");
        string subtitle = ReadString(context.ResolvedProps, "subtitle", "Live metrics");
        float intensity = ReadFloat(context.ResolvedProps, "intensity", 1);
        float density = ReadFloat(context.ResolvedProps, "density", 1);
        TimeSpan fullLength = TimeSpan.FromSeconds(context.Metadata.DurationSeconds);

        List<Element> elements =
        [
            CreateElement(
                "Dashboard background",
                0,
                fullLength,
                new RectShape
                {
                    Name = { Value = "Editorial dashboard field" },
                    Width = { Value = context.Metadata.Width },
                    Height = { Value = context.Metadata.Height },
                    Fill = { Value = CreateLinearGradient(palette.BackgroundA, palette.BackgroundB) },
                    FilterEffect =
                    {
                        Value = new FilterEffectGroup
                        {
                            Children = { CreateHighContrast(8 + (6 * intensity)), CreateSaturate(122) },
                        },
                    },
                }
            ),
        ];

        for (int i = 0; i < 7; i++)
        {
            float y = -300 + (i * 100);
            Element rule = CreateElement(
                $"Dashboard scanline {i + 1}",
                2,
                fullLength,
                new RectShape
                {
                    Name = { Value = $"Metric rule {i + 1}" },
                    Width = { Value = 1380 },
                    Height = { Value = 2 },
                    Fill = { Value = new SolidColorBrush(Color.Parse(i % 2 == 0 ? "#33ffffff" : "#2243e7ff")) },
                    Transform = { Value = new TransformGroup { Children = { new TranslateTransform(120, y) } } },
                }
            );
            elements.Add(rule);
        }

        int barCount = Math.Clamp((int)MathF.Round(12 * density), 8, 18);
        for (int i = 0; i < barCount; i++)
        {
            float targetHeight = 140 + (float)((context.Random.Noise("bar-height", i) + 1) * 190);
            float x = -620 + (i * (1120f / Math.Max(1, barCount - 1))) + context.Random.Range(-18, 18);
            float y = 220 - (targetHeight / 2);
            Element bar = CreateElement(
                $"Dashboard metric bar {i + 1}",
                5 + i,
                fullLength,
                new RoundedRectShape
                {
                    Name = { Value = $"Seeded metric bar {i + 1}" },
                    Width = { Value = 46 + context.Random.Range(-8, 16) },
                    Height = { Value = 20 },
                    CornerRadius = { Value = new CornerRadius(18) },
                    Fill =
                    {
                        Value = CreateLinearGradient(
                            i % 3 == 0 ? palette.Accent : palette.SecondaryAccent,
                            i % 3 == 0 ? palette.SecondaryAccent : palette.Accent
                        ),
                    },
                    Transform =
                    {
                        Value = new TransformGroup { Children = { new TranslateTransform(x, y + (targetHeight / 2)) } },
                    },
                    FilterEffect =
                    {
                        Value = new FilterEffectGroup
                        {
                            Children = { CreateDropShadow(0, 10, 16 * intensity, "#77000000"), CreateBrightness(110) },
                        },
                    },
                }
            );

            elements.Add(WithFirstObjectAnimations(bar, barObject =>
                {
                    AddFloatAnimation(
                        barObject,
                        nameof(Drawable.Opacity),
                        (0, 0, typeof(CubicEaseOut)),
                        (0.35 + (i * 0.05), 100, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, 82, typeof(SineEaseInOut))
                    );
                    AddFloatAnimation(
                        barObject,
                        nameof(RectShape.Height),
                        (0, 20, typeof(CubicEaseOut)),
                        (0.65 + (i * 0.04), targetHeight, typeof(CubicEaseOut)),
                        (
                            context.Metadata.DurationSeconds,
                            targetHeight + context.Random.Range(-80, 80),
                            typeof(SineEaseInOut)
                        )
                    );
                    JsonObject translate = GetTransformChildJson(barObject, typeof(TranslateTransform));
                    AddFloatAnimation(
                        translate,
                        nameof(TranslateTransform.Y),
                        (0, y + (targetHeight / 2), typeof(CubicEaseOut)),
                        (0.65 + (i * 0.04), y, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, y + context.Random.Range(-30, 30), typeof(SineEaseInOut))
                    );
                }));
        }

        elements.Add(
            CreateTextElement(
                "Dashboard title",
                "Metric title",
                title,
                30,
                76,
                6,
                -710,
                -360,
                palette.Foreground,
                fullLength
            )
        );
        elements.Add(
            CreateTextElement(
                "Dashboard subtitle",
                "Metric subtitle",
                subtitle,
                31,
                28,
                4,
                -708,
                -270,
                palette.Foreground,
                fullLength
            )
        );
        elements.Add(
            CreateTextElement(
                "Dashboard value label",
                "Metric value",
                $"{(int)(StableHash(context.Seed) % 9000) + 1000}",
                32,
                96,
                2,
                520,
                -335,
                palette.Accent,
                fullLength
            )
        );

        return CreateRender(context, elements);
    }

    private static CompositionRender RenderGlitchCollage(CompositionContext context)
    {
        Palette palette = ResolvePalette(context, offset: 5);
        string title = ReadString(context.ResolvedProps, "title", "Glitch cut");
        string subtitle = ReadString(context.ResolvedProps, "subtitle", "Chromatic collage");
        float intensity = ReadFloat(context.ResolvedProps, "intensity", 1);
        float density = ReadFloat(context.ResolvedProps, "density", 1);
        TimeSpan fullLength = TimeSpan.FromSeconds(context.Metadata.DurationSeconds);

        List<Element> elements =
        [
            CreateElement(
                "Glitch collage background",
                0,
                fullLength,
                new RectShape
                {
                    Name = { Value = "Chromatic cutout field" },
                    Width = { Value = context.Metadata.Width },
                    Height = { Value = context.Metadata.Height },
                    Fill = { Value = CreateLinearGradient(palette.BackgroundA, palette.BackgroundB) },
                    FilterEffect =
                    {
                        Value = new FilterEffectGroup
                        {
                            Children = { CreateHighContrast(12), CreateColorShift((int)(4 * intensity)) },
                        },
                    },
                }
            ),
        ];

        int sliceCount = Math.Clamp((int)MathF.Round(8 * density), 6, 14);
        for (int i = 0; i < sliceCount; i++)
        {
            float width = 280 + context.Random.Range(80, 420);
            float height = 34 + context.Random.Range(20, 110);
            float x = context.Random.Range(-720, 720);
            float y = context.Random.Range(-310, 290);
            float endX = x + context.Random.Range(-260, 260);
            Element slice = CreateElement(
                $"Glitch collage slice {i + 1}",
                4 + i,
                fullLength,
                new RectShape
                {
                    Name = { Value = $"Seeded glitch slice {i + 1}" },
                    Width = { Value = width },
                    Height = { Value = height },
                    Fill =
                    {
                        Value = CreateLinearGradient(
                            i % 2 == 0 ? palette.Accent : "#eeffffff",
                            i % 2 == 0 ? palette.SecondaryAccent : palette.Accent
                        ),
                    },
                    Transform =
                    {
                        Value = new TransformGroup
                        {
                            Children =
                            {
                                new TranslateTransform(x, y),
                                new RotationTransform(context.Random.Range(-7, 7)),
                            },
                        },
                    },
                    FilterEffect =
                    {
                        Value = new FilterEffectGroup
                        {
                            Children =
                            {
                                CreateMosaic(5 + (i % 4 * 3)),
                                CreateColorShift((int)(3 + (i % 5) * intensity)),
                                CreateDropShadow(16, 16, 8 * intensity, "#88000000"),
                            },
                        },
                    },
                }
            );

            elements.Add(WithFirstObjectAnimations(slice, sliceObject =>
                {
                    AddFloatAnimation(
                        sliceObject,
                        nameof(Drawable.Opacity),
                        (0, 0, typeof(CubicEaseOut)),
                        (0.2 + (i * 0.06), 88, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, 52 + (i % 4 * 8), typeof(SineEaseInOut))
                    );
                    AddFloatAnimation(
                        GetTransformChildJson(sliceObject, typeof(TranslateTransform)),
                        nameof(TranslateTransform.X),
                        (0, x + context.Random.Range(-420, 420), typeof(CubicEaseOut)),
                        (0.55 + (i * 0.05), x, typeof(CubicEaseOut)),
                        (context.Metadata.DurationSeconds, endX, typeof(SineEaseInOut))
                    );
                }));
        }

        Element titleElement = CreateElement(
            "Glitch title",
            30,
            fullLength,
            new TextBlock
            {
                Name = { Value = "Hard cut title" },
                Text = { Value = title },
                Size = { Value = 112 + context.Random.Range(-12, 10) },
                Spacing = { Value = 2 },
                Fill = { Value = new SolidColorBrush(Color.Parse(palette.Foreground)) },
                Transform =
                {
                    Value = new TransformGroup
                    {
                        Children =
                        {
                            new TranslateTransform(
                                -610 + context.Random.Range(-80, 120),
                                118 + context.Random.Range(-40, 60)
                            ),
                        },
                    },
                },
                FilterEffect =
                {
                    Value = new FilterEffectGroup
                    {
                        Children =
                        {
                            CreateColorShift((int)(8 * intensity)),
                            CreateDropShadow(12, 18, 10, "#aa000000"),
                        },
                    },
                },
            }
        );
        elements.Add(WithFirstObjectAnimations(titleElement, titleObject =>
            {
                AddFloatAnimation(
                    titleObject,
                    nameof(Drawable.Opacity),
                    (0, 0, typeof(CubicEaseOut)),
                    (0.45, 100, typeof(CubicEaseOut)),
                    (context.Metadata.DurationSeconds - 0.25, 100, typeof(SineEaseInOut)),
                    (context.Metadata.DurationSeconds, 0, typeof(SineEaseInOut))
                );
                AddFloatAnimation(
                    titleObject,
                    nameof(TextBlock.Spacing),
                    (0, 18, typeof(CubicEaseOut)),
                    (0.9, 2, typeof(CubicEaseOut)),
                    (context.Metadata.DurationSeconds, 8, typeof(SineEaseInOut))
                );
            }));
        elements.Add(
            CreateTextElement(
                "Glitch subtitle",
                "Hard cut subtitle",
                subtitle,
                31,
                30,
                6,
                -600,
                238,
                palette.Foreground,
                fullLength
            )
        );

        return CreateRender(context, elements);
    }

    private static CompositionRender RenderDepthStage3DLaunch(CompositionContext context)
    {
        Palette palette = ResolvePalette(context, offset: 6);
        string title = ReadString(context.ResolvedProps, "title", "Launch stage");
        string subtitle = ReadString(context.ResolvedProps, "subtitle", "Spatial motion with camera depth");
        float intensity = ReadFloat(context.ResolvedProps, "intensity", 1);
        double duration = context.Metadata.DurationSeconds;
        TimeSpan fullLength = TimeSpan.FromSeconds(duration);

        float camStartX = -180 + context.Random.Range(-60, 40);
        float camEndX = 150 + context.Random.Range(-40, 60);
        float camStartY = -36 + context.Random.Range(-24, 24);
        float camEndY = -88 + context.Random.Range(-24, 24);

        List<Element> elements =
        [
            CreateElement(
                "3D stage background",
                0,
                fullLength,
                new RectShape
                {
                    Name = { Value = "Launch gradient backdrop" },
                    Width = { Value = context.Metadata.Width },
                    Height = { Value = context.Metadata.Height },
                    Fill = { Value = CreateLinearGradient(palette.BackgroundA, palette.BackgroundB) },
                }
            ),
        ];

        var scene3D = new Scene3D
        {
            Name = { Value = "Launch 3D stage" },
            AmbientIntensity = { Value = 0.28f },
            Camera =
            {
                Value = new PerspectiveCamera
                {
                    Position = { Value = new Vector3(camStartX, camStartY, -980f) },
                    Target = { Value = new Vector3(0, 0, -20f) },
                    Up = { Value = -Vector3.UnitY },
                    FieldOfView = { Value = 58f },
                },
            },
            FilterEffect =
            {
                Value = new FilterEffectGroup
                {
                    Children =
                    {
                        new Bloom
                        {
                            Radius = { Value = 14f * intensity },
                            Threshold = { Value = 0.65f },
                            Intensity = { Value = 0.45f * intensity },
                        },
                    },
                },
            },
        };
        Element stageElement = CreateElement("3D camera stage", 10, fullLength, scene3D);
        ((PortalObject)stageElement.Objects[0]).Count.Value = 5;
        elements.Add(WithObjectAnimations(stageElement, typeof(Scene3D), scene3DJson =>
            {
                JsonObject cameraJson = (JsonObject)scene3DJson[nameof(Scene3D.Camera)]!;
                AddVector3Animation(
                    cameraJson,
                    nameof(Camera3D.Position),
                    (0, new Vector3(camStartX, camStartY, -980f), typeof(CubicEaseOut)),
                    (
                        duration * 0.55,
                        new Vector3(camStartX * 0.15f, (camStartY + camEndY) * 0.5f, -840f),
                        typeof(SineEaseInOut)
                    ),
                    (duration, new Vector3(camEndX, camEndY, -740f), typeof(SineEaseInOut))
                );
                AddVector3Animation(
                    cameraJson,
                    nameof(Camera3D.Target),
                    (0, new Vector3(0, 10f, -40f), typeof(CubicEaseOut)),
                    (duration, new Vector3(0, -16f, 40f), typeof(SineEaseInOut))
                );
                AddFloatAnimation(
                    cameraJson,
                    nameof(PerspectiveCamera.FieldOfView),
                    (0, 58f, typeof(CubicEaseOut)),
                    (duration, 48f, typeof(SineEaseInOut))
                );
            }));

        var subjectGroup = new Group3D
        {
            Name = { Value = "Seeded 3D hero cluster" },
            Position = { Value = new Vector3(context.Random.Range(-40, 40), 40f, 150f) },
            Children =
            {
                new Cube3D
                {
                    Name = { Value = "Primary stage monolith" },
                    Width = { Value = 220f },
                    Height = { Value = 220f },
                    Depth = { Value = 220f },
                    Rotation = { Value = new Vector3(14f, 24f, 0f) },
                    Material =
                    {
                        Value = new PBRMaterial
                        {
                            Albedo = { Value = Color.Parse(palette.Accent) },
                            Metallic = { Value = 0.35f },
                            Roughness = { Value = 0.30f },
                        },
                    },
                },
                new Cube3D
                {
                    Name = { Value = "Accent depth prism" },
                    Position = { Value = new Vector3(190f, -95f, 120f) },
                    Width = { Value = 110f },
                    Height = { Value = 110f },
                    Depth = { Value = 110f },
                    Rotation = { Value = new Vector3(-18f, 42f, 12f) },
                    Material =
                    {
                        Value = new PBRMaterial
                        {
                            Albedo = { Value = Color.Parse(palette.SecondaryAccent) },
                            Metallic = { Value = 0.45f },
                            Roughness = { Value = 0.25f },
                        },
                    },
                },
            },
        };
        Element subjectElement = CreateElement("3D hero subject", 11, fullLength, subjectGroup);
        elements.Add(WithFirstObjectAnimations(subjectElement, groupJson =>
            {
                AddVector3Animation(
                    groupJson,
                    nameof(Object3D.Rotation),
                    (0, new Vector3(6f, -18f, 0f), typeof(CubicEaseOut)),
                    (duration, new Vector3(18f, 34f, 4f), typeof(SineEaseInOut))
                );
            }));

        var heroTitle = new TextBlock
        {
            Name = { Value = "3D foreground title" },
            Text = { Value = title },
            Size = { Value = 104 },
            Spacing = { Value = 6 },
            Fill = { Value = new SolidColorBrush(Color.Parse(palette.Foreground)) },
            FilterEffect =
            {
                Value = new FilterEffectGroup { Children = { CreateDropShadow(0, 14, 16, "#aa000000") } },
            },
        };
        var heroTitleCard = new DrawableObject3D
        {
            Name = { Value = "Foreground title 3D card" },
            Position = { Value = new Vector3(0, -210f, -150f) },
        };
        Element titleCardElement = CreateElement("3D title card", 12, fullLength, heroTitle);
        titleCardElement.AddObject(heroTitleCard);
        ((PortalObject)titleCardElement.Objects[1]).Count.Value = 0;
        ((PortalObject)titleCardElement.Objects[1]).Clear.Value = false;
        double titleRevealEnd = Math.Min(0.75, duration * 0.25);
        double titleFadeStart = Math.Max(titleRevealEnd + ((duration - titleRevealEnd) * 0.5), duration - 0.5);
        if (titleFadeStart >= duration)
            titleFadeStart = duration * 0.80;
        elements.Add(WithFirstObjectAnimations(titleCardElement, titleJson =>
            {
                AddFloatAnimation(
                    titleJson,
                    nameof(Drawable.Opacity),
                    (0, 0, typeof(CubicEaseOut)),
                    (titleRevealEnd, 100, typeof(CubicEaseOut)),
                    (titleFadeStart, 100, typeof(SineEaseInOut)),
                    (duration, 0, typeof(CubicEaseIn))
                );
            }));

        var heroSubtitle = new TextBlock
        {
            Name = { Value = "3D midground subtitle" },
            Text = { Value = subtitle },
            Size = { Value = 36 },
            Spacing = { Value = 4 },
            Fill = { Value = new SolidColorBrush(Color.Parse(palette.Foreground)) },
        };
        var subtitleCard = new DrawableObject3D
        {
            Name = { Value = "Midground subtitle 3D card" },
            Position = { Value = new Vector3(0, 235f, -65f) },
        };
        Element subtitleCardElement = CreateElement("3D subtitle card", 13, fullLength, heroSubtitle);
        subtitleCardElement.AddObject(subtitleCard);
        ((PortalObject)subtitleCardElement.Objects[1]).Count.Value = 0;
        ((PortalObject)subtitleCardElement.Objects[1]).Clear.Value = false;
        double subHold = Math.Min(0.18, duration * 0.12);
        double subRevealEnd = Math.Min(0.95, Math.Max(subHold + ((duration - subHold) * 0.22), duration * 0.30));
        double subFadeStart = Math.Max(subRevealEnd + ((duration - subRevealEnd) * 0.5), duration - 0.4);
        if (subFadeStart >= duration)
            subFadeStart = subRevealEnd + ((duration - subRevealEnd) * 0.65);
        elements.Add(WithFirstObjectAnimations(subtitleCardElement, subtitleJson =>
            {
                AddFloatAnimation(
                    subtitleJson,
                    nameof(Drawable.Opacity),
                    (0, 0, typeof(CubicEaseOut)),
                    (subHold, 0, typeof(CubicEaseOut)),
                    (subRevealEnd, 92, typeof(CubicEaseOut)),
                    (subFadeStart, 92, typeof(SineEaseInOut)),
                    (duration, 0, typeof(CubicEaseIn))
                );
            }));

        elements.Add(
            CreateElement(
                "3D key light",
                14,
                fullLength,
                new DirectionalLight3D
                {
                    Name = { Value = "Stage key light" },
                    Direction = { Value = new Vector3(0.45f, 0.9f, 0.85f) },
                    Intensity = { Value = 1.6f * intensity },
                    CastsShadow = { Value = true },
                }
            )
        );

        elements.Add(
            CreateElement(
                "3D rim light",
                15,
                fullLength,
                new PointLight3D
                {
                    Name = { Value = "Stage rim light" },
                    Position = { Value = new Vector3(-260f, -180f, -120f) },
                    Color = { Value = Color.Parse(palette.Accent) },
                    Intensity = { Value = 2.2f * intensity },
                }
            )
        );

        return CreateRender(context, elements, includeDimensions: true);
    }

    private static CompositionRender RenderEditorialStrokeReveal(CompositionContext context)
    {
        Palette palette = ResolvePalette(context, offset: 7);
        string title = ReadString(context.ResolvedProps, "title", "Editorial stroke");
        string subtitle = ReadString(context.ResolvedProps, "subtitle", "Path-driven motion and grain");
        float density = ReadFloat(context.ResolvedProps, "density", 1);
        float intensity = ReadFloat(context.ResolvedProps, "intensity", 1);
        double duration = context.Metadata.DurationSeconds;
        TimeSpan fullLength = TimeSpan.FromSeconds(duration);

        List<Element> elements =
        [
            CreateElement(
                "Editorial grain backdrop",
                0,
                fullLength,
                new RectShape
                {
                    Name = { Value = "Editorial paper field" },
                    Width = { Value = context.Metadata.Width },
                    Height = { Value = context.Metadata.Height },
                    Fill = { Value = CreateLinearGradient(palette.BackgroundA, palette.BackgroundB) },
                    FilterEffect =
                    {
                        Value = new FilterEffectGroup
                        {
                            Children =
                            {
                                new FilmGrain
                                {
                                    Amount = { Value = 14f * intensity },
                                    Size = { Value = 1.4f },
                                    Softness = { Value = 45f },
                                },
                            },
                        },
                    },
                }
            ),
        ];

        float sx = context.Metadata.Width / 1920f;
        float sy = context.Metadata.Height / 1080f;
        static string F(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);
        string[] strokePaths =
        [
            $"M 0 {F(120 * sy)} C {F(280 * sx)} 0, {F(560 * sx)} {F(220 * sy)}, {F(920 * sx)} {F(80 * sy)} S {F(1340 * sx)} {F(10 * sy)}, {F(1560 * sx)} {F(130 * sy)}",
            $"M 0 0 L {F(1600 * sx)} 0 L {F(1600 * sx)} {F(840 * sy)} L 0 {F(840 * sy)} Z",
            $"M 0 {F(80 * sy)} Q {F(340 * sx)} 0, {F(680 * sx)} {F(80 * sy)} T {F(1360 * sx)} {F(80 * sy)}",
            $"M 0 {F(160 * sy)} C {F(260 * sx)} {F(20 * sy)}, {F(560 * sx)} {F(20 * sy)}, {F(820 * sx)} {F(160 * sy)}",
        ];
        float[] strokeOffsetsY = [-310f * sy, 0f, 300f * sy, -240f * sy];
        int strokeCount = Math.Clamp((int)MathF.Round(3 * density), 2, strokePaths.Length);
        for (int i = 0; i < strokeCount; i++)
        {
            string strokeColor = i % 2 == 0 ? palette.Accent : palette.SecondaryAccent;
            float thickness = i == 1 ? 3f : 6f + (i * 1.5f);
            float offsetY = strokeOffsetsY[i] + (i == 1 ? 0f : context.Random.Range(-18, 18) * sy);
            var pen = CreatePen(strokeColor, thickness);
            pen.TrimStart.Value = 0f;
            pen.TrimEnd.Value = 0f;

            Element strokeElement = CreateElement(
                $"Editorial stroke path {i + 1}",
                4 + i,
                fullLength,
                new GeometryShape
                {
                    Name = { Value = $"Seeded trim path {i + 1}" },
                    Data = { Value = PathGeometry.Parse(strokePaths[i]) },
                    Fill = { Value = null },
                    Pen = { Value = pen },
                    Transform =
                    {
                        Value = new TransformGroup
                        {
                            Children =
                            {
                                new TranslateTransform(i == 1 ? 0f : context.Random.Range(-40, 40) * sx, offsetY),
                            },
                        },
                    },
                }
            );

            double staggerStep = Math.Min(0.14, (duration * 0.18) / Math.Max(1, strokeCount));
            double drawStart = i * staggerStep;
            double drawEnd = Math.Min(drawStart + 1.35, drawStart + ((duration - drawStart) * 0.55));
            double exitStart = Math.Max(drawEnd + ((duration - drawEnd) * 0.35), duration - 1.1);
            if (exitStart >= duration)
                exitStart = drawEnd + ((duration - drawEnd) * 0.5);
            elements.Add(WithFirstObjectAnimations(strokeElement, shapeJson =>
                {
                    JsonObject penJson = (JsonObject)shapeJson[nameof(Shape.Pen)]!;
                    AddFloatAnimation(
                        penJson,
                        nameof(Pen.TrimEnd),
                        (drawStart, 0f, typeof(CubicEaseOut)),
                        (drawEnd, 100f, typeof(CubicEaseOut))
                    );
                    AddFloatAnimation(
                        penJson,
                        nameof(Pen.TrimStart),
                        (exitStart, 0f, typeof(CubicEaseIn)),
                        (duration, 100f, typeof(CubicEaseIn))
                    );
                }));
        }

        float scale = MathF.Min(sx, sy);
        var underlinePen = CreatePen(palette.Accent, MathF.Max(1f, 5f * scale));
        underlinePen.TrimEnd.Value = 0f;
        Element underlineElement = CreateElement(
            "Editorial underline stroke",
            20,
            fullLength,
            new GeometryShape
            {
                Name = { Value = "Headline rule stroke" },
                Data = { Value = PathGeometry.Parse($"M 0 0 L {F(620 * sx)} 0") },
                Fill = { Value = null },
                Pen = { Value = underlinePen },
                Transform = { Value = new TransformGroup { Children = { new TranslateTransform(0, 56f * sy) } } },
            }
        );
        double ruleStart = Math.Min(0.28, duration * 0.14);
        double ruleEnd = Math.Min(1.15, Math.Max(ruleStart + ((duration - ruleStart) * 0.30), duration * 0.40));
        elements.Add(WithFirstObjectAnimations(underlineElement, ruleJson =>
            {
                JsonObject penJson = (JsonObject)ruleJson[nameof(Shape.Pen)]!;
                AddFloatAnimation(
                    penJson,
                    nameof(Pen.TrimEnd),
                    (ruleStart, 0f, typeof(CubicEaseOut)),
                    (ruleEnd, 100f, typeof(ExponentialEaseOut))
                );
            }));

        Element titleElement = CreateElement(
            "Editorial stroke title",
            30,
            fullLength,
            new TextBlock
            {
                Name = { Value = "Editorial headline" },
                Text = { Value = title },
                Size = { Value = 104f * scale },
                Spacing = { Value = 6f * scale },
                Fill = { Value = new SolidColorBrush(Color.Parse(palette.Foreground)) },
                Transform = { Value = new TransformGroup { Children = { new TranslateTransform(0, -18f * sy) } } },
                FilterEffect =
                {
                    Value = new FilterEffectGroup
                    {
                        Children = { CreateDropShadow(0, 10f * scale, 12f * scale, "#88000000") },
                    },
                },
            }
        );
        double edTitleReveal = Math.Min(0.55, duration * 0.25);
        double edTitleFadeStart = Math.Max(edTitleReveal + ((duration - edTitleReveal) * 0.5), duration - 0.5);
        if (edTitleFadeStart >= duration)
            edTitleFadeStart = duration * 0.80;
        double edTitleSpacingEnd = Math.Min(0.95, duration * 0.45);
        double edTitleMoveEnd = Math.Min(0.70, duration * 0.35);
        elements.Add(WithFirstObjectAnimations(titleElement, titleJson =>
            {
                AddFloatAnimation(
                    titleJson,
                    nameof(Drawable.Opacity),
                    (0, 0, typeof(CubicEaseOut)),
                    (edTitleReveal, 100, typeof(CubicEaseOut)),
                    (edTitleFadeStart, 100, typeof(SineEaseInOut)),
                    (duration, 0, typeof(CubicEaseIn))
                );
                AddFloatAnimation(
                    titleJson,
                    nameof(TextBlock.Spacing),
                    (0, 18f * scale, typeof(CubicEaseOut)),
                    (edTitleSpacingEnd, 6f * scale, typeof(CubicEaseOut))
                );
                AddFloatAnimation(
                    GetTransformChildJson(titleJson, typeof(TranslateTransform)),
                    nameof(TranslateTransform.Y),
                    (0, 26f * sy, typeof(CubicEaseOut)),
                    (edTitleMoveEnd, -18f * sy, typeof(ExponentialEaseOut))
                );
            }));

        Element subtitleElement = CreateElement(
            "Editorial stroke subtitle",
            31,
            fullLength,
            new TextBlock
            {
                Name = { Value = "Editorial subhead" },
                Text = { Value = subtitle },
                Size = { Value = 34f * scale },
                Spacing = { Value = 4f * scale },
                Fill = { Value = new SolidColorBrush(Color.Parse(palette.Foreground)) },
                Transform = { Value = new TransformGroup { Children = { new TranslateTransform(0, 106f * sy) } } },
            }
        );
        double edSubHold = Math.Min(0.12, duration * 0.10);
        double edSubReveal = Math.Min(0.72, Math.Max(edSubHold + ((duration - edSubHold) * 0.25), duration * 0.32));
        double edSubFadeStart = Math.Max(edSubReveal + ((duration - edSubReveal) * 0.5), duration - 0.4);
        if (edSubFadeStart >= duration)
            edSubFadeStart = edSubReveal + ((duration - edSubReveal) * 0.65);
        double edSubMoveEnd = Math.Min(0.75, Math.Max(edSubHold + ((duration - edSubHold) * 0.30), duration * 0.36));
        elements.Add(WithFirstObjectAnimations(subtitleElement, subtitleJson =>
            {
                AddFloatAnimation(
                    subtitleJson,
                    nameof(Drawable.Opacity),
                    (0, 0, typeof(CubicEaseOut)),
                    (edSubHold, 0, typeof(CubicEaseOut)),
                    (edSubReveal, 92, typeof(CubicEaseOut)),
                    (edSubFadeStart, 92, typeof(SineEaseInOut)),
                    (duration, 0, typeof(CubicEaseIn))
                );
                AddFloatAnimation(
                    GetTransformChildJson(subtitleJson, typeof(TranslateTransform)),
                    nameof(TranslateTransform.Y),
                    (edSubHold, 134f * sy, typeof(CubicEaseOut)),
                    (edSubMoveEnd, 106f * sy, typeof(CubicEaseOut))
                );
            }));

        return CreateRender(context, elements, includeDimensions: true);
    }

    private static CompositionRender RenderShortformHookCaption(CompositionContext context)
    {
        Palette palette = ResolvePalette(context, offset: 8);
        string title = ReadString(context.ResolvedProps, "title", "Stop scrolling");
        string subtitle = ReadString(context.ResolvedProps, "subtitle", "Here is why this format works");
        double duration = context.Metadata.DurationSeconds;
        TimeSpan fullLength = TimeSpan.FromSeconds(duration);

        double hookEnd = Math.Min(2.2, duration * 0.25);
        double beat1End = hookEnd + ((duration - hookEnd) * 0.48);
        double payoffStart = beat1End + ((duration - beat1End) * 0.55);
        double beat1Length = beat1End - hookEnd;
        double beat2Length = duration - beat1End;
        float sx = context.Metadata.Width / 1080f;
        float sy = context.Metadata.Height / 1920f;
        float scale = MathF.Min(sx, sy);

        List<Element> elements =
        [
            CreateElement(
                "Vertical background",
                0,
                fullLength,
                new RectShape
                {
                    Name = { Value = "Vertical gradient backdrop" },
                    Width = { Value = context.Metadata.Width },
                    Height = { Value = context.Metadata.Height },
                    Fill = { Value = CreateLinearGradient(palette.BackgroundA, palette.BackgroundB) },
                }
            ),
        ];

        Element hookBand = CreateTimedElement(
            "Opening hook accent band",
            5,
            TimeSpan.Zero,
            TimeSpan.FromSeconds(hookEnd),
            new RectShape
            {
                Name = { Value = "Hook emphasis card" },
                Width = { Value = MathF.Round(context.Metadata.Width * 0.84f) },
                Height = { Value = MathF.Round(260f * sy) },
                Fill = { Value = CreateLinearGradient(palette.Accent, palette.SecondaryAccent) },
                Transform =
                {
                    Value = new TransformGroup
                    {
                        Children =
                        {
                            new TranslateTransform(0, -180f * sy),
                            new ScaleTransform { Scale = { Value = 100f } },
                        },
                    },
                },
                FilterEffect =
                {
                    Value = new FilterEffectGroup
                    {
                        Children = { CreateDropShadow(0, 18f * scale, 22f * scale, "#aa000000") },
                    },
                },
            }
        );
        elements.Add(WithFirstObjectAnimations(hookBand, bandJson =>
            {
                AddFloatAnimation(
                    GetTransformChildJson(bandJson, typeof(ScaleTransform)),
                    nameof(ScaleTransform.Scale),
                    (0, 108f, typeof(CubicEaseOut)),
                    (Math.Min(0.32, hookEnd * 0.5), 100f, typeof(BackEaseOut))
                );
            }));

        Element hookTitle = CreateTimedElement(
            "Opening hook headline",
            10,
            TimeSpan.Zero,
            TimeSpan.FromSeconds(hookEnd),
            new TextBlock
            {
                Name = { Value = "Hook headline" },
                Text = { Value = title },
                Size = { Value = 92f * scale },
                Spacing = { Value = 2f * scale },
                Fill = { Value = new SolidColorBrush(Color.Parse(palette.Foreground)) },
                Transform =
                {
                    Value = new TransformGroup
                    {
                        Children =
                        {
                            new TranslateTransform(0, -180f * sy),
                            new ScaleTransform { Scale = { Value = 100f } },
                        },
                    },
                },
                FilterEffect =
                {
                    Value = new FilterEffectGroup
                    {
                        Children = { CreateDropShadow(0, 10f * scale, 14f * scale, "#cc000000") },
                    },
                },
            }
        );
        elements.Add(WithFirstObjectAnimations(hookTitle, hookJson =>
            {
                AddFloatAnimation(
                    GetTransformChildJson(hookJson, typeof(ScaleTransform)),
                    nameof(ScaleTransform.Scale),
                    (0, 112f, typeof(CubicEaseOut)),
                    (Math.Min(0.28, hookEnd * 0.45), 100f, typeof(CubicEaseOut))
                );
            }));

        Element beat1Text = CreateTimedElement(
            "Beat 1 tension turn",
            12,
            TimeSpan.FromSeconds(hookEnd),
            TimeSpan.FromSeconds(beat1Length),
            new TextBlock
            {
                Name = { Value = "Tension beat headline" },
                Text = { Value = subtitle },
                Size = { Value = 64f * scale },
                Spacing = { Value = 2f * scale },
                Fill = { Value = new SolidColorBrush(Color.Parse(palette.Foreground)) },
                Transform = { Value = new TransformGroup { Children = { new TranslateTransform(0, -120f * sy) } } },
                FilterEffect =
                {
                    Value = new FilterEffectGroup
                    {
                        Children = { CreateDropShadow(0, 8f * scale, 12f * scale, "#bb000000") },
                    },
                },
            }
        );
        elements.Add(WithFirstObjectAnimations(beat1Text, beatJson =>
            {
                AddFloatAnimation(
                    GetTransformChildJson(beatJson, typeof(TranslateTransform)),
                    nameof(TranslateTransform.Y),
                    (0, -84f * sy, typeof(CubicEaseOut)),
                    (Math.Min(0.32, beat1Length * 0.5), -120f * sy, typeof(CubicEaseOut))
                );
                AddFloatAnimation(
                    beatJson,
                    nameof(Drawable.Opacity),
                    (0, 0f, typeof(CubicEaseOut)),
                    (Math.Min(0.22, beat1Length * 0.35), 100f, typeof(CubicEaseOut))
                );
            }));

        Element beat2Text = CreateTimedElement(
            "Beat 2 payoff",
            14,
            TimeSpan.FromSeconds(beat1End),
            TimeSpan.FromSeconds(beat2Length),
            new TextBlock
            {
                Name = { Value = "Payoff beat headline" },
                Text = { Value = "Own the hook, edit, and payoff" },
                Size = { Value = 64f * scale },
                Spacing = { Value = 2f * scale },
                Fill = { Value = new SolidColorBrush(Color.Parse(palette.Foreground)) },
                Transform = { Value = new TransformGroup { Children = { new TranslateTransform(0, -120f * sy) } } },
                FilterEffect =
                {
                    Value = new FilterEffectGroup
                    {
                        Children = { CreateDropShadow(0, 8f * scale, 12f * scale, "#bb000000") },
                    },
                },
            }
        );
        elements.Add(WithFirstObjectAnimations(beat2Text, beatJson =>
            {
                AddFloatAnimation(
                    GetTransformChildJson(beatJson, typeof(TranslateTransform)),
                    nameof(TranslateTransform.Y),
                    (0, -84f * sy, typeof(CubicEaseOut)),
                    (Math.Min(0.32, beat2Length * 0.5), -120f * sy, typeof(CubicEaseOut))
                );
                AddFloatAnimation(
                    beatJson,
                    nameof(Drawable.Opacity),
                    (0, 0f, typeof(CubicEaseOut)),
                    (Math.Min(0.22, beat2Length * 0.35), 100f, typeof(CubicEaseOut))
                );
            }));

        string hookEndLabel = hookEnd.ToString("0.#", CultureInfo.InvariantCulture);
        float captionY = MathF.Round(context.Metadata.Height * 0.23f);
        (string Name, string Caption, double Start, double End)[] captionCues =
        [
            ("Caption cue 1", $"Watch the opening {hookEndLabel}s", 0.0, hookEnd),
            ("Caption cue 2", subtitle, hookEnd, beat1End),
            ("Caption cue 3", "Every beat earns the next", beat1End, duration),
        ];
        for (int i = 0; i < captionCues.Length; i++)
        {
            var cue = captionCues[i];
            elements.Add(
                CreateTimedElement(
                    cue.Name,
                    30 + i,
                    TimeSpan.FromSeconds(cue.Start),
                    TimeSpan.FromSeconds(cue.End - cue.Start),
                    new TextBlock
                    {
                        Name = { Value = $"Mobile safe caption {i + 1}" },
                        Text = { Value = cue.Caption },
                        Size = { Value = 52f * scale },
                        Spacing = { Value = 1f * scale },
                        Fill = { Value = new SolidColorBrush(Color.Parse(palette.Foreground)) },
                        Transform =
                        {
                            Value = new TransformGroup { Children = { new TranslateTransform(0, captionY) } },
                        },
                        FilterEffect =
                        {
                            Value = new FilterEffectGroup
                            {
                                Children = { CreateDropShadow(0, 6f * scale, 10f * scale, "#dd000000") },
                            },
                        },
                    }
                )
            );
        }

        SceneMarker[] markers =
        [
            new(
                MediaTime.Zero,
                $"Hook (0-{hookEndLabel}s)",
                Color.Parse(palette.Accent),
                "Open mid-action with an immediate visual question."
            ),
            new(
                MediaTime.FromSeconds(hookEnd),
                "But — complication",
                Color.Parse(palette.SecondaryAccent),
                "Shift tension or introduce the twist."
            ),
            new(
                MediaTime.FromSeconds(beat1End),
                "Therefore — resolution",
                Color.Parse(palette.Accent),
                "Deliver the concrete insight or visual payoff."
            ),
            new(
                MediaTime.FromSeconds(payoffStart),
                "Payoff / loop",
                Color.Parse(palette.SecondaryAccent),
                "Land cleanly or loop back into the opening frame."
            ),
        ];

        return CreateRender(context, elements, markers: markers, includeDimensions: true);
    }

    private static void AddNoiseDots(
        List<Element> elements,
        CompositionContext context,
        Palette palette,
        TimeSpan length,
        int zStart,
        int count
    )
    {
        for (int i = 0; i < count; i++)
        {
            float x = (float)(context.Random.Noise("noise-x", i) * 820);
            float y = (float)(context.Random.Noise("noise-y", i) * 420);
            float size = 10 + (float)((context.Random.Noise("noise-size", i) + 1) * 10);
            Element dot = CreateElement(
                $"Seeded noise dot {i + 1}",
                zStart + i,
                length,
                new EllipseShape
                {
                    Name = { Value = $"Deterministic noise dot {i + 1}" },
                    Width = { Value = size },
                    Height = { Value = size },
                    Fill =
                    {
                        Value = new SolidColorBrush(Color.Parse(i % 2 == 0 ? palette.Accent : palette.SecondaryAccent)),
                    },
                    Transform = { Value = new TransformGroup { Children = { new TranslateTransform(x, y) } } },
                    FilterEffect =
                    {
                        Value = new FilterEffectGroup
                        {
                            Children = { CreateBlur(1.4f), CreateDropShadow(0, 0, 10, "#8836f0ff") },
                        },
                    },
                }
            );

            elements.Add(WithFirstObjectAnimations(dot, dotObject =>
                {
                    AddFloatAnimation(
                        dotObject,
                        nameof(Drawable.Opacity),
                        (0, 0, typeof(CubicEaseOut)),
                        (0.8 + (i * 0.05), 78, typeof(CubicEaseOut)),
                        (length.TotalSeconds, 0, typeof(SineEaseInOut))
                    );
                }));
        }
    }

    private static CompositionRender CreateRender(
        CompositionContext context,
        IReadOnlyList<Element> elements,
        IReadOnlyList<SceneMarker>? markers = null,
        bool includeDimensions = false
    )
    {
        var patch = new JsonObject
        {
            ["Duration"] = context.Metadata.Duration,
            ["Elements"] = new JsonArray(elements.Select(SerializeWithoutIds).ToArray<JsonNode?>()),
        };
        if (includeDimensions || context.InputProps.ContainsKey("width") || context.InputProps.ContainsKey("height"))
        {
            patch["Width"] = context.Metadata.Width;
            patch["Height"] = context.Metadata.Height;
        }
        if (markers is { Count: > 0 })
        {
            patch["Markers"] = new JsonArray(markers.Select(SerializeWithoutIds).ToArray<JsonNode?>());
        }

        return new CompositionRender(
            context.Spec.Name,
            context.Seed,
            CloneObject(context.InputProps),
            CloneObject(context.ResolvedProps),
            context.Metadata,
            context.Sequences.ToArray(),
            context.Transitions.ToArray(),
            patch
        );
    }

    private static Element CreateTimedElement(
        string name,
        int zIndex,
        TimeSpan start,
        TimeSpan length,
        EngineObject obj
    )
    {
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = MediaTime.FromTimeSpan(start) },
            Length = { Value = MediaTime.FromTimeSpan(length) },
            ZIndex = { Value = zIndex },
        };
        element.AddObject(obj);
        return element;
    }

    private static Element CreateTextElement(
        string elementName,
        string objectName,
        string text,
        int zIndex,
        float size,
        float spacing,
        float x,
        float y,
        string color,
        TimeSpan length
    )
    {
        Element element = CreateElement(
            elementName,
            zIndex,
            length,
            new TextBlock
            {
                Name = { Value = objectName },
                Text = { Value = text },
                Size = { Value = size },
                Spacing = { Value = spacing },
                Fill = { Value = new SolidColorBrush(Color.Parse(color)) },
                Transform = { Value = new TransformGroup { Children = { new TranslateTransform(x, y) } } },
                FilterEffect =
                {
                    Value = new FilterEffectGroup { Children = { CreateDropShadow(8, 10, 10, "#88000000") } },
                },
            }
        );

        return WithFirstObjectAnimations(element, textObject =>
        {
            AddFloatAnimation(
                textObject,
                nameof(Drawable.Opacity),
                (0, 0, typeof(CubicEaseOut)),
                (0.9, 100, typeof(CubicEaseOut)),
                (length.TotalSeconds - 0.3, 100, typeof(SineEaseInOut)),
                (length.TotalSeconds, 0, typeof(SineEaseInOut))
            );
        });
    }

    private static RadialGradientBrush CreateRadialGradient(string innerColor, string outerColor)
    {
        return new RadialGradientBrush
        {
            Center = { Value = RelativePoint.Center },
            GradientOrigin = { Value = RelativePoint.Center },
            Radius = { Value = 72 },
            GradientStops =
            {
                new GradientStop(Color.Parse(innerColor), 0),
                new GradientStop(Color.Parse(outerColor), 1),
            },
        };
    }

    // Keyframes are authored on the serialized form (AddFloatAnimation works on JSON), so the element
    // is serialized, its first object animated, and the element rebuilt from that JSON.
    private static Element WithFirstObjectAnimations(Element element, Action<JsonObject> animate)
    {
        JsonObject elementJson = SerializeWithoutIds(element);
        animate(GetFirstObjectJson(elementJson));
        return DeserializeElement(elementJson);
    }

    private static Element WithObjectAnimations(Element element, Type objectType, Action<JsonObject> animate)
    {
        JsonObject elementJson = SerializeWithoutIds(element);
        string discriminator = IdentityHelper.WriteDiscriminator(objectType);
        JsonObject targetObject = ((JsonArray)elementJson[nameof(Element.Objects)]!)
            .OfType<JsonObject>()
            .Single(obj => string.Equals(obj["$type"]?.GetValue<string>(), discriminator, StringComparison.Ordinal));
        animate(targetObject);
        return DeserializeElement(elementJson);
    }

    private static Element DeserializeElement(JsonObject json)
    {
        return (Element)CoreSerializer.DeserializeFromJsonObject(CloneObject(json), typeof(Element))!;
    }

    private readonly record struct OrbitalLayout(
        float CenterBaseX,
        float CenterBaseY,
        float TitleBaseX,
        float TitleBaseY,
        int RingCount,
        float RingBaseSize,
        float RingGap,
        float SweepWidth,
        float SweepStartRotation,
        float SweepEndRotation,
        int NodeBaseCount,
        float NodeSpreadX,
        float NodeSpreadY
    );
}
