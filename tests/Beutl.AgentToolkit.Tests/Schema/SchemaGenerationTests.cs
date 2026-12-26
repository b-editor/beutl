using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio.Effects;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using SkiaSharp;
using MergePatchApplier = Beutl.AgentToolkit.MergePatch.MergePatch;

namespace Beutl.AgentToolkit.Tests.Schema;

public sealed class SchemaGenerationTests
{
    private Beutl.Services.LibraryService _library = null!;

    [SetUp]
    public void SetUpLibrary() => _library = TypeRegistration.CreateLibraryService();

    [TearDown]
    public void DisposeLibrary() => _library.Dispose();

    [Test]
    public void Schema_generators_read_only_their_own_library()
    {
        using var other = TypeRegistration.CreateLibraryService();
        _library.Register<FakeExtensionDrawable>("Fake.Extension.Drawable", "Fake Extension");

        Assert.Multiple(() =>
        {
            Assert.That(
                new SchemaGenerator(_library).Generate(typeFilter: nameof(FakeExtensionDrawable)).Types,
                Has.Count.EqualTo(1)
            );
            Assert.That(new SchemaGenerator(other).Generate(typeFilter: nameof(FakeExtensionDrawable)).Types, Is.Empty);
        });
    }

    [Test]
    public void Spring_easing_schema_documents_its_parameters()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(typeFilter: nameof(SpringEasing));
        TypeDescriptor spring = schema.Types.Single(type => type.Type == typeof(SpringEasing).FullName);

