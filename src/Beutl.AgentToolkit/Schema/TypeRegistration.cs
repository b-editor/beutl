using Beutl.Animation.Easings;
using Beutl.Audio.Effects;
using Beutl.Audio.Effects.Equalizer;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.AgentToolkit.Schema;

// The types the schema describes besides those in LibraryService. The toolkit keeps them itself: the editor lists
// every LibraryService item in its Library tab and timeline menu, where these raw type names do not belong.
public static class TypeRegistration
{
    private static readonly object s_lock = new();
    private static readonly List<(string Format, Type Type)> s_types = [];
    private static readonly Dictionary<Type, string> s_descriptions = [];
    private static bool s_registered;

    internal static IReadOnlyList<(string Format, Type Type)> Types
    {
        get
        {
            EnsureRegistered();
            return s_types;
        }
    }

    internal static string? FindDescription(Type type) => s_descriptions.GetValueOrDefault(type);

    public static LibraryService CreateLibraryService()
    {
        var library = new LibraryService();
        LibraryRegistrar.RegisterAll(library);
        EnsureRegistered();
        return library;
    }

    public static void EnsureRegistered()
    {
        lock (s_lock)
        {
            if (s_registered)
            {
                return;
            }

            RegisterTransforms();
            RegisterFilterEffects();
            RegisterAudioEffects();
            RegisterBrushes();
            RegisterPens();
            RegisterGeometries();
            RegisterEasings();
            RegisterEngineObjects();
            RegisterElement();
            RegisterTimelineLayer();
            RegisterMarkers();
            RegisterSceneInput();
            DescribeNodeGraphs();

            s_registered = true;
        }
    }

    private static void RegisterTransforms()
    {
        Register<TransformGroup>(KnownLibraryItemFormats.Transform);
        Register<MatrixTransform>(KnownLibraryItemFormats.Transform);
    }

    private static void RegisterFilterEffects()
    {
        Register<FilterEffectGroup>(KnownLibraryItemFormats.FilterEffect);
    }

    private static void RegisterAudioEffects()
    {
        Register<AudioEffectGroup>(KnownLibraryItemFormats.AudioEffect);
    }

    private static void RegisterBrushes()
    {
        Register<SolidColorBrush>(KnownLibraryItemFormats.Brush);
        Register<LinearGradientBrush>(KnownLibraryItemFormats.Brush);
        Register<RadialGradientBrush>(KnownLibraryItemFormats.Brush);
        Register<ConicGradientBrush>(KnownLibraryItemFormats.Brush);
        Register<PerlinNoiseBrush>(KnownLibraryItemFormats.Brush);
        Register<ImageBrush>(KnownLibraryItemFormats.Brush);
        Register<DrawableBrush>(KnownLibraryItemFormats.Brush);
    }

    private static void RegisterPens()
    {
        Register<Pen>(KnownLibraryItemFormats.Pen);
    }

    private static void RegisterGeometries()
    {
        Register<PathGeometry>(KnownLibraryItemFormats.Geometry);
    }

    private static void RegisterEasings()
    {
        Register<LinearEasing>(KnownLibraryItemFormats.Easing);
        Register<HoldEasing>(KnownLibraryItemFormats.Easing);
        Register<SineEaseIn>(KnownLibraryItemFormats.Easing);
        Register<SineEaseOut>(KnownLibraryItemFormats.Easing);
        Register<SineEaseInOut>(KnownLibraryItemFormats.Easing);
        Register<QuadraticEaseIn>(KnownLibraryItemFormats.Easing);
        Register<QuadraticEaseOut>(KnownLibraryItemFormats.Easing);
        Register<QuadraticEaseInOut>(KnownLibraryItemFormats.Easing);
        Register<CubicEaseIn>(KnownLibraryItemFormats.Easing);
        Register<CubicEaseOut>(KnownLibraryItemFormats.Easing);
        Register<CubicEaseInOut>(KnownLibraryItemFormats.Easing);
        Register<QuarticEaseIn>(KnownLibraryItemFormats.Easing);
        Register<QuarticEaseOut>(KnownLibraryItemFormats.Easing);
        Register<QuarticEaseInOut>(KnownLibraryItemFormats.Easing);
        Register<QuinticEaseIn>(KnownLibraryItemFormats.Easing);
        Register<QuinticEaseOut>(KnownLibraryItemFormats.Easing);
        Register<QuinticEaseInOut>(KnownLibraryItemFormats.Easing);
        Register<CircularEaseIn>(KnownLibraryItemFormats.Easing);
        Register<CircularEaseOut>(KnownLibraryItemFormats.Easing);
        Register<CircularEaseInOut>(KnownLibraryItemFormats.Easing);
        Register<ExponentialEaseIn>(KnownLibraryItemFormats.Easing);
        Register<ExponentialEaseOut>(KnownLibraryItemFormats.Easing);
        Register<ExponentialEaseInOut>(KnownLibraryItemFormats.Easing);
        Register<BackEaseIn>(KnownLibraryItemFormats.Easing);
        Register<BackEaseOut>(KnownLibraryItemFormats.Easing);
        Register<BackEaseInOut>(KnownLibraryItemFormats.Easing);
        Register<BounceEaseIn>(KnownLibraryItemFormats.Easing);
        Register<BounceEaseOut>(KnownLibraryItemFormats.Easing);
        Register<BounceEaseInOut>(KnownLibraryItemFormats.Easing);
        Register<ElasticEaseIn>(KnownLibraryItemFormats.Easing);
        Register<ElasticEaseOut>(KnownLibraryItemFormats.Easing);
        Register<ElasticEaseInOut>(KnownLibraryItemFormats.Easing);
        Register<SplineEasing>(KnownLibraryItemFormats.Easing);
        Register<SpringEasing>(KnownLibraryItemFormats.Easing);
        s_descriptions[typeof(SpringEasing)] =
            "A spring easing: a damped harmonic oscillator answering the step to the new value, so it can overshoot and oscillate before settling. "
            + "Give it by the bare name \"SpringEasing\" for the defaults (Mass 1, Stiffness 100, Damping 10, InitialVelocity 0), or as a parameterized object "
            + "{\"$type\": \"[Beutl.Engine]Beutl.Animation.Easings:SpringEasing\", \"Mass\": 1, \"Stiffness\": 100, \"Damping\": 10, \"InitialVelocity\": 0} "
            + "in a keyframe's Easing. Mass and Stiffness must be finite and greater than 0, Damping finite and 0 or more, and InitialVelocity finite; "
            + "omitted parameters take their defaults. Lower Damping oscillates more; Stiffness/Mass sets how fast it settles. "
            + "Stiffness/Damping presets with Mass 1: 300/35 crisp without overshoot, 300/24 about 5% overshoot, 200/15 playful with about 14%.";
    }

