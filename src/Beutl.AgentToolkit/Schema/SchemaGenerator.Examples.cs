using System.Numerics;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using static Beutl.AgentToolkit.Schema.SamplePatchBuilder;

namespace Beutl.AgentToolkit.Schema;

public sealed partial class SchemaGenerator
{
    public IReadOnlyList<DeclarativeExample> GenerateExamples(
        string? typeFilter = null,
        string? categoryFilter = null,
        string? nameFilter = null
    )
    {
        TypeRegistration.EnsureRegistered();
        (typeFilter, categoryFilter) = NormalizeFilters(typeFilter, categoryFilter);
        return CreateExamples(typeFilter, categoryFilter, nameFilter);
    }

    public IReadOnlyList<DeclarativeExampleSummary> ListExamples(
        string? typeFilter = null,
        string? categoryFilter = null
    )
    {
        TypeRegistration.EnsureRegistered();
        (typeFilter, categoryFilter) = NormalizeFilters(typeFilter, categoryFilter);
        return s_exampleSpecs
            .Value.Where(spec => ExampleMatches(spec, typeFilter, categoryFilter, nameFilter: null))
            .Select(spec => new DeclarativeExampleSummary(
                spec.Example.Name,
                spec.Example.Description,
                spec.Categories.ToArray(),
                spec.Tags.ToArray()
            ))
            .ToArray();
    }

    private static IReadOnlyList<DeclarativeExample> CreateExamples(
        string? typeFilter,
        string? categoryFilter,
        string? nameFilter = null
    )
    {
        return s_exampleSpecs
            .Value.Where(spec => ExampleMatches(spec, typeFilter, categoryFilter, nameFilter))
            .Select(CloneExample)
            .ToArray();
    }

    private static DeclarativeExample CloneExample(ExampleSpec spec)
    {
        DeclarativeExample example = spec.Example;
        return new DeclarativeExample(example.Name, example.Description, (JsonObject)example.Patch.DeepClone());
    }