        // Easings are not engine objects, so the schema carries no property list for them (a spline's
        // control points are likewise absent); the parameterized object form is documented in the description.
        Assert.Multiple(() =>
        {
            Assert.That(spring.Category, Is.EqualTo(KnownLibraryItemFormats.Easing));
            Assert.That(spring.Properties, Is.Empty);
            Assert.That(
                spring.Description,
                Does.Contain("\"Mass\"")
                    .And.Contain("\"Stiffness\"")
                    .And.Contain("\"Damping\"")
                    .And.Contain("\"InitialVelocity\"")
                    .And.Contain("$type")
            );
        });
    }

    // #2885 step 3: a time property names Beutl.MediaTime, and its default still writes as TimeSpan text.
    [Test]
    public void A_time_property_names_MediaTime_and_writes_its_default_as_text()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(typeFilter: nameof(SourceVideo));
        PropertyDescriptor offset = schema
            .Types.Single(type => type.Type == typeof(SourceVideo).FullName)
            .Properties.Single(property => property.Name == nameof(SourceVideo.OffsetPosition));

        Assert.Multiple(() =>
        {
            Assert.That(offset.ValueType, Is.EqualTo(typeof(MediaTime).FullName));
            Assert.That(System.Text.Json.JsonSerializer.Serialize(offset.Default), Is.EqualTo("\"00:00:00\""));
        });
    }

    [Test]
    public void A_property_declared_as_a_base_class_names_the_types_that_fit()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(
            typeFilter: nameof(Scene3D),
            includeExamples: false
        );
        IReadOnlyList<PropertyDescriptor> properties = schema.Types.Single().Properties;
        IReadOnlyList<string>? Fits(string name) => properties.Single(property => property.Name == name).ConcreteTypes;

        Assert.Multiple(() =>
        {
            Assert.That(Fits(nameof(Scene3D.Objects)), Does.Contain("Cube3D"));
            Assert.That(Fits(nameof(Scene3D.Lights)), Does.Contain("PointLight3D"));
            Assert.That(Fits(nameof(Scene3D.Camera)), Does.Contain("PerspectiveCamera"));
            Assert.That(
                Fits(nameof(Scene3D.Skybox)),
                Is.EquivalentTo(
                    new[] { nameof(CubemapSkybox), nameof(EquirectangularSkybox), nameof(ProceduralSkybox) }
                )
            );
            Assert.That(Fits(nameof(Scene3D.AmbientIntensity)), Is.Null, "not a base class");
            Assert.That(Fits(nameof(Drawable.FilterEffect)), Is.Null, "too many to repeat on every drawable");
        });
    }

    [Test]
    public void Schema_exposes_every_builtin_3d_type_a_document_can_create()
    {
        // Reflect over the engine to check that every authorable 3D type is registered.
        Type[] bases =
        [
            typeof(Object3D),
            typeof(Beutl.Graphics3D.Camera.Camera3D),
            typeof(Beutl.Graphics3D.Lighting.Light3D),
            typeof(Beutl.Graphics3D.Materials.Material3D),
            typeof(Skybox3D),
            typeof(TextureSource),
        ];
        string[] builtinTypes = typeof(Object3D)
            .Assembly.GetExportedTypes()
            .Where(type =>
                !type.IsAbstract
                && bases.Any(type.IsSubclassOf)
                // Only a loaded Model3D makes these.
                && type != typeof(Beutl.Graphics3D.Models.MeshObject3D)
                && !typeof(IFallback).IsAssignableFrom(type)
            )
            .Select(type => type.FullName!)
            .ToArray();

        string[] listedTypes = new SchemaGenerator(_library)
            .Generate(includeProperties: false, includeExamples: false)
            .Types.Select(type => type.Type)
            .ToArray();

        Assert.That(listedTypes, Is.SupersetOf(builtinTypes));
    }

    [Test]
    public void A_visualizer_shape_property_names_every_builtin_shape()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(
            typeFilter: $"{nameof(AudioSpectrumDrawable)},{nameof(AudioWaveformDrawable)}",
            includeExamples: false
        );

        static string[] Builtin<TShape>() =>
            [
                .. typeof(TShape)
                    .Assembly.GetExportedTypes()
                    .Where(type =>
                        !type.IsAbstract
                        && type.IsSubclassOf(typeof(TShape))
                        && !typeof(IFallback).IsAssignableFrom(type)
                    )
                    .Select(type => type.Name),
            ];

        IReadOnlyList<string>? Fits<TDrawable>() =>
            schema
                .Types.Single(type => type.Type == typeof(TDrawable).FullName)
                .Properties.Single(property => property.Name == nameof(AudioSpectrumDrawable.Shape))
                .ConcreteTypes;

        Assert.Multiple(() =>
        {
            Assert.That(Builtin<SpectrumShape>(), Is.Not.Empty);
            Assert.That(Fits<AudioSpectrumDrawable>(), Is.EquivalentTo(Builtin<SpectrumShape>()));
            Assert.That(Builtin<WaveformShape>(), Is.Not.Empty);
            Assert.That(Fits<AudioWaveformDrawable>(), Is.EquivalentTo(Builtin<WaveformShape>()));
        });
    }

    [Test]
    public void An_element_is_described_with_the_names_its_enum_fields_take()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(
            typeFilter: nameof(Element),
            includeExamples: false
        );
        TypeDescriptor element = schema.Types.Single();
        FieldDescriptor Field(string name) => element.BaseFields.Single(field => field.Name == name);

        Assert.Multiple(() =>
        {
            Assert.That(element.Discriminator, Is.EqualTo(IdentityHelper.WriteDiscriminator(typeof(Element))));
            Assert.That(Field(nameof(Element.MatteMode)).EnumValues, Is.EqualTo(Enum.GetNames<MatteMode>()));
            Assert.That(
                Field(nameof(Element.MatteSourceKind)).EnumValues,
                Is.EqualTo(Enum.GetNames<MatteSourceKind>())
            );
            Assert.That(Field(nameof(Element.IsVisibleInOutput)).ValueType, Is.EqualTo(typeof(bool).FullName));
            Assert.That(Field(nameof(Element.Start)).EnumValues, Is.Null);
        });
    }

    [Test]
    public void A_vector_default_is_written_the_way_documents_write_it()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(typeFilter: "Cube3D", includeExamples: false);
        PropertyDescriptor position = schema.Types.Single().Properties.Single(property => property.Name == "Position");

        Assert.That(position.Default, Is.EqualTo("0,0,0"));
    }

    [Test]
    public void DiagonalClipping_ExposesSignedWidthAndAnimatedParametersWithoutMode()
    {
        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(DiagonalClipping));
        TypeDescriptor descriptor = schema.Types.Single(type => type.Type == typeof(DiagonalClipping).FullName);
        PropertyDescriptor width = descriptor.Properties.Single(property =>
            property.Name == nameof(DiagonalClipping.Width)
        );

        Assert.Multiple(() =>
        {
            Assert.That(generator.ListEffects().Select(effect => effect.Name), Does.Contain(nameof(DiagonalClipping)));
            Assert.That(descriptor.Properties.Select(property => property.Name), Does.Not.Contain("Mode"));
            Assert.That(width.Default, Is.EqualTo(0f));
            Assert.That(width.Range is null || width.Range.Minimum < 0, Is.True, "negative widths must be supported");
            foreach (
                string property in new[]
                {
                    nameof(DiagonalClipping.Angle),
                    nameof(DiagonalClipping.Position),
                    nameof(DiagonalClipping.Width),
                }
            )
            {
                Assert.That(
                    descriptor.Properties.Single(value => value.Name == property).Animatable,
                    Is.True,
                    property
                );
            }
        });
    }

    [Test]
    public void PolarCoordinates_ListsBothDirectionsAndAnAnimatedPercentage()
    {
        var generator = new SchemaGenerator(_library);
        EffectSummary effect = generator
            .ListEffects(intent: "polar")
            .Single(effect => effect.Name == nameof(PolarCoordinates));
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(PolarCoordinates));
        TypeDescriptor descriptor = schema.Types.Single(type => type.Type == typeof(PolarCoordinates).FullName);
        PropertyDescriptor direction = descriptor.Properties.Single(property =>
            property.Name == nameof(PolarCoordinates.Direction)
        );
        PropertyDescriptor amount = descriptor.Properties.Single(property =>
            property.Name == nameof(PolarCoordinates.Amount)
        );
        PropertyDescriptor innerRadius = descriptor.Properties.Single(property =>
            property.Name == nameof(PolarCoordinates.InnerRadius)
        );
        PropertyDescriptor scale = descriptor.Properties.Single(property =>
            property.Name == nameof(PolarCoordinates.Scale)
        );
        PropertyDescriptor angle = descriptor.Properties.Single(property =>
            property.Name == nameof(PolarCoordinates.Angle)
        );
        PropertyDescriptor swirl = descriptor.Properties.Single(property =>
            property.Name == nameof(PolarCoordinates.Swirl)
        );
        PropertyDescriptor sweepAngle = descriptor.Properties.Single(property =>
            property.Name == nameof(PolarCoordinates.SweepAngle)
        );
        PropertyDescriptor center = descriptor.Properties.Single(property =>
            property.Name == nameof(PolarCoordinates.Center)
        );
        PropertyDescriptor invertRadius = descriptor.Properties.Single(property =>
            property.Name == nameof(PolarCoordinates.InvertRadius)
        );
        PropertyDescriptor reverseAngle = descriptor.Properties.Single(property =>
            property.Name == nameof(PolarCoordinates.ReverseAngle)
        );
        PropertyDescriptor repeat = descriptor.Properties.Single(property =>
            property.Name == nameof(PolarCoordinates.Repeat)
        );
        PropertyDescriptor mirror = descriptor.Properties.Single(property =>
            property.Name == nameof(PolarCoordinates.Mirror)
        );
        PropertyDescriptor edgeMode = descriptor.Properties.Single(property =>
            property.Name == nameof(PolarCoordinates.EdgeMode)
        );
        PropertyDescriptor clipToBounds = descriptor.Properties.Single(property =>
            property.Name == nameof(PolarCoordinates.ClipToBounds)
        );

        Assert.Multiple(() =>
        {
            Assert.That(effect.IntentTags, Does.Contain("warp"));
            Assert.That(effect.IntentTags, Does.Contain("swirl"));
            Assert.That(
                effect.PropertyNames,
                Is.EquivalentTo(
                    new[]
                    {
                        nameof(PolarCoordinates.Direction),
                        nameof(PolarCoordinates.Amount),
                        nameof(PolarCoordinates.InnerRadius),
                        nameof(PolarCoordinates.Scale),
                        nameof(PolarCoordinates.Angle),
                        nameof(PolarCoordinates.Swirl),
                        nameof(PolarCoordinates.SweepAngle),
                        nameof(PolarCoordinates.Center),
                        nameof(PolarCoordinates.InvertRadius),
                        nameof(PolarCoordinates.ReverseAngle),
                        nameof(PolarCoordinates.Repeat),
                        nameof(PolarCoordinates.Mirror),
                        nameof(PolarCoordinates.EdgeMode),
                        nameof(PolarCoordinates.ClipToBounds),
                    }
                )
            );
            Assert.That(effect.Notes, Does.Contain("Amount is a percentage; 0 is identity."));
            Assert.That(direction.EnumValues, Is.EqualTo(Enum.GetNames<PolarCoordinatesDirection>()));
            Assert.That(direction.Default, Is.EqualTo(PolarCoordinatesDirection.RectangularToPolar));
            Assert.That(amount.Default, Is.EqualTo(100f));
            Assert.That(amount.Range, Is.EqualTo(new RangeDescriptor(0, 100)));
            Assert.That(amount.Animatable, Is.True);
            Assert.That(amount.Unit, Is.EqualTo("percent"));
            Assert.That(innerRadius.Default, Is.EqualTo(0f));
            Assert.That(innerRadius.Animatable, Is.True);
            Assert.That(innerRadius.Unit, Is.Null);
            Assert.That(scale.Default, Is.EqualTo(100f));
            Assert.That(scale.Animatable, Is.True);
            Assert.That(scale.Unit, Is.EqualTo("percent"));
            Assert.That(angle.Default, Is.EqualTo(0f));
            Assert.That(angle.Range, Is.Null);
            Assert.That(angle.Animatable, Is.True);
            Assert.That(angle.Unit, Is.EqualTo("degrees"));
            Assert.That(swirl.Default, Is.EqualTo(0f));
            Assert.That(swirl.Range, Is.Null);
            Assert.That(swirl.Animatable, Is.True);
            Assert.That(swirl.Unit, Is.EqualTo("degrees"));
            Assert.That(sweepAngle.Default, Is.EqualTo(360f));
            Assert.That(sweepAngle.Range, Is.EqualTo(new RangeDescriptor(0, 360)));
            Assert.That(sweepAngle.Animatable, Is.True);
            Assert.That(sweepAngle.Unit, Is.EqualTo("degrees"));
            Assert.That(center.Default, Is.EqualTo(RelativePoint.Center));
            Assert.That(center.Animatable, Is.True);
            Assert.That(invertRadius.Default, Is.EqualTo(false));
            Assert.That(invertRadius.Animatable, Is.True);
            Assert.That(reverseAngle.Default, Is.EqualTo(false));
            Assert.That(reverseAngle.Animatable, Is.True);
            Assert.That(repeat.Default, Is.EqualTo(1f));
            Assert.That(repeat.Animatable, Is.True);
            Assert.That(mirror.Default, Is.EqualTo(false));
            Assert.That(mirror.Animatable, Is.True);
            Assert.That(edgeMode.EnumValues, Is.EqualTo(Enum.GetNames<PolarCoordinatesEdgeMode>()));
            Assert.That(edgeMode.Default, Is.EqualTo(PolarCoordinatesEdgeMode.Transparent));
            Assert.That(clipToBounds.Default, Is.EqualTo(false));
            Assert.That(clipToBounds.Animatable, Is.True);
        });
    }

    [Test]
    public void Vignette_IsListedWithItsFiveAnimatedProperties()
    {
        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(Vignette));
        TypeDescriptor descriptor = schema.Types.Single(type => type.Type == typeof(Vignette).FullName);
        PropertyDescriptor amount = descriptor.Properties.Single(property => property.Name == nameof(Vignette.Amount));
        EffectSummary summary = generator.ListEffects().Single(effect => effect.Name == nameof(Vignette));
        string[] properties =
        [
            nameof(Vignette.Amount),
            nameof(Vignette.Midpoint),
            nameof(Vignette.Roundness),
            nameof(Vignette.Feather),
            nameof(Vignette.Center),
        ];

        Assert.Multiple(() =>
        {
            Assert.That(summary.PropertyNames, Is.EquivalentTo(properties));
            Assert.That(summary.IntentTags, Is.SupersetOf(new[] { "vignette", "darken", "edges", "grading" }));
            Assert.That(summary.Notes, Has.Some.Contains("Negative values lighten the edges"));
            Assert.That(descriptor.Properties.Select(property => property.Name), Is.EquivalentTo(properties));
            Assert.That(amount.Default, Is.EqualTo(50f));
            Assert.That(amount.Range, Is.EqualTo(new RangeDescriptor(-100, 100)));
            foreach (PropertyDescriptor property in descriptor.Properties)
            {
                Assert.That(property.Animatable, Is.True, property.Name);
                Assert.That(property.SupportsExpression, Is.True, property.Name);
            }
        });
    }

    [Test]
    public void FadeEffect_IsDiscoveredWithItsFadesAndCurve()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(typeFilter: nameof(FadeEffect));
        TypeDescriptor descriptor = schema.Types.Single(type => type.Type == typeof(FadeEffect).FullName);
        PropertyDescriptor Property(string name) => descriptor.Properties.Single(property => property.Name == name);

        Assert.Multiple(() =>
        {
            Assert.That(descriptor.Category, Is.EqualTo(KnownLibraryItemFormats.AudioEffect));
            Assert.That(
                descriptor.Properties.Select(property => property.Name),
                Is.EquivalentTo(
                    new[] { nameof(FadeEffect.FadeIn), nameof(FadeEffect.FadeOut), nameof(FadeEffect.Curve) }
                )
            );
            Assert.That(Property(nameof(FadeEffect.FadeIn)).ValueType, Is.EqualTo(typeof(MediaTime).FullName));
            Assert.That(Property(nameof(FadeEffect.FadeIn)).Default, Is.EqualTo("00:00:00"));
            Assert.That(Property(nameof(FadeEffect.FadeOut)).ValueType, Is.EqualTo(typeof(MediaTime).FullName));
            Assert.That(Property(nameof(FadeEffect.FadeOut)).Default, Is.EqualTo("00:00:00"));
            Assert.That(Property(nameof(FadeEffect.Curve)).ValueType, Is.EqualTo(typeof(FadeCurve).FullName));
            Assert.That(Property(nameof(FadeEffect.Curve)).Default, Is.EqualTo(FadeCurve.Linear));
            Assert.That(Property(nameof(FadeEffect.Curve)).EnumValues, Is.EqualTo(Enum.GetNames<FadeCurve>()));
            Assert.That(
                descriptor.Properties,
                Has.All.Matches<PropertyDescriptor>(property => property.SupportsExpression)
            );
        });
    }

    [Test]
    public void LensChromaticAberration_IsListedWithItsAnimatedProperties()
    {
        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(LensChromaticAberration));
        TypeDescriptor descriptor = schema.Types.Single(type => type.Type == typeof(LensChromaticAberration).FullName);
        PropertyDescriptor amount = descriptor.Properties.Single(property =>
            property.Name == nameof(LensChromaticAberration.Amount)
        );
        PropertyDescriptor center = descriptor.Properties.Single(property =>
            property.Name == nameof(LensChromaticAberration.Center)
        );
        PropertyDescriptor repeatEdgePixels = descriptor.Properties.Single(property =>
            property.Name == nameof(LensChromaticAberration.RepeatEdgePixels)
        );
        EffectSummary summary = generator
            .ListEffects(intent: "lens")
            .Single(effect => effect.Name == nameof(LensChromaticAberration));
        string[] properties =
        [
            nameof(LensChromaticAberration.Amount),
            nameof(LensChromaticAberration.Center),
            nameof(LensChromaticAberration.RepeatEdgePixels),
        ];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.PropertyNames, Is.EquivalentTo(properties));
            Assert.That(summary.IntentTags, Is.SupersetOf(new[] { "chromatic", "aberration", "lens", "stylize" }));
            Assert.That(summary.Notes, Has.Some.Contains("percentage change in scale"));
            Assert.That(summary.Notes, Has.Some.Contains("relative to the input bounds"));
            Assert.That(summary.Notes, Has.Some.Contains("RepeatEdgePixels (default true)"));
            Assert.That(descriptor.Properties.Select(property => property.Name), Is.EquivalentTo(properties));
            Assert.That(amount.Default, Is.EqualTo(1f));
            Assert.That(amount.Range, Is.EqualTo(new RangeDescriptor(-10, 10)));
            Assert.That(amount.Unit, Is.EqualTo("percent"));
            Assert.That(center.Default, Is.EqualTo(RelativePoint.Center));
            Assert.That(repeatEdgePixels.Default, Is.EqualTo(true));
            foreach (PropertyDescriptor property in descriptor.Properties)
            {
                Assert.That(property.Animatable, Is.True, property.Name);
                Assert.That(property.SupportsExpression, Is.True, property.Name);
            }
        }
    }

    [Test]
    public void Echo_IsListedWithItsTemporalSettings()
    {
        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(Echo));
        TypeDescriptor descriptor = schema.Types.Single(type => type.Type == typeof(Echo).FullName);
        EffectSummary summary = generator.ListEffects(intent: "trail").Single(effect => effect.Name == nameof(Echo));
        string[] animatedProperties = [nameof(Echo.Interval), nameof(Echo.StartingIntensity), nameof(Echo.Decay)];
        string[] properties = [.. animatedProperties, nameof(Echo.Count), nameof(Echo.BlendMode)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.PropertyNames, Is.EquivalentTo(properties));
            Assert.That(summary.IntentTags, Is.SupersetOf(new[] { "echo", "trail", "temporal", "motion", "ghost" }));
            Assert.That(summary.Notes, Has.Some.Contains("Negative values sample earlier times"));
            Assert.That(summary.Notes, Has.Some.Contains("rendering time and memory"));
            Assert.That(descriptor.Properties.Select(property => property.Name), Is.EquivalentTo(properties));
            Assert.That(Property(nameof(Echo.Interval)).Default, Is.EqualTo(-0.1f));
            Assert.That(Property(nameof(Echo.Interval)).Range, Is.EqualTo(new RangeDescriptor(-60, 60)));
            Assert.That(Property(nameof(Echo.Count)).Default, Is.EqualTo(4));
            Assert.That(Property(nameof(Echo.Count)).Range, Is.EqualTo(new RangeDescriptor(1, 64)));
            Assert.That(Property(nameof(Echo.StartingIntensity)).Default, Is.EqualTo(100f));
            Assert.That(Property(nameof(Echo.StartingIntensity)).Unit, Is.EqualTo("percent"));
            Assert.That(Property(nameof(Echo.Decay)).Default, Is.EqualTo(70f));
            Assert.That(Property(nameof(Echo.Decay)).Unit, Is.EqualTo("percent"));
            Assert.That(Property(nameof(Echo.BlendMode)).Default, Is.EqualTo(EchoBlendMode.Add));
            Assert.That(
                Property(nameof(Echo.BlendMode)).EnumValues,
                Is.EqualTo(new[] { nameof(EchoBlendMode.NewestOnTop), nameof(EchoBlendMode.Add) })
            );
            Assert.That(
                descriptor.Properties.Where(property => property.Animatable).Select(property => property.Name),
                Is.EquivalentTo(animatedProperties)
            );
            Assert.That(
                descriptor.Properties,
                Has.All.Matches<PropertyDescriptor>(property => property is { SupportsExpression: true })
            );
        }

        PropertyDescriptor Property(string name) => descriptor.Properties.Single(property => property.Name == name);
    }

    [Test]
    public void SteppedMotion_IsTaggedAsPosterizeTimeAndSaysWhichEffectsStep()
    {
        var generator = new SchemaGenerator(_library);
        EffectSummary summary = generator.ListEffects().Single(effect => effect.Name == nameof(SteppedMotion));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                summary.IntentTags,
                Is.SupersetOf(new[] { "posterize", "time", "stepped", "frame-hold", "stop-motion", "choppy" })
            );
            Assert.That(summary.Notes, Has.Some.Contains("Posterize Time"));
            Assert.That(
                summary.Notes.Any(note =>
                    note.Contains("effects before it in the effect list", StringComparison.Ordinal)
                    && note.Contains("Effects after it", StringComparison.Ordinal)
                    && note.Contains("stay smooth", StringComparison.Ordinal)
                ),
                Is.True
            );
        }
    }

    [Test]
    public void Puppet_IsListedWithNotesOnItsPins()
    {
        var generator = new SchemaGenerator(_library);
        EffectSummary summary = generator.ListEffects().Single(effect => effect.Name == nameof(Puppet));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.IntentTags, Is.SupersetOf(new[] { "puppet", "pin", "bend", "deform" }));
            Assert.That(
                summary.Notes.Any(note =>
                    note.Contains(nameof(PuppetPin), StringComparison.Ordinal)
                    && note.Contains(nameof(PuppetPin.RestPosition), StringComparison.Ordinal)
                    && note.Contains("keyframe Position", StringComparison.Ordinal)
                    && note.Contains("normalized to the effect's input bounds", StringComparison.Ordinal)
                ),
                Is.True
            );
            Assert.That(summary.Notes, Has.Some.Contains("over a transparent part of the input is ignored"));
            Assert.That(summary.Notes, Has.Some.Contains("at least two pins are needed to rotate or bend"));
        }
    }

    [Test]
    public void CornerPin_IsListedWithNotesOnItsCoordinatesAndValidQuads()
    {
        var generator = new SchemaGenerator(_library);
        EffectSummary summary = generator.ListEffects().Single(effect => effect.Name == nameof(CornerPin));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                summary.IntentTags,
                Is.SupersetOf(
                    new[] { "distort", "perspective", "corner-pin", "quad", "warp", "tracking", "homography" }
                )
            );
            Assert.That(
                summary.PropertyNames,
                Is.SupersetOf(
                    new[]
                    {
                        nameof(CornerPin.TopLeft),
                        nameof(CornerPin.TopRight),
                        nameof(CornerPin.BottomRight),
                        nameof(CornerPin.BottomLeft),
                    }
                )
            );
            Assert.That(
                summary.Notes,
                Has.Some.Contains(nameof(RelativePoint)).And.Contains("percentages").And.Contains("absolute pixels")
            );
            Assert.That(summary.Notes, Has.Some.Contains("non-convex").And.Contains("empty output"));
        }
    }

    [Test]
    public void CornerPin_recipe_warps_the_picture()
    {
        var generator = new SchemaGenerator(_library);
        EffectRecipe recipe = generator.GetEffectRecipe("effect-corner-pin");
        var effect = (CornerPin)
            CoreSerializer.DeserializeFromJsonObject(
                FindRequiredEffectObject(recipe.Patch, typeof(CornerPin)),
                typeof(CornerPin)
            );
        var bounds = new Rect(0, 0, 100, 80);
        using RenderTarget source = RenderTarget.Create(100, 80)!;
        source.Value.Canvas.Clear(SKColors.White);
        using var targets = new EffectTargets { new EffectTarget(source, bounds) };
        using var context = new FilterEffectContext(bounds);
        using var resource = effect.ToResource(CompositionContext.Default);
        context.Apply(resource);
        using var builder = new SKImageFilterBuilder();
        using var executor = new FilterEffectExecutor(
            targets,
            builder,
            RenderIntent.Preview,
            RenderRequestPurpose.Auxiliary,
            drawableBrushMaterializer: null
        );
        executor.Apply(context);
        executor.Flush(false);

        EffectTarget warped = targets.Single();
        using Bitmap snapshot = warped.RenderTarget!.Snapshot();
        using Bitmap alpha = snapshot.Convert(BitmapColorType.Alpha8);
        Assert.That(warped.Bounds.Top, Is.GreaterThan(0));
        Assert.That(alpha.GetPixelSpan()[0], Is.Zero);
        Assert.That(alpha.GetPixelSpan()[alpha.Height / 2 * alpha.RowBytes + alpha.Width / 2], Is.GreaterThan(200));
    }

    [Test]
    public void MeshWarp_and_Puppet_recipes_deform_the_picture()
    {
        var generator = new SchemaGenerator(_library);
        var meshWarp = (MeshWarp)
            CoreSerializer.DeserializeFromJsonObject(
                FindRequiredEffectObject(generator.GetEffectRecipe("effect-mesh-warp").Patch, typeof(MeshWarp)),
                typeof(MeshWarp)
            );
        var puppet = (Puppet)
            CoreSerializer.DeserializeFromJsonObject(
                FindRequiredEffectObject(generator.GetEffectRecipe("effect-puppet").Patch, typeof(Puppet)),
                typeof(Puppet)
            );

        // Each effect passes its input through with an identity mesh or with every pin at its rest position.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meshWarp.Strength.Value, Is.Not.Zero);
            Assert.That(meshWarp.Mesh.Value.IsIdentity(), Is.False);
            Assert.That(puppet.Pins, Has.Count.GreaterThanOrEqualTo(2));
            Assert.That(
                puppet.Pins.Select(pin => pin.RestPosition.Value),
                Has.All.Matches<Point>(rest => rest.X is >= 0 and <= 1 && rest.Y is >= 0 and <= 1)
            );
            Assert.That(puppet.Pins.Where(pin => pin.Position.Value != pin.RestPosition.Value), Is.Not.Empty);
        }
    }

    [Test]
    public void Base_fields_exclude_non_serialized_scalars_but_keep_explicit_lists()
    {
        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(TextBlock));

        TypeDescriptor textBlock = schema.Types.Single(type => type.Type == typeof(TextBlock).FullName);

        Assert.That(
            textBlock.BaseFields.Select(field => field.Name),
            Does.Not.Contain(nameof(Hierarchical.HierarchicalParent))
        );
    }

    [Test]
    public void Schema_contains_builtin_parameters_and_fake_extension_type()
    {
        _library.Register<FakeExtensionDrawable>("Fake.Extension.Drawable", "Fake Extension");

        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate();

        TypeDescriptor textBlock = schema.Types.Single(type => type.Type == typeof(TextBlock).FullName);
        PropertyDescriptor size = textBlock.Properties.Single(property => property.Name == nameof(TextBlock.Size));
        PropertyDescriptor blendMode = textBlock.Properties.Single(property =>
            property.Name == nameof(TextBlock.BlendMode)
        );
        PropertyDescriptor fontWeight = textBlock.Properties.Single(property =>
            property.Name == nameof(TextBlock.FontWeight)
        );
        TypeDescriptor linearGradient = schema.Types.Single(type => type.Type == typeof(LinearGradientBrush).FullName);
        PropertyDescriptor gradientStops = linearGradient.Properties.Single(property =>
            property.Name == nameof(GradientBrush.GradientStops)
        );
        TypeDescriptor filterGroup = schema.Types.Single(type => type.Type == typeof(FilterEffectGroup).FullName);
        PropertyDescriptor effectChildren = filterGroup.Properties.Single(property =>
            property.Name == nameof(FilterEffectGroup.Children)
        );
        TypeDescriptor audioEffectGroup = schema.Types.Single(type => type.Type == typeof(AudioEffectGroup).FullName);
        PropertyDescriptor audioEffectChildren = audioEffectGroup.Properties.Single(property =>
            property.Name == nameof(AudioEffectGroup.Children)
        );
        TypeDescriptor transformGroup = schema.Types.Single(type => type.Type == typeof(TransformGroup).FullName);
        PropertyDescriptor transformChildren = transformGroup.Properties.Single(property =>
            property.Name == nameof(TransformGroup.Children)
        );
        TypeDescriptor rectGeometry = schema.Types.Single(type => type.Type == typeof(RectGeometry).FullName);
        TypeDescriptor pen = schema.Types.Single(type => type.Type == typeof(Pen).FullName);
        TypeDescriptor gradientStop = schema.Types.Single(type => type.Type == typeof(GradientStop).FullName);
        PropertyDescriptor gradientStopColor = gradientStop.Properties.Single(property =>
            property.Name == nameof(GradientStop.Color)
        );
        PropertyDescriptor penBrush = pen.Properties.Single(property => property.Name == nameof(Pen.Brush));
        TypeDescriptor linearEasing = schema.Types.Single(type => type.Type == typeof(LinearEasing).FullName);
        TypeDescriptor nodeGraphDrawable = schema.Types.Single(type => type.Type == typeof(NodeGraphDrawable).FullName);
        TypeDescriptor nodeGraphFilterEffect = schema.Types.Single(type =>
            type.Type == typeof(NodeGraphFilterEffect).FullName
        );
        TypeDescriptor graphModel = schema.Types.Single(type => type.Type == typeof(GraphModel).FullName);
        TypeDescriptor fake = schema.Types.Single(type => type.Type == typeof(FakeExtensionDrawable).FullName);
        string emptySceneExample = schema
            .Examples.Single(example => example.Name == "create-empty-scene-kinetic-ribbon-title")
            .Patch.ToJsonString();
        string brushEffectExample = schema
            .Examples.Single(example => example.Name == "apply-gradient-fill-and-effect-chain")
            .Patch.ToJsonString();
        string newAnimatedTextExample = schema
            .Examples.Single(example => example.Name == "insert-new-animated-text-keyframes")
            .Patch.ToJsonString();
        string geometryShapeExample = schema
            .Examples.Single(example => example.Name == "insert-new-geometry-shape-path")
            .Patch.ToJsonString();
        string cameraRigExample = schema
            .Examples.Single(example => example.Name == "insert-camera-rig-push-in")
            .Patch.ToJsonString();
        string cameraPortalExample = schema
            .Examples.Single(example => example.Name == "insert-camera-rig-portal")
            .Patch.ToJsonString();
        IReadOnlyList<DeclarativeExampleSummary> cameraExampleSummaries = generator.ListExamples(
            typeFilter: nameof(DrawableGroup)
        );
        TypeDescriptor portal = schema.Types.Single(type => type.Type == typeof(PortalObject).FullName);
        PropertyDescriptor portalCount = portal.Properties.Single(property =>
            property.Name == nameof(PortalObject.Count)
        );
        PropertyDescriptor portalClear = portal.Properties.Single(property =>
            property.Name == nameof(PortalObject.Clear)
        );
        IReadOnlyList<DeclarativeExampleSummary> geometryExampleSummaries = generator.ListExamples(
            typeFilter: "GeometryShape"
        );
        CapabilitySchema audioSchema = generator.Generate(categoryFilter: "AudioEffect");
        CapabilitySchema brushSchema = generator.Generate(categoryFilter: "Brush");
        CapabilitySchema textBlockSchema = generator.Generate(typeFilter: nameof(TextBlock));
        CapabilitySchema freshTextBlockSchema = generator.Generate(typeFilter: nameof(TextBlock));
        CapabilitySchema compactVisualEffectSchema = generator.Generate(
            categoryFilter: "visualEffect",
            includeProperties: false,
            includeExamples: false
        );
        IReadOnlyList<DeclarativeExample> fillExamples = generator.GenerateExamples(categoryFilter: "fill");
        IReadOnlyList<DeclarativeExample> motionExamples = generator.GenerateExamples(categoryFilter: "motion");
        IReadOnlyList<DeclarativeExampleSummary> exampleSummaries = generator.ListExamples(
            typeFilter: nameof(TextBlock)
        );
        IReadOnlyList<DeclarativeExample> namedExamples = generator.GenerateExamples(
            nameFilter: "create-empty-scene-orbital-radar-map"
        );
        textBlockSchema.Examples.Single(example => example.Name == "create-empty-scene-kinetic-ribbon-title").Patch[
            "Duration"
        ] = "00:00:01";

        Assert.Multiple(() =>
        {
            Assert.That(schema.SchemaVersion, Is.EqualTo(Beutl.AgentToolkit.Common.SchemaVersion.Current));
            Assert.That(textBlock.BaseFields.Any(field => field.Name == nameof(CoreObject.Id)), Is.True);
            Assert.That(size.ValueType, Is.EqualTo(typeof(float).FullName));
            Assert.That(size.Range, Is.Not.Null);
            Assert.That(size.Default, Is.EqualTo(72f));
            Assert.That(size.Animatable, Is.True);
            Assert.That(blendMode.ValueType, Is.EqualTo(typeof(BlendMode).FullName));
            Assert.That(blendMode.EnumValues, Does.Contain(nameof(BlendMode.SrcOver)));
            Assert.That(blendMode.EnumValues, Does.Contain(nameof(BlendMode.Plus)));
            Assert.That(fontWeight.ValueType, Is.EqualTo(typeof(FontWeight).FullName));
            Assert.That(fontWeight.EnumValues, Does.Contain(nameof(FontWeight.Regular)));
            Assert.That(fontWeight.EnumValues, Does.Contain(nameof(FontWeight.Bold)));
            Assert.That(linearGradient.Category, Is.EqualTo(KnownLibraryItemFormats.Brush));
            Assert.That(gradientStops.ElementType, Is.EqualTo(typeof(GradientStop).FullName));
            Assert.That(effectChildren.ElementType, Is.EqualTo(typeof(FilterEffect).FullName));
            Assert.That(audioEffectGroup.Category, Is.EqualTo(KnownLibraryItemFormats.AudioEffect));
            Assert.That(audioEffectChildren.ElementType, Is.EqualTo(typeof(AudioEffect).FullName));
            Assert.That(transformGroup.Category, Is.EqualTo(KnownLibraryItemFormats.Transform));
            Assert.That(transformChildren.ElementType, Is.EqualTo(typeof(Transform).FullName));
            Assert.That(rectGeometry.Category, Is.EqualTo(KnownLibraryItemFormats.Geometry));
            Assert.That(pen.Category, Is.EqualTo(KnownLibraryItemFormats.Pen));
            Assert.That(gradientStopColor.Converter, Does.Contain("ColorJsonConverter"));
            Assert.That(gradientStopColor.UsageHint, Does.Contain("#ffffb34d"));
            Assert.That(gradientStopColor.UsageHint, Does.Contain("Amber"));
            Assert.That(penBrush.UsageHint, Does.Contain("$type"));
            Assert.That(penBrush.UsageHint, Does.Contain("get_schema"));
            Assert.That(linearEasing.Category, Is.EqualTo(KnownLibraryItemFormats.Easing));
            Assert.That(nodeGraphDrawable.Category, Is.EqualTo(KnownLibraryItemFormats.Drawable));
            Assert.That(nodeGraphFilterEffect.Category, Is.EqualTo(KnownLibraryItemFormats.FilterEffect));
            Assert.That(graphModel.Category, Is.EqualTo(KnownLibraryItemFormats.EngineObject));
            Assert.That(fake.Category, Is.EqualTo("Fake.Extension.Drawable"));
            Assert.That(
                fake.Properties.Single(property => property.Name == nameof(FakeExtensionDrawable.Amount)).Range,
                Is.Not.Null
            );
            Assert.That(
                schema
                    .Examples.Single(example => example.Name == "animate-float-property-keyframes")
                    .Patch.ToJsonString(),
                Does.Contain("KeyFrames")
            );
            Assert.That(
                schema
                    .Examples.Single(example => example.Name == "animate-float-property-keyframes")
                    .Patch.ToJsonString(),
                Does.Contain("KeyFrameAnimation")
            );
            Assert.That(newAnimatedTextExample, Does.Contain("TextBlock"));
            Assert.That(newAnimatedTextExample, Does.Contain("KeyFrameAnimation"));
            Assert.That(newAnimatedTextExample, Does.Contain("UseGlobalClock"));
            Assert.That(emptySceneExample, Does.Contain("TextBlock"));
            Assert.That(emptySceneExample, Does.Contain("Beutl motion"));
            Assert.That(emptySceneExample, Does.Contain("LinearGradientBrush"));
            Assert.That(emptySceneExample, Does.Contain("FilterEffectGroup"));
            Assert.That(brushEffectExample, Does.Contain("LinearGradientBrush"));
            Assert.That(brushEffectExample, Does.Contain("GradientStops"));
            Assert.That(brushEffectExample, Does.Contain("FilterEffect"));
            Assert.That(brushEffectExample, Does.Contain("Blur"));
            Assert.That(geometryShapeExample, Does.Contain("GeometryShape"));
            Assert.That(geometryShapeExample, Does.Contain("PathGeometry"));
            Assert.That(geometryShapeExample, Does.Contain("PathFigure"));
            Assert.That(geometryShapeExample, Does.Contain("LineSegment"));
            Assert.That(geometryShapeExample, Does.Contain("Figures"));
            Assert.That(geometryShapeExample, Does.Contain("Segments"));
            Assert.That(
                geometryExampleSummaries.Select(example => example.Name),
                Does.Contain("insert-new-geometry-shape-path")
            );
            Assert.That(cameraRigExample, Does.Contain("DrawableGroup"));
            Assert.That(cameraRigExample, Does.Contain("PortalObject"));
            Assert.That(cameraRigExample, Does.Contain("[role:camera-rig]"));
            Assert.That(cameraRigExample, Does.Contain("ScaleTransform"));
            Assert.That(cameraRigExample, Does.Contain("TranslateTransform"));
            Assert.That(cameraRigExample, Does.Contain("KeyFrameAnimation"));
            Assert.That(
                cameraExampleSummaries.Select(example => example.Name),
                Does.Contain("insert-camera-rig-push-in")
            );
            Assert.That(
                cameraExampleSummaries.Select(example => example.Name),
                Does.Contain("insert-camera-rig-portal")
            );
            Assert.That(cameraPortalExample, Does.Contain("PortalObject"));
            Assert.That(cameraPortalExample, Does.Contain("\"Count\":2"));
            Assert.That(cameraPortalExample, Does.Contain("DrawableGroup"));
            Assert.That(cameraPortalExample, Does.Contain("KeyFrameAnimation"));
            Assert.That(portalCount.UsageHint, Does.Contain("ZIndex"));
            Assert.That(portalCount.UsageHint, Does.Contain("insert-camera-rig-portal"));
            Assert.That(portalClear.UsageHint, Does.Contain("flow"));
            Assert.That(audioSchema.Types.Any(type => type.Type == typeof(DelayEffect).FullName), Is.True);
            Assert.That(audioSchema.Examples, Is.Empty);
            Assert.That(
                brushSchema.Examples.Select(example => example.Name),
                Does.Contain("create-empty-scene-kinetic-ribbon-title")
            );
            Assert.That(
                brushSchema.Examples.Select(example => example.Name),
                Does.Contain("create-empty-scene-orbital-radar-map")
            );
            Assert.That(
                brushSchema.Examples.Select(example => example.Name),
                Does.Contain("create-empty-scene-split-screen-type-system")
            );
            Assert.That(
                brushSchema.Examples.Select(example => example.Name),
                Does.Contain("apply-gradient-fill-and-effect-chain")
            );
            Assert.That(
                textBlockSchema.Examples.Select(example => example.Name),
                Does.Contain("create-empty-scene-kinetic-ribbon-title")
            );
            Assert.That(
                textBlockSchema.Examples.Select(example => example.Name),
                Does.Contain("create-empty-scene-orbital-radar-map")
            );
            Assert.That(
                textBlockSchema.Examples.Select(example => example.Name),
                Does.Contain("create-empty-scene-split-screen-type-system")
            );
            Assert.That(
                textBlockSchema.Examples.Select(example => example.Name),
                Does.Contain("insert-new-animated-text-keyframes")
            );
            Assert.That(
                freshTextBlockSchema
                    .Examples.Single(example => example.Name == "create-empty-scene-kinetic-ribbon-title")
                    .Patch["Duration"]!.GetValue<string>(),
                Is.EqualTo("00:00:08")
            );
            Assert.That(
                compactVisualEffectSchema.Types.Any(type => type.Type == typeof(FilterEffectGroup).FullName),
                Is.True
            );
            Assert.That(compactVisualEffectSchema.Types.All(type => type.Properties.Count == 0), Is.True);
            Assert.That(compactVisualEffectSchema.Examples, Is.Empty);
            Assert.That(
                fillExamples.Select(example => example.Name),
                Does.Contain("create-empty-scene-orbital-radar-map")
            );
            Assert.That(
                fillExamples.Select(example => example.Name),
                Does.Contain("create-empty-scene-split-screen-type-system")
            );
            Assert.That(
                fillExamples.Select(example => example.Name),
                Does.Contain("apply-gradient-fill-and-effect-chain")
            );
            Assert.That(
                motionExamples.Select(example => example.Name),
                Does.Contain("create-empty-scene-liquid-gradient-system")
            );
            Assert.That(
                motionExamples.Select(example => example.Name),
                Does.Contain("create-empty-scene-data-bar-dashboard")
            );
            Assert.That(
                motionExamples.Select(example => example.Name),
                Does.Contain("create-empty-scene-glitch-cutout-collage")
            );
            Assert.That(
                exampleSummaries.Count(example => example.Tags.Contains("empty-scene")),
                Is.GreaterThanOrEqualTo(3)
            );
            Assert.That(
                exampleSummaries.Single(example => example.Name == "create-empty-scene-orbital-radar-map").Tags,
                Does.Contain("orbital")
            );
            Assert.That(namedExamples, Has.Count.EqualTo(1));
            Assert.That(namedExamples.Single().Patch.ToJsonString(), Does.Contain("Orbit map"));
        });
    }

    [Test]
    public void Camera_rig_push_in_example_applies_through_merge_patch_and_reconciler()
    {
        Scene scene = TestWorkspace.CreateScene("camera-same-element-flow");
        scene.Duration.Value = MediaTime.FromSeconds(8);
        using var session = new AgentToolkitTestSession(scene);

        DeclarativeExample example = new SchemaGenerator(_library)
            .GenerateExamples(nameFilter: "insert-camera-rig-push-in")
            .Single();
        JsonObject current = session.Documents.Read(scene);
        JsonObject desired = (JsonObject)MergePatchApplier.Apply(current, example.Patch)!;

        new Reconciler(TestFonts.Manager).Apply(session, desired);

        Element rigElement = scene.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(rigElement.Objects, Has.Count.EqualTo(3));
            Assert.That(rigElement.Objects[0], Is.InstanceOf<TextBlock>());
            Assert.That(rigElement.Objects[1], Is.InstanceOf<PortalObject>());
            var portal = (PortalObject)rigElement.Objects[1];
            Assert.That(portal.Count.Value, Is.EqualTo(0));
            Assert.That(portal.Clear.Value, Is.False);
            Assert.That(rigElement.Objects[2], Is.InstanceOf<DrawableGroup>());
            var group = (DrawableGroup)rigElement.Objects[2];
            Assert.That(group.Children, Is.Empty);
            var transformGroup = (TransformGroup)group.Transform.Value!;
            Assert.That(transformGroup.Children.OfType<ScaleTransform>().Count(), Is.EqualTo(1));
            Assert.That(transformGroup.Children.OfType<TranslateTransform>().Count(), Is.EqualTo(1));
        });
    }

    [Test]
    public void Camera_rig_portal_example_applies_through_merge_patch_and_reconciler()
    {
        Scene scene = TestWorkspace.CreateScene("camera-portal");
        scene.Duration.Value = MediaTime.FromSeconds(8);
        using var session = new AgentToolkitTestSession(scene);

        DeclarativeExample example = new SchemaGenerator(_library)
            .GenerateExamples(nameFilter: "insert-camera-rig-portal")
            .Single();
        JsonObject current = session.Documents.Read(scene);
        JsonObject desired = (JsonObject)MergePatchApplier.Apply(current, example.Patch)!;

        new Reconciler(TestFonts.Manager).Apply(session, desired);

        Assert.That(scene.Children, Has.Count.EqualTo(3));
        Element rigElement = scene.Children.Single(element => element.ZIndex.Value == 10);
        Element plateElement = scene.Children.Single(element => element.ZIndex.Value == 11);
        Element titleElement = scene.Children.Single(element => element.ZIndex.Value == 12);
        Assert.Multiple(() =>
        {
            Assert.That(rigElement.Objects, Has.Count.EqualTo(2));
            Assert.That(rigElement.Objects[0], Is.InstanceOf<PortalObject>());
            Assert.That(((PortalObject)rigElement.Objects[0]).Count.Value, Is.EqualTo(2));
            Assert.That(rigElement.Objects[1], Is.InstanceOf<DrawableGroup>());
            Assert.That(((DrawableGroup)rigElement.Objects[1]).Children, Is.Empty);
            Assert.That(plateElement.Objects.Single(), Is.InstanceOf<RectShape>());
            Assert.That(titleElement.Objects.Single(), Is.InstanceOf<TextBlock>());
        });
    }

    [Test]
    public void Scene3D_cube_and_lights_example_applies_through_merge_patch_and_reconciler()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-cube-and-lights");
        scene.Duration.Value = MediaTime.FromSeconds(8);
        using var session = new AgentToolkitTestSession(scene);

        DeclarativeExample example = new SchemaGenerator(_library)
            .GenerateExamples(nameFilter: "insert-scene3d-cube-and-lights")
            .Single();
        JsonObject current = session.Documents.Read(scene);
        JsonObject desired = (JsonObject)MergePatchApplier.Apply(current, example.Patch)!;

        new Reconciler(TestFonts.Manager).Apply(session, desired);

        Assert.That(scene.Children, Has.Count.EqualTo(4));
        Element sceneElement = scene.Children.Single(element => element.ZIndex.Value == 10);
        Element cubeElement = scene.Children.Single(element => element.ZIndex.Value == 11);
        Element keyLightElement = scene.Children.Single(element => element.ZIndex.Value == 12);
        Element fillLightElement = scene.Children.Single(element => element.ZIndex.Value == 13);
        Assert.Multiple(() =>
        {
            Assert.That(sceneElement.Objects, Has.Count.EqualTo(2));
            Assert.That(sceneElement.Objects[0], Is.InstanceOf<PortalObject>());
            Assert.That(((PortalObject)sceneElement.Objects[0]).Count.Value, Is.EqualTo(3));
            Assert.That(sceneElement.Objects[1], Is.InstanceOf<Scene3D>());
            var scene3D = (Scene3D)sceneElement.Objects[1];
            Assert.That(scene3D.Camera.Value, Is.InstanceOf<PerspectiveCamera>());
            Assert.That(scene3D.Objects, Is.Empty);
            Assert.That(scene3D.Lights, Is.Empty);
            Assert.That(cubeElement.Objects.Single(), Is.InstanceOf<Cube3D>());
            Assert.That(keyLightElement.Objects.Single(), Is.InstanceOf<DirectionalLight3D>());
            Assert.That(fillLightElement.Objects.Single(), Is.InstanceOf<PointLight3D>());
        });
    }

    [Test]
    public void Scene3D_camera_keyframes_example_applies_through_merge_patch_and_reconciler()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-camera-keyframes");
        scene.Duration.Value = MediaTime.FromSeconds(8);
        var element = new Element { Length = { Value = MediaTime.FromSeconds(8) }, ZIndex = { Value = 10 } };
        var scene3D = new Scene3D();
        element.AddObject(scene3D);
        scene.Children.Add(element);
        using var session = new AgentToolkitTestSession(scene);

        JsonObject patch = new SchemaGenerator(_library)
            .GenerateExamples(nameFilter: "animate-scene3d-camera-keyframes")
            .Single()
            .Patch;
        patch["Elements"]![0]![nameof(CoreObject.Id)] = element.Id.Value.ToString();
        patch["Elements"]![0]![nameof(Element.Objects)]![0]![nameof(CoreObject.Id)] = scene3D.Id.Value.ToString();

        JsonObject desired = (JsonObject)MergePatchApplier.Apply(session.Documents.Read(scene), patch)!;
        new Reconciler(TestFonts.Manager).Apply(session, desired);

        var camera = scene3D.Camera.Value as PerspectiveCamera;
        Assert.Multiple(() =>
        {
            Assert.That(camera, Is.Not.Null);
            Assert.That(camera!.Position.GetKeyFrameAnimation(), Is.InstanceOf<KeyFrameAnimation<Vector3>>());
            Assert.That(
                ((KeyFrameAnimation<Vector3>)camera.Position.GetKeyFrameAnimation()!).KeyFrames,
                Has.Count.EqualTo(3)
            );
            Assert.That(camera.Target.GetKeyFrameAnimation(), Is.InstanceOf<KeyFrameAnimation<Vector3>>());
            Assert.That(
                ((KeyFrameAnimation<Vector3>)camera.Target.GetKeyFrameAnimation()!).KeyFrames,
                Has.Count.EqualTo(2)
            );
            Assert.That(camera.FieldOfView.GetKeyFrameAnimation(), Is.InstanceOf<KeyFrameAnimation<float>>());
            Assert.That(
                ((KeyFrameAnimation<float>)camera.FieldOfView.GetKeyFrameAnimation()!).KeyFrames,
                Has.Count.EqualTo(2)
            );
        });
    }

    [Test]
    public void Swap_3d_material_example_replaces_existing_material_type()
    {
        Scene scene = TestWorkspace.CreateScene("swap-3d-material");
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) } };
        var cube = new Cube3D { Material = { Value = new BasicMaterial() } };
        element.AddObject(cube);
        scene.Children.Add(element);
        using var session = new AgentToolkitTestSession(scene);

        JsonObject patch = new SchemaGenerator(_library)
            .GenerateExamples(nameFilter: "swap-3d-material")
            .Single()
            .Patch;
        patch["Elements"]![0]![nameof(CoreObject.Id)] = element.Id.Value.ToString();
        patch["Elements"]![0]![nameof(Element.Objects)]![0]![nameof(CoreObject.Id)] = cube.Id.Value.ToString();

        JsonObject desired = (JsonObject)MergePatchApplier.Apply(session.Documents.Read(scene), patch)!;
        new Reconciler(TestFonts.Manager).Apply(session, desired);

        Assert.Multiple(() =>
        {
            Assert.That(cube.Material.Value, Is.InstanceOf<PBRMaterial>());
            Assert.That(((PBRMaterial)cube.Material.Value!).Metallic.Value, Is.EqualTo(0.85f).Within(0.001f));
        });
    }

    [Test]
    public void Swap_3d_model_example_applies_source_and_scale_patch()
    {
        Scene scene = TestWorkspace.CreateScene("swap-3d-model");
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) } };
        var model = new Model3D { Scale = { Value = new Vector3(50, 50, 50) } };
        element.AddObject(model);
        scene.Children.Add(element);
        using var session = new AgentToolkitTestSession(scene);

        string objModelPath = Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "triangle.obj");
        File.WriteAllText(
            objModelPath,
            """
            v 0 0 0
            v 1 0 0
            v 0 1 0
            f 1 2 3
            """
        );
        JsonObject patch = new SchemaGenerator(_library).GenerateExamples(nameFilter: "swap-3d-model").Single().Patch;
        patch["Elements"]![0]![nameof(CoreObject.Id)] = element.Id.Value.ToString();
        patch["Elements"]![0]![nameof(Element.Objects)]![0]![nameof(CoreObject.Id)] = model.Id.Value.ToString();
        patch["Elements"]![0]![nameof(Element.Objects)]![0]![nameof(Model3D.Source)] = objModelPath;

        JsonObject desired = (JsonObject)MergePatchApplier.Apply(session.Documents.Read(scene), patch)!;
        new Reconciler(TestFonts.Manager).Apply(session, desired);

        Assert.Multiple(() =>
        {
            Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(100, 100, 100)));
            Assert.That(model.Source.Value?.Uri?.LocalPath, Is.EqualTo(objModelPath));
            Assert.That(model.Children, Is.Not.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void New_model3d_from_a_document_keeps_explicit_scale_and_applies_file_units_otherwise(bool explicitScale)
    {
        Scene scene = TestWorkspace.CreateScene("new-model3d-scale");
        using var session = new AgentToolkitTestSession(scene);
        string objModelPath = Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "triangle.obj");
        File.WriteAllText(objModelPath, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
        var modelJson = new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Model3D)),
            ["Source"] = objModelPath,
        };
        if (explicitScale)
        {
            modelJson[nameof(Model3D.Scale)] = "50,50,50";
        }

        JsonObject desired = session.Documents.Read(scene);
        desired["Elements"] = new JsonArray
        {
            new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                ["Start"] = "00:00:00",
                ["Length"] = "00:00:04",
                ["ZIndex"] = 0,
                ["Objects"] = new JsonArray { modelJson },
            },
        };

        new Reconciler(TestFonts.Manager).Apply(session, desired);

        var model = (Model3D)scene.Children.Single().Objects.Single();
        Assert.That(model.Scale.Value, Is.EqualTo(explicitScale ? new Vector3(50) : new Vector3(100)));
    }

    [Test]
    public void New_fbx_model_with_supplied_children_still_applies_file_units_without_clearing_them()
    {
        Scene scene = TestWorkspace.CreateScene("new-fbx-model-children");
        using var session = new AgentToolkitTestSession(scene);
        string fbxPath = Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "part.fbx");
        File.WriteAllText(
            fbxPath,
            """
            ; FBX 7.4.0 project file
            FBXHeaderExtension:  {
                FBXHeaderVersion: 1003
                FBXVersion: 7400
            }
            GlobalSettings:  {
                Version: 1000
                Properties70:  {
                    P: "UnitScaleFactor", "double", "Number", "",1
                }
            }
            Objects:  {
                Geometry: 1000, "Geometry::Part", "Mesh" {
                    Vertices: *9 { a: 0,0,0,1,0,0,0,1,0 }
                    PolygonVertexIndex: *3 { a: 0,1,-3 }
                    GeometryVersion: 124
                }
                Model: 2000, "Model::Part", "Mesh" { Version: 232 }
            }
            Connections:  {
                C: "OO",2000,0
                C: "OO",1000,2000
            }
            """
        );
        Guid suppliedId = Guid.NewGuid();
        var modelJson = new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Model3D)),
            ["Source"] = fbxPath,
            ["Children"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = suppliedId.ToString(),
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Group3D)),
                    [nameof(CoreObject.Name)] = "Supplied",
                }
            ),
        };
        JsonObject desired = session.Documents.Read(scene);
        desired["Elements"] = new JsonArray
        {
            new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                ["Start"] = "00:00:00",
                ["Length"] = "00:00:04",
                ["ZIndex"] = 0,
                ["Objects"] = new JsonArray { modelJson },
            },
        };

        new Reconciler(TestFonts.Manager).Apply(session, desired);

        var model = (Model3D)scene.Children.Single().Objects.Single();
        Assert.Multiple(() =>
        {
            Assert.That(model.Scale.Value, Is.EqualTo(Vector3.One));
            Assert.That(model.Children.Single().Id.Value, Is.EqualTo(suppliedId));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void New_model3d_with_supplied_children_keeps_default_scale_without_fbx_units(bool withSource)
    {
        Scene scene = TestWorkspace.CreateScene("new-model-children-default-scale");
        using var session = new AgentToolkitTestSession(scene);
        string directory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        string? source = null;
        if (withSource)
        {
            string objPath = Path.Combine(directory, "triangle.obj");
            File.WriteAllText(objPath, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
            source = objPath;
        }

        var modelJson = new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Model3D)),
            ["Children"] = new JsonArray(
                new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Group3D)),
                    [nameof(CoreObject.Name)] = "Supplied",
                }
            ),
        };
        if (source is not null)
        {
            modelJson["Source"] = source;
        }

        JsonObject desired = session.Documents.Read(scene);
        desired["Elements"] = new JsonArray
        {
            new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                ["Start"] = "00:00:00",
                ["Length"] = "00:00:04",
                ["ZIndex"] = 0,
                ["Objects"] = new JsonArray { modelJson },
            },
        };

        new Reconciler(TestFonts.Manager).Apply(session, desired);

        var model = (Model3D)scene.Children.Single().Objects.Single();
        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(100)));
        Assert.That(model.Children.Single().Name.Value, Is.EqualTo("Supplied"));
    }

    [Test]
    public void New_model3d_with_non_array_children_is_rejected_even_when_source_is_valid()
    {
        Scene scene = TestWorkspace.CreateScene("model3d-invalid-children");
        using var session = new AgentToolkitTestSession(scene);

        string objModelPath = Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "valid.obj");
        File.WriteAllText(
            objModelPath,
            """
            v 0 0 0
            v 1 0 0
            v 0 1 0
            f 1 2 3
            """
        );

        JsonObject desired = session.Documents.Read(scene);
        desired["Elements"] = new JsonArray
        {
            new JsonObject
            {
                ["Start"] = "00:00:00",
                ["Length"] = "00:00:04",
                ["ZIndex"] = 0,
                ["Objects"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["$type"] = typeof(Model3D).FullName,
                        ["Source"] = objModelPath,
                        ["Children"] = "invalid",
                    },
                },
            },
        };

        ReconcileException? ex = Assert.Throws<ReconcileException>(() =>
            new Reconciler(TestFonts.Manager).Apply(session, desired)
        );
        Assert.That(ex!.Error.Code, Is.EqualTo(ErrorCode.ValidationRejected));
    }

    [Test]
    public void Scene3D_camera_rig_example_applies_through_merge_patch_and_reconciler()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-camera-rig");
        scene.Duration.Value = MediaTime.FromSeconds(8);
        using var session = new AgentToolkitTestSession(scene);

        DeclarativeExample example = new SchemaGenerator(_library)
            .GenerateExamples(nameFilter: "insert-scene3d-camera-rig")
            .Single();
        JsonObject desired = (JsonObject)MergePatchApplier.Apply(session.Documents.Read(scene), example.Patch)!;

        new Reconciler(TestFonts.Manager).Apply(session, desired);

        Assert.That(scene.Children, Has.Count.EqualTo(4));
        Element rigElement = scene.Children.Single(element => element.ZIndex.Value == 10);
        Element subjectElement = scene.Children.Single(element => element.ZIndex.Value == 11);
        Element cardElement = scene.Children.Single(element => element.ZIndex.Value == 12);
        Element lightElement = scene.Children.Single(element => element.ZIndex.Value == 13);
        var scene3D = (Scene3D)rigElement.Objects[1];
        var camera = (PerspectiveCamera)scene3D.Camera.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(((PortalObject)rigElement.Objects[0]).Count.Value, Is.EqualTo(3));
            Assert.That(camera.Position.GetKeyFrameAnimation(), Is.InstanceOf<KeyFrameAnimation<Vector3>>());
            Assert.That(camera.Target.GetKeyFrameAnimation(), Is.InstanceOf<KeyFrameAnimation<Vector3>>());
            Assert.That(camera.FieldOfView.GetKeyFrameAnimation(), Is.InstanceOf<KeyFrameAnimation<float>>());
            Assert.That(subjectElement.Objects.Single(), Is.InstanceOf<Group3D>());
            Assert.That(cardElement.Objects.OfType<DrawableObject3D>().Count(), Is.EqualTo(1));
            Assert.That(cardElement.Objects.OfType<TextBlock>().Count(), Is.EqualTo(1));
            Assert.That(lightElement.Objects.Single(), Is.InstanceOf<DirectionalLight3D>());
        });
    }

    [Test]
    public void Schema_exposes_quaternion_defaults_hints_validation_and_keyframes()
    {
        _library.Register<FakeQuaternionObject>(KnownLibraryItemFormats.EngineObject, "Fake Quaternion");

        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(FakeQuaternionObject), includeExamples: false);
        PropertyDescriptor orientation = schema
            .Types.Single()
            .Properties.Single(property => property.Name == nameof(FakeQuaternionObject.Orientation));

        Assert.Multiple(() =>
        {
            Assert.That(orientation.ValueType, Is.EqualTo(typeof(Quaternion).FullName));
            Assert.That(orientation.Default, Is.EqualTo("0,0,0,1"));
            Assert.That(orientation.Converter, Does.Contain("QuaternionJsonConverter"));
            Assert.That(orientation.UsageHint, Does.Contain("x,y,z,w"));
            Assert.That(orientation.Animatable, Is.True);
        });

        var target = new FakeQuaternionObject();
        ValidationOutcome zeroRejected = ValidationEvaluator.Evaluate(
            TestFonts.Manager,
            target.Orientation,
            new Quaternion(0, 0, 0, 0),
            options: null
        );
        ValidationOutcome validAccepted = ValidationEvaluator.Evaluate(
            TestFonts.Manager,
            target.Orientation,
            Quaternion.Identity,
            options: null
        );

        Assert.Multiple(() =>
        {
            Assert.That(zeroRejected.Status, Is.EqualTo(ValidationStatus.Rejected));
            Assert.That(zeroRejected.Hint, Does.Contain("0,0,0,1"));
            Assert.That(validAccepted.Status, Is.EqualTo(ValidationStatus.Ok));
        });

        Scene scene = TestWorkspace.CreateScene("quaternion-keyframes");
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) } };
        element.AddObject(target);
        scene.Children.Add(element);
        using var session = new AgentToolkitTestSession(scene);

        var patch = new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    [nameof(Element.Objects)] = new JsonArray(
                        new JsonObject
                        {
                            [nameof(CoreObject.Id)] = target.Id.Value.ToString(),
                            ["Animations"] = new JsonObject
                            {
                                [nameof(FakeQuaternionObject.Orientation)] = new JsonObject
                                {
                                    ["$kf"] = new JsonArray(
                                        new JsonArray(0, "0,0,0,1"),
                                        new JsonArray(2, "0,0.70710677,0,0.70710677", "SineEaseInOut")
                                    ),
                                },
                            },
                        }
                    ),
                }
            ),
        };

        JsonObject desired = (JsonObject)MergePatchApplier.Apply(session.Documents.Read(scene), patch)!;
        new Reconciler(TestFonts.Manager).Apply(session, desired);

        Assert.That(target.Orientation.GetKeyFrameAnimation(), Is.InstanceOf<KeyFrameAnimation<Quaternion>>());
        Assert.That(
            ((KeyFrameAnimation<Quaternion>)target.Orientation.GetKeyFrameAnimation()!).KeyFrames,
            Has.Count.EqualTo(2)
        );
    }

    [Test]
    public void Schema_3d_aliases_and_texture_sources_are_discoverable()
    {
        var generator = new SchemaGenerator(_library);
        CapabilitySchema cameras = generator.Generate(typeFilter: "camera", includeProperties: false);
        CapabilitySchema lights = generator.Generate(typeFilter: "light", includeProperties: false);
        CapabilitySchema materials = generator.Generate(typeFilter: "material", includeProperties: false);
        CapabilitySchema pbr = generator.Generate(typeFilter: nameof(PBRMaterial), includeExamples: false);
        PropertyDescriptor albedoMap = pbr
            .Types.Single()
            .Properties.Single(property => property.Name == nameof(PBRMaterial.AlbedoMap));
        IReadOnlyList<DeclarativeExampleSummary> examples3D = generator.ListExamples(categoryFilter: "3d");

        Assert.Multiple(() =>
        {
            Assert.That(cameras.Types.Select(t => t.Type), Does.Contain(typeof(PerspectiveCamera).FullName));
            Assert.That(cameras.Types.Select(t => t.Type), Does.Contain(typeof(OrthographicCamera).FullName));
            Assert.That(lights.Types.Select(t => t.Type), Does.Contain(typeof(DirectionalLight3D).FullName));
            Assert.That(lights.Types.Select(t => t.Type), Does.Contain(typeof(PointLight3D).FullName));
            Assert.That(lights.Types.Select(t => t.Type), Does.Contain(typeof(SpotLight3D).FullName));
            Assert.That(materials.Types.Select(t => t.Type), Does.Contain(typeof(PBRMaterial).FullName));
            Assert.That(
                albedoMap.ConcreteTypes,
                Is.EquivalentTo(new[] { nameof(DrawableTextureSource), nameof(ImageTextureSource) })
            );
            Assert.That(
                examples3D.Select(e => e.Name),
                Is.SupersetOf(
                    new[]
                    {
                        "insert-scene3d-cube-and-lights",
                        "animate-scene3d-camera-keyframes",
                        "swap-3d-material",
                        "swap-3d-model",
                        "insert-scene3d-camera-rig",
                    }
                )
            );
        });
    }

    [Test]
    public void Composition_templates_expose_remotion_style_contract()
    {
        var catalog = new CompositionTemplateCatalog();
        CompositionTemplateList firstList = catalog.List(tag: null, seed: "alpha");
        CompositionTemplateList sameList = catalog.List(tag: null, seed: "alpha");
        CompositionTemplateDetail detail = catalog.Get("orbital-radar-map");
        var inputProps = new JsonObject
        {
            ["title"] = "Custom orbit",
            ["durationSeconds"] = 6,
            ["fps"] = 24,
            ["density"] = 1.25,
        };

        CompositionRender firstRender = catalog.Render("orbital-radar-map", inputProps: inputProps, seed: "orbit-seed");
        CompositionRender sameRender = catalog.Render("orbital-radar-map", inputProps: inputProps, seed: "orbit-seed");
        CompositionRender differentRender = catalog.Render(
            "orbital-radar-map",
            inputProps: inputProps,
            seed: "orbit-seed-2"
        );
        CompositionRender noiseRender = catalog.Render("kinetic-ribbon-title", inputProps: null, seed: "noise-seed");
        CompositionRender liquidRender = catalog.Render(
            "liquid-gradient-system",
            inputProps: null,
            seed: "liquid-seed"
        );
        CompositionRender dataRender = catalog.Render("data-bar-dashboard", inputProps: null, seed: "data-seed");
        CompositionRender glitchRender = catalog.Render("glitch-cutout-collage", inputProps: null, seed: "glitch-seed");

        Assert.Multiple(() =>
        {
            Assert.That(firstList.Seed, Is.EqualTo("alpha"));
            Assert.That(
                firstList.Compositions.Select(composition => composition.Name),
                Is.EqualTo(sameList.Compositions.Select(composition => composition.Name))
            );
            Assert.That(firstList.Compositions, Has.Count.GreaterThanOrEqualTo(6));
            Assert.That(firstList.Compositions.SelectMany(composition => composition.Tags), Does.Contain("liquid"));
            Assert.That(firstList.Compositions.SelectMany(composition => composition.Tags), Does.Contain("dashboard"));
            Assert.That(firstList.Compositions.SelectMany(composition => composition.Tags), Does.Contain("glitch"));
            Assert.That(detail.DefaultProps["title"]!.GetValue<string>(), Is.EqualTo("Orbit map"));
            Assert.That(detail.Props.Select(prop => prop.Name), Does.Contain("durationSeconds"));
            Assert.That(detail.Sequences.Any(sequence => sequence.Name == "body"), Is.True);
            Assert.That(
                detail.Transitions.Any(transition => transition.Type.Contains("opacity", StringComparison.Ordinal)),
                Is.True
            );
            Assert.That(firstRender.Metadata.DurationInFrames, Is.EqualTo(144));
            Assert.That(firstRender.ResolvedProps["title"]!.GetValue<string>(), Is.EqualTo("Custom orbit"));
            Assert.That(firstRender.Sequences, Has.Count.GreaterThanOrEqualTo(4));
            Assert.That(firstRender.Transitions, Has.Count.GreaterThanOrEqualTo(2));
            Assert.That(JsonNode.DeepEquals(firstRender.Patch, sameRender.Patch), Is.True);
            Assert.That(JsonNode.DeepEquals(firstRender.Patch, differentRender.Patch), Is.False);
            Assert.That(firstRender.Patch.ToJsonString(), Does.Contain("Custom orbit"));
            Assert.That(firstRender.Patch.ToJsonString(), Does.Contain("KeyFrames"));
            Assert.That(firstRender.Patch.ToJsonString(), Does.Contain("FilterEffectGroup"));
            Assert.That(noiseRender.Patch.ToJsonString(), Does.Contain("Deterministic noise dot"));
            Assert.That(liquidRender.Patch.ToJsonString(), Does.Contain("Seeded liquid blob"));
            Assert.That(dataRender.Patch.ToJsonString(), Does.Contain("Seeded metric bar"));
            Assert.That(glitchRender.Patch.ToJsonString(), Does.Contain("Seeded glitch slice"));
            Assert.That(TransformGroupsUseCanonicalOrder(firstRender.Patch), Is.True);
            Assert.That(
                TransformGroupsUseCanonicalOrder(
                    catalog.Render("kinetic-ribbon-title", inputProps: null, seed: "ribbon-seed").Patch
                ),
                Is.True
            );
            Assert.That(TransformGroupsUseCanonicalOrder(liquidRender.Patch), Is.True);
            Assert.That(TransformGroupsUseCanonicalOrder(dataRender.Patch), Is.True);
            Assert.That(TransformGroupsUseCanonicalOrder(glitchRender.Patch), Is.True);
            Assert.That(
                TransformGroupsUseCanonicalOrder(
                    new SchemaGenerator(_library)
                        .GenerateExamples(nameFilter: "create-empty-scene-orbital-radar-map")
                        .Single()
                        .Patch
                ),
                Is.True
            );
        });
    }

    [Test]
    public void New_motion_style_composition_templates_validate_contract_and_determinism()
    {
        var catalog = new CompositionTemplateCatalog();
        CompositionRender depthFirst = catalog.Render("depth-stage-3d-launch", inputProps: null, seed: "launch-seed");
        CompositionRender depthSame = catalog.Render("depth-stage-3d-launch", inputProps: null, seed: "launch-seed");
        CompositionRender depthOther = catalog.Render("depth-stage-3d-launch", inputProps: null, seed: "launch-seed-2");
        CompositionRender strokeRender = catalog.Render(
            "editorial-stroke-reveal",
            inputProps: null,
            seed: "stroke-seed"
        );
        CompositionRender shortformRender = catalog.Render(
            "shortform-hook-caption",
            inputProps: null,
            seed: "shortform-seed"
        );

        Assert.Multiple(() =>
        {
            Assert.That(JsonNode.DeepEquals(depthFirst.Patch, depthSame.Patch), Is.True);
            Assert.That(JsonNode.DeepEquals(depthFirst.Patch, depthOther.Patch), Is.False);
            Assert.That(
                depthFirst.Patch.ToJsonString(),
                Does.Contain("Scene3D").And.Contain("DrawableObject3D").And.Contain("PerspectiveCamera")
            );
            Assert.That(
                strokeRender.Patch.ToJsonString(),
                Does.Contain("GeometryShape").And.Contain("TrimEnd").And.Contain("FilmGrain")
            );
            Assert.That(shortformRender.Metadata.Width, Is.EqualTo(1080));
            Assert.That(shortformRender.Metadata.Height, Is.EqualTo(1920));
            Assert.That(shortformRender.Patch["Width"]!.GetValue<int>(), Is.EqualTo(1080));
            Assert.That(shortformRender.Patch["Height"]!.GetValue<int>(), Is.EqualTo(1920));
            Assert.That(shortformRender.Patch["Markers"]!.AsArray(), Has.Count.EqualTo(4));
            Assert.That(TransformGroupsUseCanonicalOrder(depthFirst.Patch), Is.True);
            Assert.That(TransformGroupsUseCanonicalOrder(strokeRender.Patch), Is.True);
            Assert.That(TransformGroupsUseCanonicalOrder(shortformRender.Patch), Is.True);
        });
    }

    // The only presenter in the library; the others are made by the editors and are not listed.
    [Test]
    public void The_time_controller_target_is_described_as_a_reference()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(typeFilter: nameof(DrawableTimeController));
        PropertyDescriptor target = schema
            .Types.Single(type => type.Type == typeof(DrawableTimeController).FullName)
            .Properties.Single(property => property.Name == nameof(DrawableTimeController.Target));

        Assert.That(target.UsageHint, Does.Contain("references an existing Drawable"));
    }

    [Test]
    public void Animatable_property_usage_hint_shows_concrete_angle_bracket_keyframe_discriminator()
    {
        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(TextBlock));
        TypeDescriptor textBlock = schema.Types.Single(type => type.Type == typeof(TextBlock).FullName);
        PropertyDescriptor size = textBlock.Properties.Single(property => property.Name == nameof(TextBlock.Size));

        Assert.Multiple(() =>
        {
            Assert.That(size.Animatable, Is.True);
            Assert.That(size.UsageHint, Does.Contain("KeyFrameAnimation<"));
            Assert.That(size.UsageHint, Does.Contain("KeyFrame<"));
            Assert.That(size.UsageHint, Does.Not.Contain("KeyFrameAnimation`1"));
        });
    }

    [Test]
    public void Grain_recipe_uses_the_film_grain_effect_instead_of_a_shader()
    {
        var generator = new SchemaGenerator(_library);
        EffectRecipe grain = generator.GetEffectRecipe("fine-film-grain-field");
        string organic = generator.GetEffectRecipe("organic-shader-field").Patch.ToJsonString();

        Assert.Multiple(() =>
        {
            Assert.That(grain.EffectNames, Does.Contain(nameof(FilmGrain)));
            Assert.That(grain.EffectNames, Does.Not.Contain(nameof(SKSLScriptEffect)));
            Assert.That(
                ContainsDiscriminator(grain.Patch, IdentityHelper.WriteDiscriminator(typeof(FilmGrain))),
                Is.True
            );
            Assert.That(
                ContainsDiscriminator(grain.Patch, IdentityHelper.WriteDiscriminator(typeof(SKSLScriptEffect))),
                Is.False
            );
            Assert.That(organic, Does.Contain("sin(uv.x * 14.0"));
        });
    }

    [Test]
    public void Organic_shader_recipe_modulates_source_color_and_compiles()
    {
        var generator = new SchemaGenerator(_library);
        EffectRecipe organicRecipe = generator.GetEffectRecipe("organic-shader-field");
        string script = FindRequiredStringProperty(organicRecipe.Patch, nameof(SKSLScriptEffect.Script));

        Assert.Multiple(() =>
        {
            Assert.That(script, Does.Contain("sin(uv.x * 14.0"));
            Assert.That(script, Does.Contain("src.eval(fragCoord)"));
            Assert.That(script, Does.Contain("base.rgb"));
            Assert.That(script, Does.Contain("mix(base.rgb, field, 0.2)"));
            Assert.That(script, Does.Not.Contain("0.95 * wave"));
            Assert.That(script, Does.Not.Contain("0.35"));
        });

        using SKSLShader shader = CompileSksl(script);
        using SKSLShaderBuilder builder = shader.CreateBuilder();

        Assert.That(builder.Children.Contains("src"), Is.True);
    }

    [Test]
    public void Single_sksl_effect_recipe_uses_neutral_pass_through_scaffold()
    {
        var generator = new SchemaGenerator(_library);
        EffectRecipe scaffoldRecipe = generator.GetEffectRecipe("effect-sksl-script-effect");
        string scaffold = scaffoldRecipe.Patch.ToJsonString();
        string organic = generator.GetEffectRecipe("organic-shader-field").Patch.ToJsonString();
        string script = FindRequiredStringProperty(scaffoldRecipe.Patch, nameof(SKSLScriptEffect.Script));

        using SKSLShader shader = CompileSksl(script);
        using SKSLShaderBuilder builder = shader.CreateBuilder();

        Assert.Multiple(() =>
        {
            Assert.That(scaffold, Is.Not.EqualTo(organic));
            Assert.That(scaffold, Does.Not.Contain("sin(uv.x * 14.0"));
            Assert.That(script, Does.Contain("src.eval(fragCoord)"));
            Assert.That(script, Does.Not.Contain("sin(uv.x * 14.0"));
            Assert.That(builder.Children.Contains("src"), Is.True);
            Assert.That(scaffoldRecipe.Description, Does.Contain("blank pass-through scaffold"));
            Assert.That(scaffoldRecipe.Description, Does.Contain("organic-shader-field"));
            Assert.That(scaffoldRecipe.Description, Does.Contain(nameof(FilmGrain)));
            Assert.That(
                scaffoldRecipe.Notes.Any(note =>
                    note.Contains("blank pass-through SKSL scaffold", StringComparison.Ordinal)
                    && note.Contains(nameof(FilmGrain), StringComparison.Ordinal)
                ),
                Is.True
            );
            Assert.That(scaffoldRecipe.Notes, Has.Some.Contains("compile error makes the effect a no-op"));
            Assert.That(scaffoldRecipe.IntentTags, Does.Not.Contain("organic"));
            Assert.That(generator.GetEffectRecipe(intent: "organic shader").Name, Is.EqualTo("organic-shader-field"));
        });
    }

    [Test]
    public void Effect_recipe_polish_defaults_and_notes_are_agent_safe()
    {
        var generator = new SchemaGenerator(_library);
        EffectRecipe dropShadowRecipe = generator.GetEffectRecipe("effect-drop-shadow");
        JsonObject dropShadowEffect = FindRequiredEffectObject(dropShadowRecipe.Patch, typeof(DropShadow));
        (float shadowX, float shadowY) = FindRequiredPointProperty(dropShadowEffect, nameof(DropShadow.Position));
        EffectRecipe invertRecipe = generator.GetEffectRecipe("effect-invert");
        float invertAmount = FindRequiredFloatProperty(invertRecipe.Patch, nameof(Invert.Amount));
        EffectRecipe chromaKeyRecipe = generator.GetEffectRecipe("effect-chroma-key");
        float spillSuppression = FindRequiredFloatProperty(chromaKeyRecipe.Patch, nameof(ChromaKey.SpillSuppression));
        EffectRecipe outlineRecipe = generator.GetEffectRecipe("graphic-outline");
        EffectRecipe filmGrainRecipe = generator.GetEffectRecipe("fine-film-grain-field");
        EffectRecipe organicRecipe = generator.GetEffectRecipe("organic-shader-field");
        EffectRecipe scaffoldRecipe = generator.GetEffectRecipe("effect-sksl-script-effect");

        Assert.Multiple(() =>
        {
            Assert.That(Math.Abs(shadowX) + Math.Abs(shadowY), Is.GreaterThan(0f));
            Assert.That(invertAmount, Is.EqualTo(80f));
            Assert.That(spillSuppression, Is.EqualTo(50f));
            Assert.That(
                outlineRecipe.Notes.Any(note =>
                    note.Contains("stylized accent", StringComparison.OrdinalIgnoreCase)
                    && note.Contains("override", StringComparison.OrdinalIgnoreCase)
                ),
                Is.True
            );
            Assert.That(filmGrainRecipe.Notes.Any(ContainsShaderSourceGuidance), Is.False);
            Assert.That(organicRecipe.Notes.Any(ContainsShaderSourceGuidance), Is.False);
            Assert.That(scaffoldRecipe.Notes.Any(ContainsShaderSourceGuidance), Is.True);
        });
    }

    [Test]
    public void Additive_bloom_recipe_sets_plus_blend_opacity_and_guides_duplicate_object()
    {
        var generator = new SchemaGenerator(_library);
        EffectRecipe bloom = generator.GetEffectRecipe("additive-bloom");
        string bloomJson = bloom.Patch.ToJsonString();
        string glowJson = generator.GetEffectRecipe("glow-depth").Patch.ToJsonString();

        Assert.Multiple(() =>
        {
            Assert.That(bloomJson, Is.Not.EqualTo(glowJson));
            Assert.That(bloomJson, Does.Contain("\"BlendMode\":12"));
            Assert.That(bloomJson, Does.Contain("\"Opacity\":60"));
            Assert.That(bloomJson, Does.Contain("Blur"));
            Assert.That(bloom.Notes.Any(note => note.Contains("duplicate_object", StringComparison.Ordinal)), Is.True);
        });
    }

    [Test]
    public void Glow_depth_recipe_uses_drop_shadow_glow_without_source_blur()
    {
        var generator = new SchemaGenerator(_library);
        EffectRecipe glow = generator.GetEffectRecipe("glow-depth");
        string glowJson = glow.Patch.ToJsonString();
        string blurDiscriminator = IdentityHelper.WriteDiscriminator(typeof(Blur));
        string dropShadowDiscriminator = IdentityHelper.WriteDiscriminator(typeof(DropShadow));

        Assert.Multiple(() =>
        {
            Assert.That(ContainsDiscriminator(glow.Patch, blurDiscriminator), Is.False);
            Assert.That(glowJson, Does.Not.Contain("#66496a74"));
            Assert.That(ContainsDiscriminator(glow.Patch, dropShadowDiscriminator), Is.True);
            Assert.That(glow.Description, Does.Contain("keeps the source sharp"));
            Assert.That(glow.Description, Does.Contain("palette-neutral default glow color"));
            Assert.That(glow.Description, Does.Contain("additive-bloom"));
        });
    }

    [Test]
    public void New_curated_effect_recipes_cover_screen_multiply_and_lite_chromatic_gaps()
    {
        var generator = new SchemaGenerator(_library);
        string bloomJson = generator.GetEffectRecipe("additive-bloom").Patch.ToJsonString();
        string screenJson = generator.GetEffectRecipe("screen-light-leak").Patch.ToJsonString();
        EffectRecipe multiply = generator.GetEffectRecipe("multiply-contrast-glaze");
        string multiplyJson = multiply.Patch.ToJsonString();
        EffectRecipe chromatic = generator.GetEffectRecipe("chromatic-aberration-lite");
        string chromaticJson = chromatic.Patch.ToJsonString();

        Assert.Multiple(() =>
        {
            Assert.That(screenJson, Does.Contain("\"BlendMode\":14"));
            Assert.That(screenJson, Does.Contain("\"Opacity\":50"));
            Assert.That(multiplyJson, Does.Contain("\"BlendMode\":24"));
            Assert.That(multiplyJson, Does.Contain("\"Opacity\":50"));
            Assert.That(multiply.Notes, Has.Some.Contains($"add the {nameof(Vignette)} effect"));
            Assert.That(chromatic.EffectNames, Is.EqualTo(new[] { nameof(LensChromaticAberration) }));
            Assert.That(
                ContainsDiscriminator(
                    chromatic.Patch,
                    IdentityHelper.WriteDiscriminator(typeof(LensChromaticAberration))
                ),
                Is.True
            );
            Assert.That(chromaticJson, Does.Not.Contain("BlendMode"));
            Assert.That(screenJson, Is.Not.EqualTo(bloomJson));
            Assert.That(multiplyJson, Is.Not.EqualTo(bloomJson));
            Assert.That(chromaticJson, Is.Not.EqualTo(bloomJson));
        });
    }

    [Test]
    public void Transition_recipe_catalog_lists_semantic_transition_templates()
    {
        var generator = new SchemaGenerator(_library);
        IReadOnlyList<EffectRecipeSummary> recipes = generator.ListEffectRecipes("transition");
        string[] names =
        [
            "transition-cross-dissolve",
            "transition-overlap-dissolve-transform-continuation",
            "transition-directional-sweep-wipe",
            "transition-mask-reveal",
            "transition-dip-to-color",
            "transition-match-move-cut",
        ];

        Assert.Multiple(() =>
        {
            foreach (string name in names)
            {
                Assert.That(recipes.Select(recipe => recipe.Name), Does.Contain(name));
                EffectRecipe recipe = generator.GetEffectRecipe(name);
                Assert.That(recipe.Semantic, Is.Not.Null.And.Not.Empty);
                Assert.That(recipe.IntentTags, Does.Contain("transition"));
                Assert.That(recipe.Patch["Elements"], Is.Not.Null);
            }

            Assert.That(
                generator.GetEffectRecipe("transition-cross-dissolve").Semantic,
                Is.EqualTo("time passage / soft topic shift")
            );
            Assert.That(
                generator.GetEffectRecipe("transition-overlap-dissolve-transform-continuation").Semantic,
                Is.EqualTo("time passage / soft topic shift")
            );
            Assert.That(
                generator.GetEffectRecipe("transition-directional-sweep-wipe").Semantic,
                Is.EqualTo("location or topic change")
            );
            Assert.That(
                generator.GetEffectRecipe("transition-mask-reveal").Semantic,
                Is.EqualTo("introduction / unveiling")
            );
            Assert.That(generator.GetEffectRecipe("transition-dip-to-color").Semantic, Is.EqualTo("chapter break"));
            Assert.That(
                generator.GetEffectRecipe("transition-match-move-cut").Semantic,
                Is.EqualTo("conceptual rhyme")
            );
        });
    }

    [TestCase("transition-cross-dissolve", typeof(CrossDissolveTransition))]
    [TestCase("transition-directional-sweep-wipe", typeof(WipeTransition))]
    [TestCase("transition-dip-to-color", typeof(DipToColorTransition))]
    public void A_built_in_transition_recipe_applies_to_both_sides_of_a_cut(string name, Type transitionType)
    {
        Scene scene = TestWorkspace.CreateScene("transition-recipe");
        scene.Duration.Value = MediaTime.FromSeconds(4);
        Element outgoing = CreateClip(MediaTime.Zero);
        Element incoming = CreateClip(MediaTime.FromSeconds(2));
        scene.Children.Add(outgoing);
        scene.Children.Add(incoming);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject patch = new SchemaGenerator(_library).GetEffectRecipe(name).Patch;
        patch["Elements"]![0]![nameof(CoreObject.Id)] = outgoing.Id.Value.ToString();
        patch["Elements"]![1]![nameof(CoreObject.Id)] = incoming.Id.Value.ToString();

        new Reconciler(TestFonts.Manager).Apply(
            session,
            (JsonObject)MergePatchApplier.Apply(session.Documents.Read(scene), patch)!
        );

        ClipTransition? exit = outgoing.ExitTransition.Value;
        ClipTransition? enter = incoming.EnterTransition.Value;
        Assert.Multiple(() =>
        {
            Assert.That(exit, Is.InstanceOf(transitionType));
            Assert.That(enter, Is.InstanceOf(transitionType));
            Assert.That(exit?.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(0.25)));
            Assert.That(enter?.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(0.25)));
            Assert.That(ElementTransitionEdits.GetDecidingTransition(outgoing, ElementEdge.End), Is.SameAs(enter));
        });

        static Element CreateClip(MediaTime start)
        {
            var element = new Element { Start = { Value = start }, Length = { Value = MediaTime.FromSeconds(2) } };
            element.AddObject(new RectShape());
            return element;
        }
    }

    [Test]
    public void The_recipes_keep_the_values_a_transition_recipe_sets()
    {
        var generator = new SchemaGenerator(_library);
        JsonNode wipe = generator.GetEffectRecipe("transition-directional-sweep-wipe").Patch["Elements"]![1]![
            nameof(Element.EnterTransition)
        ]!;
        JsonNode dip = generator.GetEffectRecipe("transition-dip-to-color").Patch["Elements"]![1]![
            nameof(Element.EnterTransition)
        ]!;

        Assert.Multiple(() =>
        {
            Assert.That(
                wipe[nameof(WipeTransition.Direction)]?.GetValue<int>(),
                Is.EqualTo((int)ClipTransitionDirection.RightToLeft)
            );
            Assert.That(wipe[nameof(ClipTransition.Duration)]?.GetValue<string>(), Is.EqualTo("00:00:00.2500000"));
            Assert.That(dip[nameof(DipToColorTransition.Color)], Is.Not.Null);
            // A dip covers the layers beneath at its middle, so it must not promise that they show through.
            Assert.That(generator.GetEffectRecipe("transition-dip-to-color").Notes, Has.None.Contain("fades over"));
            Assert.That(
                generator.GetEffectRecipe("transition-dip-to-color").Notes,
                Has.Some.Contain("covers the layers beneath")
            );
        });
    }

    [Test]
    public void A_dissolve_intent_finds_the_built_in_transition_first()
    {
        Assert.That(
            new SchemaGenerator(_library).GetEffectRecipe(intent: "dissolve").Name,
            Is.EqualTo("transition-cross-dissolve")
        );
    }

    [Test]
    public void Restrained_warm_grade_uses_positive_temperature_color_grading()
    {
        var generator = new SchemaGenerator(_library);
        EffectRecipe warm = generator.GetEffectRecipe("restrained-warm-grade");
        string warmJson = warm.Patch.ToJsonString();
        string editorialJson = generator.GetEffectRecipe("editorial-color-grade").Patch.ToJsonString();
        float temperature = FindRequiredFloatProperty(warm.Patch, nameof(ColorGrading.Temperature));

        Assert.Multiple(() =>
        {
            Assert.That(warmJson, Does.Contain(nameof(ColorGrading)));
            Assert.That(warmJson, Does.Contain(nameof(ColorGrading.Temperature)));
            Assert.That(warmJson, Does.Not.Contain(nameof(HueRotate)));
            Assert.That(temperature, Is.GreaterThan(0));
            Assert.That(warmJson, Is.Not.EqualTo(editorialJson));
        });
    }

    [Test]
    public void Starter_examples_do_not_ship_long_all_caps_display_text()
    {
        var generator = new SchemaGenerator(_library);
        string[] starterJson = generator
            .GenerateExamples()
            .Where(example => example.Name.StartsWith("create-empty-scene-", StringComparison.Ordinal))
            .Select(example => example.Patch.ToJsonString())
            .ToArray();
        var catalog = new CompositionTemplateCatalog();
        string[] defaultTitles = catalog
            .List(tag: null, seed: "quality-check")
            .Compositions.Select(composition => catalog.Get(composition.Name).DefaultProps["title"]!.GetValue<string>())
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(starterJson.Any(ContainsLongAllCapsText), Is.False);
            Assert.That(defaultTitles.Any(LooksLikeLongAllCaps), Is.False);
        });
    }

    [Test]
    public void Composition_templates_vary_orbital_layouts()
    {
        float[] titlePositions = Enumerable
            .Range(0, 36)
            .Select(index =>
                FindObjectTranslateX(
                    new CompositionTemplateCatalog()
                        .Render("orbital-radar-map", inputProps: null, seed: $"orbit-layout-{index}")
                        .Patch,
                    "Technical title"
                )
            )
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(titlePositions.Min(), Is.LessThan(-200));
            Assert.That(titlePositions.Min(), Is.GreaterThan(-650));
            Assert.That(titlePositions.Max(), Is.GreaterThan(200));
        });
    }

    [Test]
    public void Engine_object_schema_exposes_drawable_object_3d()
    {
        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(DrawableObject3D));

        TypeDescriptor? drawableObject3D = schema.Types.SingleOrDefault(type =>
            type.Type == typeof(DrawableObject3D).FullName
        );

        Assert.That(drawableObject3D?.Category, Is.EqualTo(KnownLibraryItemFormats.EngineObject));
    }

    // The editor lists every LibraryService item in its Library tab and timeline menu, so the schema's own types
    // stay out of it.
    [Test]
    public void Schema_types_the_app_does_not_register_stay_out_of_the_library_service()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(
            includeProperties: false,
            includeExamples: false
        );

        Assert.Multiple(() =>
        {
            Assert.That(_library.FindItem(typeof(SolidColorBrush)), Is.Null);
            Assert.That(_library.FindItem(typeof(LinearEasing)), Is.Null);
            Assert.That(_library.GetTypesFromFormat(KnownLibraryItemFormats.Brush), Is.Empty);
            Assert.That(
                schema.Types.Single(type => type.Type == typeof(SolidColorBrush).FullName).DisplayName,
                Is.EqualTo(nameof(SolidColorBrush))
            );
            Assert.That(
                schema.Types.Single(type => type.Type == typeof(LinearEasing).FullName).Category,
                Is.EqualTo(KnownLibraryItemFormats.Easing)
            );
        });
    }

    [Test]
    public void Effect_catalog_exposes_recipe_for_every_registered_filter_effect()
    {
        var generator = new SchemaGenerator(_library);
        string[] registeredEffectNames = TypeRegistration
            .Types.Where(entry => entry.Format == KnownLibraryItemFormats.FilterEffect)
            .Select(entry => entry.Type)
            .Concat(_library.GetTypesFromFormat(KnownLibraryItemFormats.FilterEffect))
            .Select(type => type.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        IReadOnlyList<EffectSummary> effects = generator.ListEffects();
        IReadOnlyList<EffectRecipeSummary> recipes = generator.ListEffectRecipes();
        EffectRecipe glitchRecipe = generator.GetEffectRecipe("digital-glitch");
        EffectRecipe rangeAnimatorRecipe = generator.GetEffectRecipe("effect-range-animator-effect");
        string rangeAnimatorPatch = rangeAnimatorRecipe.Patch.ToJsonString();

        Assert.Multiple(() =>
        {
            Assert.That(effects.Select(effect => effect.Name), Is.SupersetOf(registeredEffectNames));
            Assert.That(
                recipes.SelectMany(recipe => recipe.EffectNames).Distinct(StringComparer.Ordinal),
                Is.SupersetOf(registeredEffectNames)
            );
            Assert.That(
                recipes.Count(recipe => recipe.Name.StartsWith("effect-", StringComparison.Ordinal)),
                Is.GreaterThanOrEqualTo(registeredEffectNames.Length)
            );
            Assert.That(
                recipes.Single(recipe => recipe.Name == "effect-pixel-sort-effect").Notes,
                Has.Some.Contains("GPU")
            );
            Assert.That(glitchRecipe.Patch.ToJsonString(), Does.Contain("ColorShift"));
            Assert.That(glitchRecipe.Patch.ToJsonString(), Does.Contain("MosaicEffect"));
            Assert.That(glitchRecipe.Patch.ToJsonString(), Does.Contain("ShakeEffect"));
            Assert.That(rangeAnimatorRecipe.Notes, Has.Some.Contains("TextBlock.SplitByCharacters"));
            Assert.That(rangeAnimatorPatch, Does.Contain("\"RangeStart\":20"));
            Assert.That(rangeAnimatorPatch, Does.Contain("\"RangeEnd\":65"));
            Assert.That(rangeAnimatorPatch, Does.Contain("\"RangeOffset\":0"));
        });
    }

    [Test]
    public void Audio_effect_schema_exposes_every_builtin_audio_effect()
    {
        // Reflect over the engine, so an audio effect that no registration lists fails too.
        string[] builtinEffectTypes = typeof(AudioEffect)
            .Assembly.GetExportedTypes()
            .Where(type =>
                type.IsSubclassOf(typeof(AudioEffect)) && !type.IsAbstract && !typeof(IFallback).IsAssignableFrom(type)
            )
            .Select(type => type.FullName!)
            .ToArray();
        var generator = new SchemaGenerator(_library);
        CapabilitySchema audioSchema = generator.Generate(categoryFilter: "AudioEffect");
        string[] listedTypes = audioSchema.Types.Select(type => type.Type).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(listedTypes, Does.Contain(typeof(GateEffect).FullName));
            Assert.That(listedTypes, Is.SupersetOf(builtinEffectTypes));
        });
    }

    [TestCase("transition")]
    [TestCase("ClipTransition")]
    public void Clip_transition_schema_exposes_every_builtin_transition(string category)
    {
        // Reflect over the engine, so a transition that no registration lists fails too.
        string[] builtinTransitionTypes = typeof(ClipTransition)
            .Assembly.GetExportedTypes()
            .Where(type =>
                type.IsSubclassOf(typeof(ClipTransition))
                && !type.IsAbstract
                && !typeof(IFallback).IsAssignableFrom(type)
            )
            .Select(type => type.FullName!)
            .ToArray();
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(categoryFilter: category);
        string[] PropertiesOf<T>() =>
            schema
                .Types.Single(type => type.Type == typeof(T).FullName)
                .Properties.Select(property => property.Name)
                .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(builtinTransitionTypes, Does.Contain(typeof(WipeTransition).FullName));
            Assert.That(schema.Types.Select(type => type.Type), Is.EquivalentTo(builtinTransitionTypes));
            Assert.That(
                PropertiesOf<WipeTransition>(),
                Is.SupersetOf(
                    new[]
                    {
                        nameof(ClipTransition.Duration),
                        nameof(ClipTransition.Easing),
                        nameof(WipeTransition.Direction),
                    }
                )
            );
            Assert.That(PropertiesOf<DipToColorTransition>(), Does.Contain(nameof(DipToColorTransition.Color)));
        });
    }

    private static bool TransformGroupsUseCanonicalOrder(JsonNode? node)
    {
        bool valid = true;
        Visit(node, current =>
        {
            if (current is not JsonObject obj || obj["Children"] is not JsonArray children)
            {
                return;
            }

            string[] types = children
                .OfType<JsonObject>()
                .Select(child => child["$type"]?.GetValue<string>() ?? string.Empty)
                .ToArray();
            int translateIndex = Array.FindIndex(types, type =>
                type.Contains("TranslateTransform", StringComparison.Ordinal)
            );
            int rotationIndex = Array.FindIndex(types, type =>
                type.Contains("RotationTransform", StringComparison.Ordinal)
            );
            if (translateIndex >= 0 && rotationIndex >= 0 && translateIndex > rotationIndex)
            {
                valid = false;
            }
        });
        return valid;
    }

    private static bool ContainsDiscriminator(JsonObject node, string discriminator)
    {
        bool result = false;
        Visit(node, current =>
        {
            if (
                result
                || current is not JsonObject obj
                || obj["$type"] is not JsonValue typeNode
                || !typeNode.TryGetValue(out string? currentDiscriminator)
            )
            {
                return;
            }

            result = string.Equals(currentDiscriminator, discriminator, StringComparison.Ordinal);
        });

        return result;
    }

    private static JsonObject FindRequiredEffectObject(JsonObject node, Type effectType)
    {
        string discriminator = IdentityHelper.WriteDiscriminator(effectType);
        JsonObject? result = null;
        Visit(node, current =>
        {
            if (
                result is not null
                || current is not JsonObject obj
                || obj["$type"] is not JsonValue typeNode
                || !typeNode.TryGetValue(out string? currentDiscriminator)
                || !string.Equals(currentDiscriminator, discriminator, StringComparison.Ordinal)
            )
            {
                return;
            }

            result = obj;
        });

        Assert.That(result, Is.Not.Null, $"Effect '{effectType.Name}' was not found.");
        return result!;
    }

    // Point serializes as an "x,y" string.
    private static (float X, float Y) FindRequiredPointProperty(JsonObject node, string propertyName)
    {
        string? text = node[propertyName]?.GetValue<string>();
        Assert.That(text, Is.Not.Null, $"Point property '{propertyName}' was not found.");
        return ParsePointText(text!, propertyName);
    }

    private static (float X, float Y) ParsePointText(string text, string propertyName)
    {
        string[] parts = text.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (
            parts.Length >= 2
            && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
        )
        {
            return (x, y);
        }

        Assert.Fail($"Point property '{propertyName}' had unsupported value '{text}'.");
        return default;
    }

    private static bool ContainsShaderSourceGuidance(string note)
    {
        return note.Contains("Requires shader source", StringComparison.OrdinalIgnoreCase)
            || note.Contains("validate_shader", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsLongAllCapsText(string json)
    {
        return json.Split(
                ['"', '\\', '/', ':', ',', '{', '}', '[', ']'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
            .Any(LooksLikeLongAllCaps);
    }

    private static bool LooksLikeLongAllCaps(string text)
    {
        int letters = text.Count(char.IsLetter);
        return letters >= 7 && text.Count(char.IsUpper) / (double)letters >= 0.85 && text.Count(char.IsLower) == 0;
    }

    private static float FindObjectTranslateX(JsonObject patch, string objectName)
    {
        foreach (JsonObject element in patch["Elements"]!.AsArray().OfType<JsonObject>())
        {
            foreach (JsonObject obj in element["Objects"]!.AsArray().OfType<JsonObject>())
            {
                if (!string.Equals(obj["Name"]?.GetValue<string>(), objectName, StringComparison.Ordinal))
                {
                    continue;
                }

                JsonObject translate = obj["Transform"]!["Children"]!
                    .AsArray()
                    .OfType<JsonObject>()
                    .First(child =>
                        child["$type"]?.GetValue<string>().Contains("TranslateTransform", StringComparison.Ordinal)
                        == true
                    );
                return translate["X"]!.GetValue<float>();
            }
        }

        Assert.Fail($"Object '{objectName}' was not found.");
        return 0;
    }

    private static string FindRequiredStringProperty(JsonObject node, string propertyName)
    {
        string? result = null;
        Visit(node, current =>
        {
            if (
                result is not null
                || current is not JsonObject obj
                || obj[propertyName] is not JsonValue value
                || !value.TryGetValue(out string? text)
            )
            {
                return;
            }

            result = text;
        });

        Assert.That(result, Is.Not.Null, $"Property '{propertyName}' was not found.");
        return result!;
    }

    private static float FindRequiredFloatProperty(JsonObject node, string propertyName)
    {
        float? result = null;
        Visit(node, current =>
        {
            if (
                result is not null
                || current is not JsonObject obj
                || obj[propertyName] is not JsonValue value
                || !value.TryGetValue(out float number)
            )
            {
                return;
            }

            result = number;
        });

        Assert.That(result, Is.Not.Null, $"Property '{propertyName}' was not found.");
        return result!.Value;
    }

    private static SKSLShader CompileSksl(string script)
    {
        Assert.That(SKSLShader.TryCreate(script, out SKSLShader? shader, out string? errorText), Is.True, errorText);
        return shader!;
    }

    [Test]
    public void Schema_exposes_scene_and_element_markers()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(typeFilter: "marker", includeExamples: false);

        TypeDescriptor sceneMarker = schema.Types.Single(t => t.Type == typeof(SceneMarker).FullName);
        TypeDescriptor elementMarker = schema.Types.Single(t => t.Type == typeof(ElementMarker).FullName);
        Assert.Multiple(() =>
        {
            Assert.That(sceneMarker.BaseFields.Select(f => f.Name), Does.Contain(nameof(SceneMarker.Position)));
            Assert.That(sceneMarker.BaseFields.Select(f => f.Name), Does.Contain(nameof(Marker.Time)));
            Assert.That(elementMarker.BaseFields.Select(f => f.Name), Does.Contain(nameof(ElementMarker.ObjectId)));
            Assert.That(elementMarker.BaseFields.Select(f => f.Name), Does.Contain(nameof(ElementMarker.PropertyName)));
        });
    }

    private static void Visit(JsonNode? node, Action<JsonNode> visitor)
    {
        if (node is null)
        {
            return;
        }

        visitor(node);
        switch (node)
        {
            case JsonObject obj:
                foreach (JsonNode? child in obj.Select(pair => pair.Value))
                {
                    Visit(child, visitor);
                }

                break;
            case JsonArray array:
                foreach (JsonNode? child in array)
                {
                    Visit(child, visitor);
                }

                break;
        }
    }

    private sealed class FakeExtensionDrawable : EngineObject
    {
        public FakeExtensionDrawable()
        {
            ScanProperties<FakeExtensionDrawable>();
        }

        [System.ComponentModel.DataAnnotations.Range(0, 1)]
        public IExpressionProperty<float> Amount { get; } = Property.CreateAnimatable(0.5f);
    }

    private sealed class FakeQuaternionObject : EngineObject
    {
        public FakeQuaternionObject()
        {
            ScanProperties<FakeQuaternionObject>();
        }

        public IExpressionProperty<Quaternion> Orientation { get; } = Property.CreateAnimatable(Quaternion.Identity);
    }
}
