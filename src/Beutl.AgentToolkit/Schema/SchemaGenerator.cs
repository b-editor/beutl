using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Collections;
using Beutl.Engine;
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
using Beutl.Graphics3D.Skyboxes;
using Beutl.Graphics3D.Textures;
using Beutl.JsonConverters;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.AgentToolkit.Schema;

public sealed partial class SchemaGenerator
{
    private readonly LibraryService _libraryService;
    private readonly Lazy<EffectRecipeSpec[]> _effectRecipeSpecs;

    public SchemaGenerator(LibraryService libraryService)
    {
        _libraryService = libraryService;
        _effectRecipeSpecs = new Lazy<EffectRecipeSpec[]>(CreateEffectRecipeSpecs);
    }

    private static readonly Dictionary<string, string[]> s_typeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["text"] = [nameof(TextBlock)],
        ["label"] = [nameof(TextBlock)],
        ["typography"] = [nameof(TextBlock)],
        ["shape"] = [nameof(RectShape), nameof(RoundedRectShape), nameof(EllipseShape), nameof(GeometryShape)],
        ["rectangle"] = [nameof(RectShape), nameof(RoundedRectShape)],
        ["rect"] = [nameof(RectShape), nameof(RoundedRectShape)],
        ["roundedrectangle"] = [nameof(RoundedRectShape)],
        ["roundedrect"] = [nameof(RoundedRectShape)],
        ["circle"] = [nameof(EllipseShape)],
        ["ellipse"] = [nameof(EllipseShape)],
        ["transform"] = [nameof(TransformGroup), nameof(TranslateTransform), nameof(RotationTransform), nameof(ScaleTransform), nameof(SkewTransform), nameof(MatrixTransform), nameof(Rotation3DTransform)],
        ["transforms"] = [nameof(TransformGroup), nameof(TranslateTransform), nameof(RotationTransform), nameof(ScaleTransform), nameof(SkewTransform), nameof(MatrixTransform), nameof(Rotation3DTransform)],
        ["transformgroup"] = [nameof(TransformGroup)],
        ["grouptransform"] = [nameof(TransformGroup)],
        ["translate"] = [nameof(TranslateTransform)],
        ["translation"] = [nameof(TranslateTransform)],
        ["translatetransform"] = [nameof(TranslateTransform)],
        ["rotate"] = [nameof(RotationTransform)],
        ["rotation"] = [nameof(RotationTransform)],
        ["rotationtransform"] = [nameof(RotationTransform)],
        ["scale"] = [nameof(ScaleTransform)],
        ["scaletransform"] = [nameof(ScaleTransform)],
        ["skew"] = [nameof(SkewTransform)],
        ["skewtransform"] = [nameof(SkewTransform)],
        ["matrix"] = [nameof(MatrixTransform)],
        ["matrixtransform"] = [nameof(MatrixTransform)],
        ["3d"] = [nameof(Scene3D)],
        ["scene3d"] = [nameof(Scene3D)],
        ["camera"] = [nameof(PerspectiveCamera), nameof(OrthographicCamera)],
        ["camera3d"] = [nameof(PerspectiveCamera), nameof(OrthographicCamera)],
        ["light"] = [nameof(DirectionalLight3D), nameof(PointLight3D), nameof(SpotLight3D)],
        ["light3d"] = [nameof(DirectionalLight3D), nameof(PointLight3D), nameof(SpotLight3D)],
        ["material"] = [nameof(PBRMaterial), nameof(BasicMaterial), nameof(UnlitMaterial), nameof(TransparentMaterial)],
        ["material3d"] = [nameof(PBRMaterial), nameof(BasicMaterial), nameof(UnlitMaterial), nameof(TransparentMaterial)],
        ["skybox"] = [nameof(ProceduralSkybox), nameof(EquirectangularSkybox), nameof(CubemapSkybox)],
        ["skybox3d"] = [nameof(ProceduralSkybox), nameof(EquirectangularSkybox), nameof(CubemapSkybox)],
        ["primitive3d"] = [nameof(Cube3D), nameof(Sphere3D), nameof(Plane3D), nameof(Cylinder3D), nameof(Cone3D), nameof(Torus3D), nameof(Capsule3D)],
        ["cube"] = [nameof(Cube3D)],
        ["sphere"] = [nameof(Sphere3D)],
        ["plane"] = [nameof(Plane3D)],
        ["cylinder"] = [nameof(Cylinder3D)],
        ["cone"] = [nameof(Cone3D)],
        ["torus"] = [nameof(Torus3D)],
        ["capsule"] = [nameof(Capsule3D)],
        ["model"] = [nameof(Model3D)],
        ["model3d"] = [nameof(Model3D)],
        ["group3d"] = [nameof(Group3D)],
        ["extrusion"] = [nameof(Extrusion3D)],
        ["extrusion3d"] = [nameof(Extrusion3D)],
        ["card3d"] = [nameof(DrawableObject3D)],
        ["texture"] = [nameof(ImageTextureSource), nameof(DrawableTextureSource)],
        ["texturesource"] = [nameof(ImageTextureSource), nameof(DrawableTextureSource)],
        ["layer"] = [nameof(TimelineLayer)],
        ["layers"] = [nameof(TimelineLayer)],
        ["marker"] = [nameof(SceneMarker), nameof(ElementMarker)],
        ["markers"] = [nameof(SceneMarker), nameof(ElementMarker)]
    };

    // The category aliases get_schema accepts. get_started lists the Listed ones, and the text
    // aliases name the TextBlock type instead of a category.
    private static readonly (string Alias, string Target, bool Listed)[] s_categoryAliases =
    [
        ("visualEffect", "FilterEffect", true),
        ("effect", "FilterEffect", true),
        ("filter", "FilterEffect", true),
        ("videoEffect", "FilterEffect", true),
        ("text", nameof(TextBlock), true),
        ("typography", nameof(TextBlock), true),
        ("label", nameof(TextBlock), true),
        ("fill", "Brush", true),
        ("gradient", "Brush", true),
        ("stroke", "Pen", true),
        ("ease", "Easing", true),
        ("transition", "ClipTransition", true),
        ("audio", "AudioEffect", false),
        ("soundEffect", "AudioEffect", false),
        ("shape", "Drawable", false),
        ("visual", "Drawable", false),
        ("transformation", "Transform", false),
        ("node", "GraphNode", false),
        ("object", "EngineObject", false)
    ];

    private static readonly Dictionary<string, string> s_categoryTokens = s_categoryAliases
        .Where(alias => alias.Target != nameof(TextBlock))
        .ToDictionary(
            alias => alias.Alias.ToLowerInvariant(),
            alias => alias.Target.ToLowerInvariant(),
            StringComparer.Ordinal);

    private static readonly string[] s_formats =
    [
        KnownLibraryItemFormats.Drawable,
        KnownLibraryItemFormats.Sound,
        KnownLibraryItemFormats.FilterEffect,
        KnownLibraryItemFormats.AudioEffect,
        KnownLibraryItemFormats.Brush,
        KnownLibraryItemFormats.Transform,
        KnownLibraryItemFormats.Geometry,
        KnownLibraryItemFormats.Pen,
        KnownLibraryItemFormats.Easing,
        KnownLibraryItemFormats.GraphNode,
        KnownLibraryItemFormats.EngineObject,
        KnownLibraryItemFormats.ClipTransition
    ];

    private static readonly Lazy<ExampleSpec[]> s_exampleSpecs = new(CreateExampleSpecs);
    private static readonly Dictionary<Type, EffectMetadata> s_effectMetadata = CreateEffectMetadata();

    private static readonly (string[] Keywords, string[] Tags)[] s_inferredEffectTagRules =
    [
        (["blur", "shadow", "stroke"], ["glow", "depth", "outline"]),
        (["color", "hue", "saturate", "brightness", "contrast", "gamma", "threshold", "invert", "curve", "luma"], ["color", "grade"]),
        (["mosaic", "pixel", "shift", "shake", "split"], ["glitch", "stylize"]),
        (["key"], ["keying", "transparent"]),
        (["transform", "displacement", "path", "delay", "layer", "blend"], ["motion", "composite"]),
        (["script", "nodegraph"], ["advanced", "programmable"])
    ];

    public CapabilitySchema Generate(
        string? typeFilter = null,
        string? categoryFilter = null,
        bool includeProperties = true,
        bool includeExamples = true)
    {
        TypeRegistration.EnsureRegistered();
        (typeFilter, categoryFilter) = NormalizeFilters(typeFilter, categoryFilter);

        List<TypeDescriptor> types = [];
        var concreteTypes = new ConcreteTypeLookup(EnumerateRegisteredTypes().Select(item => item.Type));
        List<string> unmatched = typeFilter?.Contains(',') == true ? [.. SplitTypeList(typeFilter)] : [];
        foreach ((string category, Type type) in EnumerateRegisteredTypes()
                     .Where(item => MatchesCategory(categoryFilter, item.Category))
                     .DistinctBy(item => item.Type))
        {
            string discriminator = IdentityHelper.WriteDiscriminator(type);
            if (!Matches(typeFilter, type, discriminator))
            {
                continue;
            }

            unmatched.RemoveAll(name => MatchesName(name, type, discriminator));
            types.Add(CreateDescriptor(category, type, discriminator, includeProperties, concreteTypes));
        }

        return new CapabilitySchema(
            SchemaVersion.Current,
            types.OrderBy(type => type.Type, StringComparer.Ordinal).ToArray(),
            includeExamples ? CreateExamples(typeFilter, categoryFilter) : [])
        {
            UnmatchedTypes = unmatched.Count > 0 ? unmatched : null
        };
    }

    private IEnumerable<(string Category, Type Type)> EnumerateRegisteredTypes()
    {
        foreach (string format in s_formats)
        {
            foreach (Type type in _libraryService.GetTypesFromFormat(format))
            {
                yield return (format, type);
            }
        }

        foreach ((string category, Type type) in EnumerateLibraryItems(_libraryService.Items))
        {
            yield return (category, type);
        }

        foreach ((string format, Type type) in TypeRegistration.Types)
        {
            yield return (format, type);
        }
    }

    private static IEnumerable<(string Category, Type Type)> EnumerateLibraryItems(IEnumerable<LibraryItem> items)
    {
        foreach (LibraryItem item in items)
        {
            if (item is SingleTypeLibraryItem single)
            {
                yield return (single.Format, single.ImplementationType);
            }
            else if (item is MultipleTypeLibraryItem multiple)
            {
                foreach ((string format, Type type) in multiple.Types)
                {
                    yield return (format, type);
                }
            }
            else if (item is GroupLibraryItem group)
            {
                foreach ((string category, Type type) in EnumerateLibraryItems(group.Items))
                {
                    yield return (category, type);
                }
            }
        }
    }

    private TypeDescriptor CreateDescriptor(
        string category,
        Type type,
        string discriminator,
        bool includeProperties,
        ConcreteTypeLookup? concreteTypes = null)
    {
        LibraryItem? item = _libraryService.FindItem(type);
        string? description = item?.Description ?? TypeRegistration.FindDescription(type);
        if (typeof(IFlowOperator).IsAssignableFrom(type))
        {
            const string flowHint = "IFlowOperator: prefer supplying input objects through flow instead of adding them directly to Children or similar nested content properties. Give each input its own timeline Element below the operator's Element, within its PortalObject.Count span (ZIndex z+1 through z+Count), so a person can retime it. A single input may instead come earlier in the same Element.Objects. Keep a PortalObject immediately before the operator: for a same-Element input use [input, PortalObject(Count=0, Clear=false), operator]. Earlier compatible objects can also be consumed. When grouping a subset, isolate its input/operator chain in its own Element and keep unrelated content in separate Elements outside the portal span, preserving timing and draw order. Existing nested content remains supported. See get_examples insert-camera-rig-push-in and insert-camera-rig-portal.";
            description = string.IsNullOrWhiteSpace(description) ? flowHint : $"{description} {flowHint}";
            if (type == typeof(DrawableTimeController))
            {
                description += " DrawableTimeController consumes only the first upstream Drawable; other drawables remain in the flow without being retimed. To retime several drawables together, feed them through a DrawableGroup first, then place another PortalObject(Count=0, Clear=false) and the controller after that group.";
            }
            else if (type == typeof(Scene3D))
            {
                description += " Beutl 3D shares the 2D axes (+X right, +Y down, +Z away from the viewer; 1 unit = 1 px at z = 0 for a 1080 px render height under the default PerspectiveCamera at (0,0,-935.3074) with Up=(0,-1,0), scaling proportionally at other render heights). Use read_scene3d to inspect evaluated 3D hierarchy, cameras, lights, materials, world orientations, and projected bounds, list_examples(category: '3d') to discover 3D recipes, and get_examples(name: ...) to fetch one recipe patch.";
            }
        }

        IReadOnlyList<FieldDescriptor> baseFields = [];
        IReadOnlyList<PropertyDescriptor> properties = [];
        if (includeProperties)
        {
            baseFields = TryInspect(() => CreateBaseFields(type));
            properties = TryInspect(() => CreateProperties(type, concreteTypes));
        }

        return new TypeDescriptor(
            type.FullName ?? type.Name,
            discriminator,
            category,
            baseFields,
            properties,
            item?.DisplayName ?? (TypeRegistration.Types.Any(entry => entry.Type == type) ? type.Name : null),
            description);
    }

    // A package's constructor can need editor services that the host does not have; keep the type's
    // metadata even when its fields and properties cannot be inspected here.
    private static IReadOnlyList<T> TryInspect<T>(Func<IReadOnlyList<T>> inspect)
    {
        try
        {
            return inspect();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [];
        }
    }

    private static IReadOnlyList<FieldDescriptor> CreateBaseFields(Type type)
    {
        if (!typeof(ICoreObject).IsAssignableFrom(type))
        {
            return [];
        }

        // Non-serialized scalar properties never appear in documents and the applier ignores them;
        // advertising them would invite silent no-op edits.
        // Non-serialized lists (Objects, Markers, ...) stay: they are applied by explicit handlers.
        CoreObject? coreObject = typeof(CoreObject).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) is not null
            ? Activator.CreateInstance(type) as CoreObject
            : null;
        IProperty[] baseProperties = coreObject is null
            ? []
            :
            [
                .. coreObject.Properties.Where(property => coreObject.IsBaseField(property)
                    && (CoreObject.IsAutoSerialized(property)
                        || typeof(Collections.ICoreList).IsAssignableFrom(property.ValueType))),
            ];
        // Id and Name follow the other fields, as files have them.
        return
        [
            .. baseProperties.Where(property => !coreObject!.IsOwnField(property)).Select(ToField),
            .. baseProperties.Where(property => coreObject!.IsOwnField(property)).Select(ToField),
        ];

        FieldDescriptor ToField(IProperty property)
            => new(
                property.Name,
                property.ValueType.FullName ?? property.ValueType.Name,
                DocumentDefault(property),
                EnumJsonValueNormalizer.GetEnumNames(property.ValueType),
                CreateFieldUsageHint(type, property.Name));
    }

    // Documents show times as TimeSpan strings, while files hold flicks. Vector/Quaternion structs only have fields,
    // so without their converters they would print as {} and hide the comma-separated form documents take.
    private static object? DocumentDefault(IProperty property)
        => property.DefaultValue switch
        {
            MediaTime time => time.ToTimeSpan().ToString("c"),
            Vector2 vector => System.Text.Json.JsonSerializer.SerializeToElement(vector, JsonHelper.SerializerOptions).GetString(),
            Vector3 vector => System.Text.Json.JsonSerializer.SerializeToElement(vector, JsonHelper.SerializerOptions).GetString(),
            Vector4 vector => System.Text.Json.JsonSerializer.SerializeToElement(vector, JsonHelper.SerializerOptions).GetString(),
            Quaternion quaternion => System.Text.Json.JsonSerializer.SerializeToElement(quaternion, JsonHelper.SerializerOptions).GetString(),
            var value => value,
        };

    // For a field whose values are not told by its type.
    private static string? CreateFieldUsageHint(Type ownerType, string fieldName)
        => ownerType == typeof(BackgroundRemoval) && fieldName == nameof(BackgroundRemoval.Picks)
            ? "Clicks that pick what to keep while Subjects is Picked, each {Frame, X, Y, Adds, Subject}: X and Y are fractions of the video's or image's own picture from its top left, not of the scene's frame, Frame is the frame of the file (0 for an image), Subject numbers the subject from 0, and Adds=false takes away. It works on a video or an image where this effect comes before every other one, and until a click adds something every subject is kept."
            : ownerType == typeof(BackgroundRemoval) && fieldName == nameof(BackgroundRemoval.Strokes)
            ? "Strokes of a brush that correct what is kept, each {Frame, Keeps, RadiusX, RadiusY, Reach, Points}: Points are x and y in turn along the stroke, as fractions of the video's or image's own picture from its top left, RadiusX and RadiusY are half the brush as fractions of the picture's width and height, Frame is the frame of the file (0 for an image), Keeps=true brings back what is missing and false removes what is too much. With Reach 0 a stroke holds on its frame exactly as painted. With a number of frames, or \"Whole\", what was painted over is cut out along its edge and followed that far on both sides, which suits something missing such as a hand. It works on a video or an image where this effect comes before every other one."
            : null;

    private static IReadOnlyList<PropertyDescriptor> CreateProperties(Type type, ConcreteTypeLookup? concreteTypes)
    {
        if (!typeof(EngineObject).IsAssignableFrom(type)
            || Activator.CreateInstance(type) is not EngineObject engineObject)
        {
            return [];
        }

        return engineObject.Properties
            .Where(property => !engineObject.IsBaseField(property))
            .Select(property => CreateProperty(type, property, concreteTypes))
            .ToArray();
    }

    private static PropertyDescriptor CreateProperty(Type ownerType, IProperty property, ConcreteTypeLookup? concreteTypes)
    {
        Attribute[] attributes = property.GetAttributes() ?? [];
        bool isReference = Common.ReferenceProperties.Describe(property) is not null;
        DisplayAttribute? display = attributes.OfType<DisplayAttribute>().FirstOrDefault();
        RangeAttribute? range = attributes.OfType<RangeAttribute>().FirstOrDefault();
        NumberStepAttribute? step = attributes.OfType<NumberStepAttribute>().FirstOrDefault();
        RangeDescriptor? rangeDescriptor = TryCreateRange(range);

        return new PropertyDescriptor(
            property.Name,
            property.ValueType.FullName ?? property.ValueType.Name,
            DocumentDefault(property),
            property is IExpressionProperty { IsAnimatable: true },
            property is IExpressionProperty,
            display is null ? null : new DisplayDescriptor(display.GetName(), display.GetDescription(), display.GetGroupName()),
            rangeDescriptor,
            step?.SmallChange,
            FindJsonConverter(property, attributes),
            ElementType: property is IListProperty listProperty
                ? listProperty.ElementType.FullName ?? listProperty.ElementType.Name
                : null,
            EnumValues: EnumJsonValueNormalizer.GetEnumNames(property.ValueType),
            UsageHint: CreatePropertyUsageHint(ownerType, property.Name, property.ValueType, property is IExpressionProperty { IsAnimatable: true }, isReference))
        {
            // A time is written as text such as 00:00:01.5, although the editor shows a length as a number of seconds.
            Unit = property.ValueType == typeof(MediaTime)
                ? null
                : attributes.OfType<UnitAttribute>().FirstOrDefault()?.Unit.ToString().ToLowerInvariant(),
            // A reference points at an existing object, so nothing is created to fit it.
            ConcreteTypes = isReference
                ? null
                : concreteTypes?.Find(property is IListProperty list ? list.ElementType : property.ValueType)
        };
    }

    private static string? CreatePropertyUsageHint(Type ownerType, string propertyName, Type valueType, bool animatable, bool isReference = false)
    {
        Type type = Nullable.GetUnderlyingType(valueType) ?? valueType;
        List<string> hints = [];
        if (isReference)
        {
            hints.Add(
                $"{propertyName} references an existing {type.Name} in the project and is set through the Expressions form, not as a direct value. Find the target Id via read_document/list tools, then set Expressions.{propertyName} = {{\"ObjectId\": \"<guid>\"}}. A direct value on {propertyName} is rejected.");
        }
        else if (ownerType == typeof(PortalObject) && propertyName == nameof(PortalObject.Count))
        {
            hints.Add("Portal flow intake. A PortalObject immediately before an IFlowOperator in Element.Objects pulls every active timeline Element in the inclusive ZIndex span portalZIndex+1..portalZIndex+Count (rows below the portal's Element) out of normal composition and feeds its output to the operator, preserving each source's Start/Length. Prefer these source layers or upstream Element.Objects over directly populating the operator's Children. Count is a layer span, not an object count; empty rows contribute nothing. Count=0 pulls no timeline rows and preserves earlier same-Element flow when Clear=false; put same-Element sources before the portal. Update Count when moving source layers. Pulled drawables render ungrouped when the operator's Element is inactive; Object3D sources are not drawn without an active Scene3D. See get_examples insert-camera-rig-portal and insert-camera-rig-push-in.");
        }
        else if (ownerType == typeof(PortalObject) && propertyName == nameof(PortalObject.Clear))
        {
            hints.Add("When true, the portal empties the Element's object flow before pulling, so the following flow operator consumes only this portal's intake instead of also consuming earlier objects in the same Element.");
        }
        else if (ownerType == typeof(DuckingEffect) && propertyName == nameof(DuckingEffect.SourceLayers))
        {
            hints.Add("SourceLayers are the Ids (Guid strings) of TimelineLayer entries in Scene.Layers, not ZIndex values or Element Ids. read_document returns them in Layers. A row without an entry gets one from the patch {\"Layers\":[{\"ZIndex\": n}]}; read its Id with read_document afterwards, as createdIds omits it. Reuse an existing entry, since only the first one per ZIndex counts. An Id of a layer that does not exist is ignored and ducks nothing. The detector reads each source layer's output after its gain and effects; Threshold is the source peak level in dBFS (default -24).");
        }
        else if (ownerType == typeof(CSharpScriptDrawable) && propertyName == nameof(CSharpScriptDrawable.Script))
        {
            hints.Add("""
                Synchronous C# evaluated per frame. Time and Duration are in seconds relative to the owning Element, and Progress is Time / Duration. Width and Height are the logical drawing size. GetNumber(name), GetColor(name), GetPoint(name), GetFlag(name), GetText(name), and GetImage(name) read evaluated entries from Parameters by their exact names. Math helpers include PI, Sin, Cos, Lerp, Clamp, Smoothstep, Random(seed), and FrameRandom().
                Canvas uses logical pixels, +X right and +Y down. Use Save() / Restore(), Translate(x, y), Rotate(radians), Scale(x, y), or Transform(a, b, c, d, e, f). Set GlobalAlpha (0–1), FillStyle and StrokeStyle (Beutl colors such as Colors.White), LineWidth, LineCap (StrokeCap.Flat, Round, Square), LineJoin (StrokeJoin.Miter, Round, Bevel), and SetLineDash(params float[] lengths).
                Paths use BeginPath(), MoveTo(x, y), LineTo(x, y), QuadraticCurveTo(cx, cy, x, y), BezierCurveTo(c1x, c1y, c2x, c2y, x, y), Arc(x, y, r, start, end, counterclockwise = false), Ellipse(x, y, rx, ry, rotation, start, end, counterclockwise = false), Rect(x, y, w, h), RoundRect(x, y, w, h, r), ClosePath(), Fill(), and Stroke(). FillRect, StrokeRect, and ClearRect take (x, y, w, h).
                For text use SetFont(family, size, weight = FontWeight.Regular, style = FontStyle.Normal), TextAlign (CanvasTextAlign), TextBaseline (CanvasTextBaseline), and FillText(text, x, y) or StrokeText(text, x, y). MeasureText(text) returns Width and InkBounds. DrawImage(GetImage(name), x, y) uses the source size, with an optional final w, h pair. Call validate_shader for compilation and get_examples(name: 'insert-script-drawable') for a working patch.
                """);
        }
        else if (ownerType == typeof(CSharpScriptEffect) && propertyName == nameof(CSharpScriptEffect.Script))
        {
            hints.Add("Synchronous C# that builds the effect on Context, a FilterEffectContext. GetNumber(name), GetColor(name), GetPoint(name), GetFlag(name), GetText(name), and GetImage(name) read evaluated entries from Parameters by their exact names, also inside a Context.CustomEffect callback. A parameter that is not there leaves the source unchanged, and in such a callback reads as 0 or nothing. Call validate_shader for compilation.");
        }
        else if (typeof(ICoreList<ScriptParameter>).IsAssignableFrom(valueType))
        {
            hints.Add("Insert typed parameter objects with a Name and a Value. Use distinct, case-sensitive names that match the script's readers, or, in SKSLScriptEffect and GLSLScriptEffect, what the shader declares: a uniform of the parameter's name in SkSL (uniform float for a number, half4 for a color, float2 for a point, float for a boolean), and in GLSL a member of the push_constant block after the six of the effect (float, vec4, vec2, bool). Shaders get colors linear and not premultiplied, and take no text or image parameters. For an image, set the ImageScriptParameter.Value to a media file path. Editable values can use keyframes where animatable, expressions, or scene input links.");
        }
        else if (ownerType == typeof(CSharpScriptDrawable)
                 && propertyName is nameof(CSharpScriptDrawable.Width) or nameof(CSharpScriptDrawable.Height))
        {
            hints.Add("The canvas extent in logical pixels. It is used while Sizing is Custom; with Scene the canvas is as large as the scene.");
        }
        else if (ownerType == typeof(HtmlClip) && propertyName == nameof(HtmlClip.Source))
        {
            hints.Add("A path to an HTML file, or to a folder that holds index.html. The page follows the HyperFrames contract: window.__hf = { duration, seek(t) }, where t is in seconds relative to the owning Element, and window.__hyperframes.getVariables() returns the clip's Variables. It runs in Chromium with no network, and can read only files below its own folder; what it leaves empty stays transparent. The page's length is not the Element's: set the Element's Length. When apply_edit adds the clip, or gives it another Source, it gets a variable for each declaration in the page's data-composition-variables that it has none for, at the declared default, as when a person adds the file; for a file of timed clips (a composition), the page and each clip that an HtmlClip draws get them when it is added (a video or audio clip becomes Beutl's own media Element and gets none).");
        }
        else if (ownerType == typeof(HtmlClip) && propertyName == nameof(HtmlClip.ClipId))
        {
            hints.Add("Leave it unset when you add a page, which is one Element. When the page's file has timed clips (top-level elements with an id, data-start, data-duration and data-track-index), Beutl sets it for you as the Element is added, and each clip becomes an Element of its own that a person can move, trim and restack on the timeline: your Element becomes the page without its clips, an empty string, which draws the page's background and whatever is outside the clips, and each clip gets an Element whose ClipId is the id of that clip. Such an Element draws only that clip, at the time of the scene and not of the Element, so its Start and Length are the clip's; a nested composition counts as one clip, and what is inside it stays in the page. A video or audio clip becomes Beutl's own media Element, which keeps a disabled HtmlClip with this id beside it, and an image clip stays drawn by the page (the editor makes an image of Beutl's own when it can ask the page where it puts it). The file holds the clips: Beutl writes a move, a trim or a layer change of such an Element to the clip's data-start, data-duration and data-track-index (and z-index), and a variable's value to its default in data-composition-variables; to add or remove a clip, edit the HTML and call reload_from_disk.");
        }
        else if (ownerType == typeof(HtmlClip) && propertyName == nameof(HtmlClip.Variables))
        {
            hints.Add("One typed object for each value the page uses with data-var-text, data-var-src, var(--id) or getVariables(): HtmlTextVariable (a string, enum, font or image), HtmlNumberVariable, HtmlColorVariable (read as #rrggbb, or #rrggbbaa if not opaque) or HtmlBooleanVariable. Name is the variable's id, exactly as declared. apply_edit makes the declared ones as it adds the clip or gives it another Source, and keeps the ones you give. One that the clip has is changed by its Id: an entry without an Id is a second one, and the page reads the first of a name. Values can use keyframes where animatable, expressions, or scene input links. A frame whose values differ from the last one loads the page again, so animating a variable costs more than animating the page's own time.");
        }
        else if (ownerType == typeof(HtmlClip)
                 && propertyName is nameof(HtmlClip.Width) or nameof(HtmlClip.Height))
        {
            hints.Add("The size the page is laid out at, in CSS pixels. It is used while Sizing is Custom; with Scene the page is as large as the scene.");
        }
        else if (typeof(Drawable).IsAssignableFrom(ownerType)
                 && propertyName is nameof(Drawable.AlignmentX) or nameof(Drawable.AlignmentY))
        {
            hints.Add("Start with AlignmentX=Center and AlignmentY=Center, then choose each axis independently to suit the object, layout, and intended motion: Left/Center/Right on X and Top/Center/Bottom on Y. Preserve existing intentional alignment. Use TranslateTransform.X/Y to offset the chosen alignment. When animating alignment or drawable size, check for unintended shifts of the placement anchor. For a normal drawable with both axes centered and only translation, an intended center (cx, cy) uses X=cx-frameWidth/2 and Y=cy-frameHeight/2. Check measure_object_bounds for geometry offsets or compound transforms.");
        }

        else if (typeof(Object3D).IsAssignableFrom(ownerType) && propertyName == nameof(Object3D.Rotation))
        {
            hints.Add("Euler angles in degrees as 'pitch,yaw,roll' (X=Pitch, Y=Yaw, Z=Roll), applied via CreateFromYawPitchRoll(Y, X, Z). Use read_scene3d or measure_object_bounds to inspect the resulting world orientation quaternion.");
        }

        else if (ownerType == typeof(TextBlock) && propertyName == nameof(TextBlock.Text))
        {
            hints.Add("Tags style a part of the text: <b>, <i>, <size=48>, <color=#ff8800>, <font=Roboto>, <weight=700>, <cspace=10%> (letter spacing in percent of the size, or in pixels without the percent sign), and <single-line>, each with its closing tag. <ruby=かんじ>漢字</ruby> draws the reading かんじ in small letters over 漢字, or right of it in vertical text, for furigana. The base stays on one line, and all lines move apart by the room that the readings need. <noparse> draws what it encloses as it is.");
        }
        else if (ownerType == typeof(TextBlock) && propertyName == nameof(TextBlock.LetterSpacing))
        {
            hints.Add("A percentage of the size of the letters, 0 by default: 10 adds a tenth of the size after each letter, and a negative value moves them closer. It keeps its look when Size changes.");
        }
        else if (ownerType == typeof(TextBlock) && propertyName == nameof(TextBlock.LineSpacing))
        {
            hints.Add("A percentage of the distance that the lines need, 100 by default: 80 brings them closer and 150 puts half a line between them. It keeps its look when Size changes, changes nothing about a single line, and is the distance of the columns in vertical text.");
        }
        else if (ownerType == typeof(TextBlock) && propertyName == nameof(TextBlock.Wrapping))
        {
            hints.Add("Keeps text of any length inside a box, so that no line breaks have to be placed by hand. Wrap ends lines at BoxWidth and keeps the letters at Size; ShrinkToBox also makes them smaller until all lines are within BoxHeight; ShrinkToLines makes them smaller until there are at most MaxLines lines, so MaxLines 1 fits a title into one line. The text never grows past Size: set a large Size to fill the box. Lines end between words, or between characters in Japanese and Chinese, never before a closing mark or a small kana, and line breaks in Text stay. What <single-line> encloses is not wrapped, so with Wrap it can be longer than the box. The block is as wide as BoxWidth, so set TextAlignment to Center for centered lines. In vertical text the columns end at BoxHeight, and ShrinkToBox keeps them within BoxWidth. measure_object_bounds gives the lines and the size that are drawn.");
        }
        else if (ownerType == typeof(TextBlock) && propertyName is nameof(TextBlock.BoxWidth) or nameof(TextBlock.BoxHeight) or nameof(TextBlock.MaxLines))
        {
            hints.Add("Has an effect only while Wrapping uses it, which is None by default. About 90% of the frame is a good length for the lines of captions.");
        }
        else if (ownerType == typeof(TextBlock) && propertyName == nameof(TextBlock.FontVariations))
        {
            hints.Add("One FontVariation for each axis of a variable font that the text moves away from its default, other than the weight, which is FontWeight: {\"Axis\": \"wdth\", \"Value\": 75}. Value takes keyframes, so letters can stretch, slant or change their optical size smoothly. Call list_fonts with a nameFilter for the axes of a font and their ends. An axis that the font lacks changes nothing, and a value past an end stops there.");
        }
        else if (ownerType == typeof(FontVariation) && propertyName == nameof(FontVariation.Axis))
        {
            hints.Add("The four-character tag of the axis, exactly as list_fonts gives it: common ones are wdth (width in percent), slnt (slant in degrees, negative to the right), ital (0 to 1) and opsz (optical size); a font's own are in capitals, such as GRAD.");
        }

        if (type == typeof(FontWeight))
        {
            hints.Add("Also takes the integer list_fonts reports: 100 Thin, 200 UltraLight, 300 Light, 350 SemiLight, 400 Regular, 500 Medium, 600 SemiBold, 700 Bold, 800 UltraBold, 900 Black, 950 UltraBlack. A variable font lists one typeface but renders any whole number along its wght axis, such as 437, and keyframes move it smoothly; a font that is not variable steps between its typefaces.");
        }
        else if (type == typeof(FontFeatures))
        {
            hints.Add("An object of OpenType feature tags and whole numbers, 1 for on and 0 for off, such as {\"tnum\": 1, \"liga\": 0}; it replaces the whole set. Use tnum for a counter or a timer, so that its digits do not shake, palt to set Japanese text closer (in vertical text too), and smcp for small capitals. Ligatures (liga), contextual alternates (calt) and kerning (kern) are on without it. list_fonts with a nameFilter gives the features of a font, which ignores any other.");
        }
        else if (type == typeof(MediaTime))
        {
            hints.Add($"A time: {AgentTime.Forms}. A document shows it as a TimeSpan string.");
        }
        else if (type == typeof(Vector3))
        {
            hints.Add(ValidationEvaluator.Vector3ValueHint);
        }
        else if (type == typeof(Quaternion))
        {
            hints.Add(ValidationEvaluator.QuaternionValueHint);
        }
        else if (type == typeof(ModelSource))
        {
            hints.Add("Pass a model file path string (e.g. .glb, .gltf, .obj, .fbx). Changing Model3D.Source regenerates its Children. File nodes become MeshObject3D parts or Group3D groups with nested MeshObject3D children. Model3D defaults to Scale '100,100,100' (1 meter = 100 px). A new FBX model uses the file's centimeters per unit as its initial Scale unless you supply Scale explicitly. Swapping Source preserves the current Scale. Call read_scene3d after swapping Source to inspect generated parts and their MeshObject3D Ids before overriding per-part materials.");
        }
        else if (type == typeof(Color))
        {
            hints.Add("Use serialized Beutl color values such as '#ffffb34d' or copy the exact shape returned by read_document/get_schema; do not use palette names such as 'Amber'.");
        }
        else if (type == typeof(MeshWarpGrid))
        {
            hints.Add("Use {\"Rows\":1,\"Columns\":1,\"Points\":[\"0, 0\",\"1, 0\",\"0, 1\",\"1, 1\"]} for a one-cell identity mesh. List (Rows + 1) × (Columns + 1) normalized points in row-major order. Values outside 0–1 extend past the input rectangle. Set the effect's Rows and Columns to the desired grid resolution.");
        }
        else if (type == typeof(AudioChannelMap))
        {
            hints.Add("Use {\"Format\":\"Stereo\",\"Sources\":[2,3],\"SourceLayout\":{\"ChannelCount\":4,\"Speakers\":51}}. Format is Auto, Mono, Stereo, Surround51 or Surround71. Sources holds one 0-based source channel for each channel of the format, or -1 for silence. SourceLayout holds the source's channel count and its numeric speaker mask (0 for discrete channels). A source with another layout falls back to Auto, which is {\"Format\":\"Auto\",\"Sources\":[]}.");
        }
        else if (type == typeof(Pen))
        {
            hints.Add(ValidationEvaluator.PenValueHint);
        }
        else if (typeof(Geometry).IsAssignableFrom(type))
        {
            hints.Add("Geometry is authored with typed segment objects, not an SVG path string. Use a PathGeometry ($type discriminator) whose Figures hold PathFigure objects, each with a StartPoint ('x, y') plus Segments of LineSegment/CubicBezierSegment/QuadraticBezierSegment/ConicSegment/ArcSegment; set IsClosed=true for filled shapes. Call get_examples for 'insert-new-geometry-shape-path' to copy a working GeometryShape+PathGeometry patch. RectGeometry/EllipseGeometry/RoundedRectGeometry are simpler alternatives for basic shapes. A GeometryShape's drawn center lands at the alignment-resolved center PLUS the path bounds origin, so author path coordinates with the artwork's top-left at (0, 0) (all coordinates non-negative); paths centered on (0, 0) shift up-left by half their size, and scene-absolute coordinates shift by their full offset. If coordinates cannot be normalized, add TranslateTransform(-boundsX, -boundsY) or check measure_object_bounds' geometryBoundsOrigin. RectShape/EllipseShape are unaffected because their geometry bounds start at the origin.");
        }
        else if (!isReference && typeof(EngineObject).IsAssignableFrom(type))
        {
            hints.Add(ValidationEvaluator.EngineObjectValueHint);
        }

        if (animatable)
        {
            string animationDiscriminator = IdentityHelper.WriteDiscriminator(typeof(KeyFrameAnimation<float>));
            string keyFrameDiscriminator = IdentityHelper.WriteDiscriminator(typeof(KeyFrame<float>));
            hints.Add(
                "Animate through Animations.<Property>.KeyFrames. Use the angle-bracket $type form shown here, NOT the reflection 'Name`1[[...]]' form: for a float property, Animations.<Property> = { \"$type\": \""
                + animationDiscriminator
                + "\", \"KeyFrames\": [ { \"$type\": \""
                + keyFrameDiscriminator
                + "\", \"KeyTime\": \"00:00:00\", \"Value\": 0, \"Easing\": \"[Beutl.Engine]Beutl.Animation.Easings:CubicEaseOut\" } ] }. Substitute this property's value type for the <...> generic argument. UseGlobalClock=false uses Element-local KeyTime values, and UseGlobalClock=true uses scene timeline KeyTime values. KeyTime is a time, so it also takes seconds, as a number such as 0.5.");
        }

        return hints.Count == 0 ? null : string.Join(" ", hints);
    }

    private static string? FindJsonConverter(IProperty property, Attribute[] attributes)
    {
        JsonConverterAttribute? converter = attributes
            .OfType<JsonConverterAttribute>()
            .FirstOrDefault();
        converter ??= property.ValueType.GetCustomAttribute<JsonConverterAttribute>();

        Type? converterType = converter?.ConverterType;
        if (converterType is null)
        {
            Type valueType = Nullable.GetUnderlyingType(property.ValueType) ?? property.ValueType;
            if (valueType == typeof(Vector2)
                || valueType == typeof(Vector3)
                || valueType == typeof(Vector4)
                || valueType == typeof(Quaternion))
            {
                converterType = JsonHelper.SerializerOptions.Converters
                    .FirstOrDefault(candidate => candidate.CanConvert(valueType))
                    ?.GetType();
            }
        }

        return converterType?.FullName ?? converterType?.Name;
    }

    private static bool Matches(string? typeFilter, Type type, string discriminator)
    {
        return string.IsNullOrWhiteSpace(typeFilter)
               || MatchesName(typeFilter, type, discriminator)
               || (typeFilter.Contains(',')
                   && SplitTypeList(typeFilter).Any(name => MatchesName(name, type, discriminator)));
    }

    private static string[] SplitTypeList(string typeFilter)
        => typeFilter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool MatchesName(string name, Type type, string discriminator)
    {
        return string.Equals(name, discriminator, StringComparison.Ordinal)
               || string.Equals(name, type.FullName, StringComparison.Ordinal)
               || string.Equals(name, type.Name, StringComparison.Ordinal)
               || (s_typeAliases.TryGetValue(name.Trim(), out string[]? aliases)
                   && aliases.Contains(type.Name, StringComparer.Ordinal));
    }

    private static bool MatchesCategory(string? categoryFilter, string category)
    {
        if (string.IsNullOrWhiteSpace(categoryFilter))
        {
            return true;
        }

        string normalizedFilter = NormalizeCategoryToken(categoryFilter);
        return string.Equals(normalizedFilter, NormalizeCategoryToken(category), StringComparison.Ordinal);
    }

    private static (string? TypeFilter, string? CategoryFilter) NormalizeFilters(string? typeFilter, string? categoryFilter)
    {
        if (string.IsNullOrWhiteSpace(typeFilter) && IsTextCategoryAlias(categoryFilter))
        {
            return (categoryFilter, null);
        }

        return (typeFilter, categoryFilter);
    }

    private static bool IsTextCategoryAlias(string? categoryFilter)
    {
        if (string.IsNullOrWhiteSpace(categoryFilter))
        {
            return false;
        }

        string trimmed = categoryFilter.Trim();
        return s_categoryAliases.Any(alias => alias.Target == nameof(TextBlock)
                                              && string.Equals(trimmed, alias.Alias, StringComparison.OrdinalIgnoreCase));
    }

    internal static IReadOnlyDictionary<string, string> CreateListedCategoryAliases()
        => s_categoryAliases
            .Where(alias => alias.Listed)
            .ToDictionary(alias => alias.Alias, alias => alias.Target, StringComparer.OrdinalIgnoreCase);

    private static string SimplifyCategory(string category)
    {
        int index = category.LastIndexOf('.');
        return index >= 0 ? category[(index + 1)..] : category;
    }

    private static string NormalizeCategoryToken(string category)
    {
        string token = SimplifyCategory(category).Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        return s_categoryTokens.GetValueOrDefault(token, token);
    }

    private static RangeDescriptor? TryCreateRange(RangeAttribute? range)
    {
        if (range is null)
        {
            return null;
        }

        return TryToDouble(range.Minimum, out double min) && TryToDouble(range.Maximum, out double max)
            ? new RangeDescriptor(min, max)
            : null;
    }

    private static bool TryToDouble(object value, out double result)
    {
        try
        {
            result = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            return true;
        }
        catch (FormatException)
        {
            result = default;
            return false;
        }
        catch (InvalidCastException)
        {
            result = default;
            return false;
        }
    }

    // A property declared as a base class says nothing about what can go in it, and agents went to
    // Beutl's source to find names such as Cube3D. Families too large to repeat on every property
    // (effects, drawables) have listings of their own.
    private sealed class ConcreteTypeLookup(IEnumerable<Type> types)
    {
        private const int MaxListed = 24;

        private readonly Type[] _types =
        [
            .. types.Where(type => !type.IsAbstract).Distinct(),
        ];

        private readonly Dictionary<Type, IReadOnlyList<string>?> _byBase = [];

        public IReadOnlyList<string>? Find(Type declaredType)
        {
            if (!declaredType.IsAbstract)
            {
                return null;
            }

            if (!_byBase.TryGetValue(declaredType, out IReadOnlyList<string>? names))
            {
                string[] matches = [.. _types.Where(declaredType.IsAssignableFrom).Select(type => type.Name).Order(StringComparer.Ordinal)];
                names = matches.Length is > 0 and <= MaxListed ? matches : null;
                _byBase[declaredType] = names;
            }

            return names;
        }
    }

    private sealed record ExampleSpec(
        DeclarativeExample Example,
        IReadOnlyList<string> Categories,
        IReadOnlyList<string> TypeTokens,
        IReadOnlyList<string> Tags);

    private sealed record EffectRecipeSpec(
        EffectRecipeSummary Summary,
        JsonObject Patch);

    private sealed record EffectMetadata(
        IReadOnlyList<string> IntentTags,
        IReadOnlyList<string> Notes);
}