    private static void RegisterEngineObjects()
    {
        Register<GradientStop>(KnownLibraryItemFormats.EngineObject);
        Register<FontVariation>(KnownLibraryItemFormats.EngineObject);
        Register<NumberScriptParameter>(KnownLibraryItemFormats.EngineObject);
        Register<ColorScriptParameter>(KnownLibraryItemFormats.EngineObject);
        Register<PointScriptParameter>(KnownLibraryItemFormats.EngineObject);
        Register<BooleanScriptParameter>(KnownLibraryItemFormats.EngineObject);
        Register<TextScriptParameter>(KnownLibraryItemFormats.EngineObject);
        Register<ImageScriptParameter>(KnownLibraryItemFormats.EngineObject);
        // The values of an HTML clip's page, which the schema hint of HtmlClip.Variables names.
        Register<HtmlTextVariable>(KnownLibraryItemFormats.EngineObject);
        Register<HtmlNumberVariable>(KnownLibraryItemFormats.EngineObject);
        Register<HtmlColorVariable>(KnownLibraryItemFormats.EngineObject);
        Register<HtmlBooleanVariable>(KnownLibraryItemFormats.EngineObject);
        Register<EqualizerBand>(KnownLibraryItemFormats.EngineObject);
        Register<PathFigure>(KnownLibraryItemFormats.EngineObject);
        Register<LineSegment>(KnownLibraryItemFormats.EngineObject);
        Register<ArcSegment>(KnownLibraryItemFormats.EngineObject);
        Register<ConicSegment>(KnownLibraryItemFormats.EngineObject);
        Register<CubicBezierSegment>(KnownLibraryItemFormats.EngineObject);
        Register<QuadraticBezierSegment>(KnownLibraryItemFormats.EngineObject);
        Register<DisplacementMapTranslateTransform>(KnownLibraryItemFormats.EngineObject);
        Register<DisplacementMapScaleTransform>(KnownLibraryItemFormats.EngineObject);
        Register<DisplacementMapRotationTransform>(KnownLibraryItemFormats.EngineObject);
        Register<GraphModel>(KnownLibraryItemFormats.EngineObject);
        Register<Group3D>(KnownLibraryItemFormats.EngineObject);
        Register<PerspectiveCamera>(KnownLibraryItemFormats.EngineObject);
        Register<OrthographicCamera>(KnownLibraryItemFormats.EngineObject);
        Register<BasicMaterial>(KnownLibraryItemFormats.EngineObject);
        Register<PBRMaterial>(KnownLibraryItemFormats.EngineObject);
        Register<UnlitMaterial>(KnownLibraryItemFormats.EngineObject);
        Register<TransparentMaterial>(KnownLibraryItemFormats.EngineObject);
        Register<EquirectangularSkybox>(KnownLibraryItemFormats.EngineObject);
        Register<CubemapSkybox>(KnownLibraryItemFormats.EngineObject);
        Register<ProceduralSkybox>(KnownLibraryItemFormats.EngineObject);
        Register<ImageTextureSource>(KnownLibraryItemFormats.EngineObject);
        Register<DrawableTextureSource>(KnownLibraryItemFormats.EngineObject);
        Register<BarSpectrumShape>(KnownLibraryItemFormats.EngineObject);
        Register<FilledAreaSpectrumShape>(KnownLibraryItemFormats.EngineObject);
        Register<LineSpectrumShape>(KnownLibraryItemFormats.EngineObject);
        Register<MirroredBarsSpectrumShape>(KnownLibraryItemFormats.EngineObject);
        Register<RadialSpectrumShape>(KnownLibraryItemFormats.EngineObject);
        Register<BlockWaveformShape>(KnownLibraryItemFormats.EngineObject);
        Register<DotsWaveformShape>(KnownLibraryItemFormats.EngineObject);
        Register<FilledEnvelopeWaveformShape>(KnownLibraryItemFormats.EngineObject);
        Register<FilledMirrorWaveformShape>(KnownLibraryItemFormats.EngineObject);
        Register<LineWaveformShape>(KnownLibraryItemFormats.EngineObject);
        Register<MinMaxBarWaveformShape>(KnownLibraryItemFormats.EngineObject);
        Register<RadialWaveformShape>(KnownLibraryItemFormats.EngineObject);
    }