    private static ExampleSpec[] CreateExampleSpecs()
    {
        string animationType = IdentityHelper.WriteDiscriminator(typeof(KeyFrameAnimation<float>));
        string keyFrameType = IdentityHelper.WriteDiscriminator(typeof(KeyFrame<float>));
        string linearEasingType = IdentityHelper.WriteDiscriminator(typeof(LinearEasing));
        string sineEaseOutType = IdentityHelper.WriteDiscriminator(typeof(SineEaseOut));
        string[] cameraRigCategories =
        [
            KnownLibraryItemFormats.Drawable,
            KnownLibraryItemFormats.EngineObject,
            KnownLibraryItemFormats.Transform,
            KnownLibraryItemFormats.Easing,
        ];
        string[] cameraRigTypes = ExampleTypes(
            typeof(Element),
            typeof(DrawableGroup),
            typeof(PortalObject),
            typeof(TransformGroup),
            typeof(TranslateTransform),
            typeof(ScaleTransform),
            typeof(KeyFrameAnimation<float>),
            typeof(KeyFrame<float>),
            typeof(SineEaseInOut)
        );

        List<ExampleSpec> specs =
        [
            new ExampleSpec(
                CreateNewElementSkeletonExample(),
                [KnownLibraryItemFormats.EngineObject, KnownLibraryItemFormats.Drawable],
                ExampleTypes(typeof(Element), typeof(TextBlock)),
                ["targeted", "skeleton", "structure", "element", "discriminator"]
            ),
            new ExampleSpec(
                new DeclarativeExample(
                    "animate-float-property-keyframes",
                    "Minimal patch for adding keyframes to an existing float animatable property such as Opacity. Replace the placeholder Ids and property name. UseGlobalClock=false means KeyFrame.KeyTime is local to the owning timeline Element and should stay within Element.Length; set UseGlobalClock=true when the KeyTime values are scene timeline times. For non-float properties, use the matching KeyFrameAnimation<T> and KeyFrame<T> discriminator from a serialized sample.",
                    new JsonObject
                    {
                        ["Elements"] = new JsonArray(
                            new JsonObject
                            {
                                [nameof(CoreObject.Id)] = "<element-id>",
                                [nameof(Element.Objects)] = new JsonArray(
                                    new JsonObject
                                    {
                                        [nameof(CoreObject.Id)] = "<engine-object-id>",
                                        ["Animations"] = new JsonObject
                                        {
                                            ["Opacity"] = new JsonObject
                                            {
                                                ["$type"] = animationType,
                                                [nameof(IKeyFrameAnimation.UseGlobalClock)] = false,
                                                [nameof(IKeyFrameAnimation.KeyFrames)] = new JsonArray(
                                                    new JsonObject
                                                    {
                                                        ["$type"] = keyFrameType,
                                                        [nameof(KeyFrame.KeyTime)] = TimeSpan.Zero.ToString("c"),
                                                        [nameof(KeyFrame<float>.Value)] = 0,
                                                        [nameof(KeyFrame.Easing)] = linearEasingType,
                                                    },
                                                    new JsonObject
                                                    {
                                                        ["$type"] = keyFrameType,
                                                        [nameof(KeyFrame.KeyTime)] = TimeSpan
                                                            .FromSeconds(1)
                                                            .ToString("c"),
                                                        [nameof(KeyFrame<float>.Value)] = 100,
                                                        [nameof(KeyFrame.Easing)] = sineEaseOutType,
                                                    }
                                                ),
                                            },
                                        },
                                    }
                                ),
                            }
                        ),
                    }
                ),
                [
                    KnownLibraryItemFormats.Drawable,
                    KnownLibraryItemFormats.EngineObject,
                    KnownLibraryItemFormats.Easing,
                ],
                ExampleTypes(
                    typeof(KeyFrameAnimation<float>),
                    typeof(KeyFrame<float>),
                    typeof(LinearEasing),
                    typeof(SineEaseOut)
                ),
                ["targeted", "keyframes", "animation"]
            ),
            new ExampleSpec(
                CreateNewAnimatedTextElementExample(),
                [
                    KnownLibraryItemFormats.Drawable,
                    KnownLibraryItemFormats.EngineObject,
                    KnownLibraryItemFormats.Easing,
                ],
                ExampleTypes(
                    typeof(Element),
                    typeof(TextBlock),
                    typeof(KeyFrameAnimation<float>),
                    typeof(KeyFrame<float>),
                    typeof(LinearEasing),
                    typeof(SineEaseOut)
                ),
                ["targeted", "keyframes", "animation", "new-object", "minimal"]
            ),
            new ExampleSpec(
                CreateCameraRigPushInExample(),
                cameraRigCategories,
                cameraRigTypes,
                ["targeted", "camera", "camera-rig", "push-in", "keyframes", "animation", "group"]
            ),
            new ExampleSpec(
                CreateCameraRigPortalExample(),
                cameraRigCategories,
                cameraRigTypes,
                ["targeted", "camera", "camera-rig", "portal", "flow", "timeline", "keyframes", "animation", "group"]
            ),
            new ExampleSpec(
                CreateBrushAndEffectExample(),
                [
                    KnownLibraryItemFormats.Drawable,
                    KnownLibraryItemFormats.EngineObject,
                    KnownLibraryItemFormats.Brush,
                    KnownLibraryItemFormats.FilterEffect,
                ],
                ExampleTypes(
                    typeof(LinearGradientBrush),
                    typeof(GradientStop),
                    typeof(FilterEffectGroup),
                    typeof(Blur),
                    typeof(Brightness)
                ),
                ["targeted", "gradient", "effect"]
            ),
            new ExampleSpec(
                CreateHtmlClipExample(),
                [KnownLibraryItemFormats.Drawable, KnownLibraryItemFormats.EngineObject],
                ExampleTypes(typeof(Element), typeof(HtmlClip)),
                ["targeted", "html", "web", "hyperframes", "new-object", "minimal"]
            ),
            new ExampleSpec(
                CreateHtmlCompositionExample(),
                [KnownLibraryItemFormats.Drawable, KnownLibraryItemFormats.EngineObject],
                ExampleTypes(typeof(Element), typeof(HtmlClip)),
                ["targeted", "html", "web", "hyperframes", "composition", "timeline", "tracks", "new-object"]
            ),
            new ExampleSpec(
                CreateGeometryShapePathExample(),
                [KnownLibraryItemFormats.Drawable, KnownLibraryItemFormats.EngineObject, KnownLibraryItemFormats.Brush],
                ExampleTypes(
                    typeof(GeometryShape),
                    typeof(PathGeometry),
                    typeof(PathFigure),
                    typeof(LineSegment),
                    typeof(SolidColorBrush)
                ),
                ["targeted", "geometry", "path", "vector", "shape"]
            ),
            new ExampleSpec(
                CreateScriptDrawableExample(),
                [KnownLibraryItemFormats.Drawable, KnownLibraryItemFormats.EngineObject],
                ExampleTypes(typeof(CSharpScriptDrawable), typeof(NumberScriptParameter), typeof(ColorScriptParameter)),
                ["targeted", "script", "canvas", "procedural", "path", "animation"]
            ),
            new ExampleSpec(
                CreateScene3DCubeAndLightsExample(),
                [KnownLibraryItemFormats.Drawable, KnownLibraryItemFormats.EngineObject],
                ExampleTypes(
                    typeof(Element),
                    typeof(PortalObject),
                    typeof(Scene3D),
                    typeof(PerspectiveCamera),
                    typeof(Cube3D),
                    typeof(PBRMaterial),
                    typeof(DirectionalLight3D),
                    typeof(PointLight3D)
                ),
                ["targeted", "3d", "scene3d", "cube", "lights", "portal", "flow", "pbr"]
            ),
            new ExampleSpec(
                CreateScene3DCameraKeyframesExample(),
                [
                    KnownLibraryItemFormats.Drawable,
                    KnownLibraryItemFormats.EngineObject,
                    KnownLibraryItemFormats.Easing,
                ],
                ExampleTypes(
                    typeof(Scene3D),
                    typeof(PerspectiveCamera),
                    typeof(KeyFrameAnimation<Vector3>),
                    typeof(KeyFrame<Vector3>),
                    typeof(KeyFrameAnimation<float>),
                    typeof(KeyFrame<float>),
                    typeof(LinearEasing),
                    typeof(SineEaseInOut),
                    typeof(CubicEaseOut)
                ),
                ["targeted", "3d", "scene3d", "camera", "perspective", "keyframes", "animation", "fov"]
            ),
            new ExampleSpec(
                CreateSwap3DMaterialExample(),
                [KnownLibraryItemFormats.EngineObject],
                ExampleTypes(
                    typeof(Object3D),
                    typeof(Cube3D),
                    typeof(PBRMaterial),
                    typeof(BasicMaterial),
                    typeof(UnlitMaterial),
                    typeof(TransparentMaterial)
                ),
                ["targeted", "3d", "material", "pbr", "swap"]
            ),
            new ExampleSpec(
                CreateSwap3DModelExample(),
                [KnownLibraryItemFormats.EngineObject],
                ExampleTypes(typeof(Model3D), typeof(MeshObject3D)),
                ["targeted", "3d", "model", "model3d", "gltf", "glb", "swap"]
            ),
            new ExampleSpec(
                CreateScene3DCameraRigExample(),
                [
                    KnownLibraryItemFormats.Drawable,
                    KnownLibraryItemFormats.EngineObject,
                    KnownLibraryItemFormats.Easing,
                ],
                ExampleTypes(
                    typeof(Element),
                    typeof(PortalObject),
                    typeof(Scene3D),
                    typeof(PerspectiveCamera),
                    typeof(Group3D),
                    typeof(Cube3D),
                    typeof(DrawableObject3D),
                    typeof(TextBlock),
                    typeof(PBRMaterial),
                    typeof(DirectionalLight3D),
                    typeof(KeyFrameAnimation<Vector3>),
                    typeof(KeyFrame<Vector3>),
                    typeof(KeyFrameAnimation<float>),
                    typeof(KeyFrame<float>),
                    typeof(SineEaseInOut)
                ),
                [
                    "targeted",
                    "3d",
                    "scene3d",
                    "camera",
                    "camera-rig",
                    "portal",
                    "flow",
                    "parallax",
                    "keyframes",
                    "animation",
                ]
            ),
            new ExampleSpec(
                CreateTextWordStaggerExample(),
                [
                    KnownLibraryItemFormats.Drawable,
                    KnownLibraryItemFormats.EngineObject,
                    KnownLibraryItemFormats.FilterEffect,
                    KnownLibraryItemFormats.Transform,
                    KnownLibraryItemFormats.Easing,
                ],
                ExampleTypes(
                    typeof(Element),
                    typeof(TextBlock),
                    typeof(DelayAnimationEffect),
                    typeof(FilterEffectGroup),
                    typeof(TransformEffect),
                    typeof(TransformGroup),
                    typeof(TranslateTransform),
                    typeof(OpacityEffect),
                    typeof(KeyFrameAnimation<float>),
                    typeof(KeyFrame<float>),
                    typeof(SpringEasing),
                    typeof(LinearEasing),
                    typeof(CubicEaseOut)
                ),
                ["text", "typography", "kinetic", "stagger", "per-word", "spring", "keyframes", "animation"]
            ),
            new ExampleSpec(
                CreateWordSyncedCaptionExample(),
                [
                    KnownLibraryItemFormats.Drawable,
                    KnownLibraryItemFormats.EngineObject,
                    KnownLibraryItemFormats.FilterEffect,
                    KnownLibraryItemFormats.Easing,
                ],
                ExampleTypes(
                    typeof(Element),
                    typeof(TextBlock),
                    typeof(RangeAnimatorEffect),
                    typeof(KeyFrameAnimation<float>),
                    typeof(KeyFrame<float>),
                    typeof(LinearEasing),
                    typeof(HoldEasing)
                ),
                [
                    "text",
                    "typography",
                    "kinetic",
                    "captions",
                    "karaoke",
                    "per-word",
                    "word-sync",
                    "highlight",
                    "keyframes",
                ]
            ),
            new ExampleSpec(
                CreateScene3DTextCardsExample(),
                [
                    KnownLibraryItemFormats.Drawable,
                    KnownLibraryItemFormats.EngineObject,
                    KnownLibraryItemFormats.Easing,
                ],
                ExampleTypes(
                    typeof(Element),
                    typeof(PortalObject),
                    typeof(Scene3D),
                    typeof(PerspectiveCamera),
                    typeof(DrawableObject3D),
                    typeof(TextBlock),
                    typeof(RectShape),
                    typeof(KeyFrameAnimation<Vector3>),
                    typeof(KeyFrame<Vector3>),
                    typeof(LinearEasing),
                    typeof(SineEaseInOut)
                ),
                [
                    "3d",
                    "scene3d",
                    "text",
                    "typography",
                    "cards",
                    "depth",
                    "parallax",
                    "camera",
                    "portal",
                    "flow",
                    "keyframes",
                ]
            ),
        ];
        specs.AddRange(CreateCompositionTemplateExampleSpecs());
        return specs.DistinctBy(spec => spec.Example.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IEnumerable<ExampleSpec> CreateCompositionTemplateExampleSpecs()
    {
        var catalog = new CompositionTemplateCatalog();
        foreach (
            string name in new[]
            {
                "kinetic-ribbon-title",
                "orbital-radar-map",
                "split-screen-type-system",
                "liquid-gradient-system",
                "data-bar-dashboard",
                "glitch-cutout-collage",
            }
        )
        {
            CompositionTemplateDetail detail = catalog.Get(name);
            CompositionRender render = catalog.Render(name, inputProps: null, seed: $"schema-example:{name}");
            yield return new ExampleSpec(
                new DeclarativeExample(
                    $"create-empty-scene-{name}",
                    $"Composition starter generated from the {name} reusable template. Use only when the user explicitly asks for this template/starter style; otherwise treat it as a structure reference and author a custom patch.",
                    (JsonObject)render.Patch.DeepClone()
                ),
                [
                    KnownLibraryItemFormats.Drawable,
                    KnownLibraryItemFormats.EngineObject,
                    KnownLibraryItemFormats.Brush,
                    KnownLibraryItemFormats.FilterEffect,
                    KnownLibraryItemFormats.Transform,
                    KnownLibraryItemFormats.Easing,
                    KnownLibraryItemFormats.Pen,
                ],
                ExampleTypes(
                    typeof(Element),
                    typeof(RectShape),
                    typeof(RoundedRectShape),
                    typeof(EllipseShape),
                    typeof(TextBlock),
                    typeof(LinearGradientBrush),
                    typeof(RadialGradientBrush),
                    typeof(SolidColorBrush),
                    typeof(Pen),
                    typeof(FilterEffectGroup),
                    typeof(Blur),
                    typeof(DropShadow),
                    typeof(Brightness),
                    typeof(Saturate),
                    typeof(HueRotate),
                    typeof(HighContrast),
                    typeof(ColorShift),
                    typeof(MosaicEffect),
                    typeof(ShakeEffect),
                    typeof(TransformGroup),
                    typeof(TranslateTransform),
                    typeof(RotationTransform),
                    typeof(KeyFrameAnimation<float>),
                    typeof(KeyFrame<float>),
                    typeof(CubicEaseOut),
                    typeof(SineEaseInOut)
                ),
                detail
                    .Tags.Concat(detail.StyleAxes.Values)
                    .Concat(new[] { "motion", "composition", "remotion" })
                    .ToArray()
            );
        }
    }

    private static string[] ExampleTypes(params Type[] types)
    {
        return types
            .SelectMany(type =>
                new[] { type.Name, type.FullName ?? type.Name, IdentityHelper.WriteDiscriminator(type) }
            )
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool ExampleMatches(ExampleSpec spec, string? typeFilter, string? categoryFilter, string? nameFilter)
    {
        bool typeMatches = ExampleTypeMatches(spec, typeFilter);
        bool categoryMatches =
            string.IsNullOrWhiteSpace(categoryFilter)
            || spec.Categories.Any(category => MatchesCategory(categoryFilter, category))
            || SearchTokens(categoryFilter)
                .Any(token =>
                    spec.Tags.Any(tag => tag.Contains(token, StringComparison.OrdinalIgnoreCase))
                    || spec.Example.Name.Contains(token, StringComparison.OrdinalIgnoreCase)
                    || spec.Example.Description.Contains(token, StringComparison.OrdinalIgnoreCase)
                );
        bool nameMatches =
            string.IsNullOrWhiteSpace(nameFilter)
            || string.Equals(spec.Example.Name, nameFilter, StringComparison.OrdinalIgnoreCase);

        return typeMatches && categoryMatches && nameMatches;
    }

    private static bool ExampleTypeMatches(ExampleSpec spec, string? typeFilter)
    {
        if (string.IsNullOrWhiteSpace(typeFilter))
        {
            return true;
        }

        return SplitTypeList(typeFilter)
            .Any(name =>
                spec.TypeTokens.Contains(name, StringComparer.Ordinal)
                || (
                    s_typeAliases.TryGetValue(name, out string[]? aliases)
                    && aliases.Any(alias => spec.TypeTokens.Contains(alias, StringComparer.Ordinal))
                )
            );
    }
}