    // Not an engine object, but documents write its timing and track matte fields directly.
    private static void RegisterElement()
    {
        Register<Element>(typeof(Element).FullName!);
        s_descriptions[typeof(Element)] =
            "A timeline clip. Use '$type': '[Beutl.ProjectSystem]:Element' only for new entries in Elements; put concrete drawable/effect/brush/transform objects under Objects using discriminators returned by get_schema. EnterTransition and ExitTransition take a ClipTransition from get_schema(category=transition). For structure, call get_examples(name: 'insert-new-element-skeleton').";
    }

    private static void RegisterTimelineLayer()
    {
        Register<TimelineLayer>(typeof(TimelineLayer).FullName!);
        s_descriptions[typeof(TimelineLayer)] =
            "The settings of one row of the timeline, an entry of Scene.Layers. ZIndex is the row, the same number as the ZIndex of the Elements on it, and Name is what the row is called. "
            + "A row needs an entry only to have a name, a color, or to be locked, muted or soloed; keep one entry per ZIndex. "
            + "Add one with the patch {\"Layers\":[{\"ZIndex\": 0, \"Name\": \"Titles\"}]}; $type may be left out. Change an existing entry by its Id, which read_document returns in Layers.";
    }

    private static void RegisterMarkers()
    {
        Register<SceneMarker>(typeof(Marker).FullName!);
        s_descriptions[typeof(SceneMarker)] =
            "A marker on the scene timeline (Scene.Markers). Time counts from timeline zero. Set Position (\"X, Y\" in scene pixels) to pin it to a point of the preview frame, or leave Position null for a time-only marker. Prefer list_markers, add_marker, edit_marker, and remove_marker for reading and editing markers.";

        Register<ElementMarker>(typeof(Marker).FullName!);
        s_descriptions[typeof(ElementMarker)] =
            "A marker on a timeline Element or one of its objects' properties (Element.Markers). Time counts from the element's Start. Set both ObjectId and PropertyName to attach it to a property of an object inside the same element, or leave both null for an element marker. Prefer list_markers, add_marker, edit_marker, and remove_marker for reading and editing markers.";
    }

    private static void RegisterSceneInput()
    {
        Register<SceneInput>(typeof(SceneInput).FullName!);
        s_descriptions[typeof(SceneInput)] =
            "A named value of a scene that the properties of the scene's objects can link to (Scene.Inputs). "
            + "Holder is an object of the type that has the property, written with its usual $type; PropertyNames names the properties of Holder that are the value. "
            + "A property links to it through an entry in its object's Expressions: { \"ObjectId\": \"<the holder's Id>\", \"PropertyPath\": \"<the property's name>\" }. "
            + "Read or change the value on Holder.";

        Register<SceneInputValue>(typeof(SceneInputValue).FullName!);
        s_descriptions[typeof(SceneInputValue)] =
            "A value that one placement gives to an input of the scene that its SceneDrawable draws or its SceneSound plays (SceneDrawable.InputValues, SceneSound.InputValues). "
            + "The picture and the sound of a scene are placed by an object each, with values of their own: give one for a sound, such as a volume or an audio file, to the SceneSound. "
            + "InputId is the Id of the SceneInput it replaces for that placement. "
            + "Holder is an object of the type that has the property, written with its usual $type; PropertyNames names the properties of Holder that are the value. "
            + "Read or change the value on Holder.";
    }

    // Their Model is a node graph, whose nodes connect by port Ids that a document cannot know before the ports exist.
    private static void DescribeNodeGraphs()
    {
        const string tools = "Build and change its graph with edit_node_graph and read it with read_node_graph, rather than through Model in apply_edit; get_node_graph_guide has the contract and examples.";
        s_descriptions[typeof(NodeGraphFilterEffect)] = $"An effect that a node graph computes, such as GLSL shader passes with several inputs and intermediate images, without C#. A new one holds an empty graph, which passes its layer through. {tools}";
        s_descriptions[typeof(NodeGraphDrawable)] = $"A drawable whose content a node graph makes. A new one holds an empty graph, which draws nothing. {tools}";
        s_descriptions[typeof(GraphModel)] = $"The node graph of a NodeGraphFilterEffect or a NodeGraphDrawable. {tools}";
    }

    private static void Register<T>(string format) => s_types.Add((format, typeof(T)));
}
