using System.Numerics;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.Animation;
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
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.ProjectSystem;
using static Beutl.AgentToolkit.Schema.SamplePatchBuilder;

namespace Beutl.AgentToolkit.Schema;

public sealed partial class SchemaGenerator
{
    private static readonly TimeSpan s_exampleElementLength = TimeSpan.FromSeconds(8);

    private static DeclarativeExample CreateNewElementSkeletonExample()
    {
        string elementType = IdentityHelper.WriteDiscriminator(typeof(Element));
        string textType = IdentityHelper.WriteDiscriminator(typeof(TextBlock));

        return new DeclarativeExample(
            "insert-new-element-skeleton",
            "Minimal structure-only patch for inserting one new timeline Element with one new TextBlock object. Use this to copy the required Element/Object $type shape without cloning a full-scene starter. Omit Id for genuinely new Elements and Objects; keep Id only when modifying an existing parent.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        ["$type"] = elementType,
                        [nameof(CoreObject.Name)] = "new-text-element",
                        [nameof(Element.Start)] = TimeSpan.Zero.ToString("c"),
                        [nameof(Element.Length)] = TimeSpan.FromSeconds(2).ToString("c"),
                        [nameof(Element.ZIndex)] = 10,
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject
                            {
                                ["$type"] = textType,
                                [nameof(CoreObject.Name)] = "new-text",
                                [nameof(TextBlock.Text)] = "Title",
                            }
                        ),
                    }
                ),
            }
        );
    }

    private static DeclarativeExample CreateScriptDrawableExample()
    {
        var drawable = new CSharpScriptDrawable
        {
            Name = { Value = "Animated line" },
            Script =
            {
                Value = """
                    Canvas.LineWidth = GetNumber("lineWidth");
                    Canvas.StrokeStyle = GetColor("lineColor");
                    Canvas.LineCap = StrokeCap.Round;
                    float start = Width / 8;
                    float end = Lerp(start, Width - start, Clamp(Progress, 0f, 1f));
                    Canvas.BeginPath();
                    Canvas.MoveTo(start, Height / 2);
                    Canvas.LineTo(end, Height / 2);
                    Canvas.Stroke();
                    """,
            },
            Parameters =
            {
                new NumberScriptParameter { Name = { Value = "lineWidth" }, Value = { Value = 8 } },
                new ColorScriptParameter { Name = { Value = "lineColor" }, Value = { Value = Colors.CornflowerBlue } },
            },
        };
        Element element = CreateElement("Line draw-on", zIndex: 10, TimeSpan.FromSeconds(2), drawable);

        return new DeclarativeExample(
            "insert-script-drawable",
            "Draws a line across the scene as Progress increases. Change lineWidth and lineColor in Parameters to customize the stroke.",
            new JsonObject { ["Elements"] = new JsonArray(SerializeWithoutIds(element)) }
        );
    }

    // The page of the example below, which its description holds and the tests write to a file.
    private const string PageSketch = """
        <!doctype html>
        <html data-composition-variables='[
          {"id":"title","type":"string","label":"Title","default":"Launch day"},
          {"id":"titleSize","type":"number","label":"Title size","default":96},
          {"id":"accent","type":"color","label":"Accent color","default":"#3f34f0"},
          {"id":"showBar","type":"boolean","label":"Show the accent bar","default":true}
        ]'>
        <head>
        <style>
          body { margin: 0; padding: 120px; font-family: sans-serif; color: #fff; }
          #bar { width: 160px; height: 12px; background: var(--accent); }
          #title { font-size: calc(var(--titleSize) * 1px); }
        </style>
        </head>
        <body>
        <div id="bar"></div>
        <h1 id="title" data-var-text="title">Launch day</h1>
        <script>
          const v = window.__hyperframes.getVariables();
          document.getElementById("bar").style.display = v.showBar ? "" : "none";
          window.__hf = { duration: 4, seek(t) { document.getElementById("title").style.opacity = Math.min(1, t * 2); } };
        </script>
        </body>
        </html>
        """;

    private static DeclarativeExample CreateHtmlClipExample()
    {
        string elementType = IdentityHelper.WriteDiscriminator(typeof(Element));
        string htmlClipType = IdentityHelper.WriteDiscriminator(typeof(HtmlClip));

        return new DeclarativeExample(
            "insert-html-clip",
            "Minimal patch for one Element that draws an HTML page you wrote. Save the file below as card.html and set Source to its absolute path (a folder that holds index.html works too); the page follows the HyperFrames contract, window.__hf = { duration, seek(t) }, where t is in seconds from the Element's start. The page declares variables in data-composition-variables and uses them with data-var-text, data-var-src, var(--id) or getVariables(), and the clip gets one for each. Set the Element's Length to the time the page should show: the page's own duration does not set it. What the page leaves empty is transparent, so Elements below it show through. New Elements and Objects omit Id.\n\n"
                + PageSketch,
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        ["$type"] = elementType,
                        [nameof(CoreObject.Name)] = "html-clip",
                        [nameof(Element.Start)] = TimeSpan.Zero.ToString("c"),
                        [nameof(Element.Length)] = TimeSpan.FromSeconds(4).ToString("c"),
                        [nameof(Element.ZIndex)] = 10,
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject
                            {
                                ["$type"] = htmlClipType,
                                [nameof(CoreObject.Name)] = "page",
                                [nameof(HtmlClip.Source)] = "<absolute path of card.html, such as /path/to/card.html>",
                            }
                        ),
                    }
                ),
            }
        );
    }

    // The composition of the example below, which its description holds and the tests write to a file.
    private const string CompositionSketch = """
        <!doctype html>
        <html data-composition-variables='[
          {"id":"title","type":"string","label":"Title","default":"Title"},
          {"id":"titleSize","type":"number","label":"Title size","default":96},
          {"id":"caption","type":"string","label":"Caption","default":"Caption"},
          {"id":"background","type":"color","label":"Background color","default":"#101820"},
          {"id":"logoColor","type":"color","label":"Logo color","default":"#3f34f0"},
          {"id":"showLogo","type":"boolean","label":"Show the logo","default":true}
        ]'>
        <head>
        <style>
          #root { position: relative; width: 1280px; height: 720px; font-family: sans-serif; color: #fff; }
          .clip { position: absolute; margin: 0; }
          #backdrop { inset: 0; background: var(--background); }
          #title { left: 120px; top: 260px; font-size: calc(var(--titleSize) * 1px); }
          #logo { right: 80px; top: 60px; width: 120px; height: 120px; border-radius: 24px; background: var(--logoColor); }
          #caption { left: 120px; bottom: 80px; font-size: 36px; color: #cbd5e1; }
        </style>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="8" data-width="1280" data-height="720">
          <div id="backdrop" class="clip" data-start="0" data-duration="8" data-track-index="1"></div>
          <h1 id="title" class="clip" data-start="0.5" data-duration="4" data-track-index="2" data-var-text="title">Title</h1>
          <div id="logo" class="clip" data-start="1" data-duration="6.5" data-track-index="3"></div>
          <p id="caption" class="clip" data-start="2" data-duration="5" data-track-index="4" data-var-text="caption">Caption</p>
        </div>
        <script>
          const v = window.__hyperframes.getVariables();
          document.getElementById("logo").style.display = v.showLogo ? "" : "none";
          window.__hf = { duration: 8, seek(t) { document.getElementById("title").style.opacity = Math.min(1, Math.max(0, (t - 0.5) * 2)); } };
        </script>
        </body>
        </html>
        """;

    private static DeclarativeExample CreateHtmlCompositionExample()
    {
        string elementType = IdentityHelper.WriteDiscriminator(typeof(Element));
        string htmlClipType = IdentityHelper.WriteDiscriminator(typeof(HtmlClip));

        return new DeclarativeExample(
            "insert-html-composition",
            "Minimal patch for a composition: one HTML file whose top-level elements carry data-start, data-duration and data-track-index, written as HyperFrames compositions are. Save the file below as film.html and add one Element whose HtmlClip has it as Source, as this patch does. When apply_edit returns, the scene holds your Element as the page without its clips, on row 10 (its background and whatever is outside the clips), and an Element for each of the four clips, at the start and length the file gives and on the row its data-track-index asks for, counted up from the row of the page: backdrop on row 12, title on row 13, logo on row 14 and caption on row 15. createdIds names them. The page declares variables in data-composition-variables and uses them with data-var-text, data-var-src, var(--id) or getVariables(), and the page and each clip get one for each. The markup and styles show which clip uses which variable: data-var-text and var(--id). A person can then move, trim and restack each clip on the timeline and change a variable, and Beutl writes that back to data-start, data-duration, data-track-index and the variable's default. The Element's Length is the page's: set it to the composition's duration. Source is the absolute path of the file. New Elements and Objects omit Id.\n\n"
                + CompositionSketch,
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        ["$type"] = elementType,
                        [nameof(CoreObject.Name)] = "film",
                        [nameof(Element.Start)] = TimeSpan.Zero.ToString("c"),
                        [nameof(Element.Length)] = TimeSpan.FromSeconds(8).ToString("c"),
                        [nameof(Element.ZIndex)] = 10,
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject
                            {
                                ["$type"] = htmlClipType,
                                [nameof(CoreObject.Name)] = "page",
                                [nameof(HtmlClip.Source)] = "<absolute path of film.html, such as /path/to/film.html>",
                            }
                        ),
                    }
                ),
            }
        );
    }

    private static DeclarativeExample CreateGeometryShapePathExample()
    {
        string elementType = IdentityHelper.WriteDiscriminator(typeof(Element));
        string geometryShapeType = IdentityHelper.WriteDiscriminator(typeof(GeometryShape));
        string pathGeometryType = IdentityHelper.WriteDiscriminator(typeof(PathGeometry));
        string pathFigureType = IdentityHelper.WriteDiscriminator(typeof(PathFigure));
        string lineSegmentType = IdentityHelper.WriteDiscriminator(typeof(LineSegment));
        string solidBrushType = IdentityHelper.WriteDiscriminator(typeof(SolidColorBrush));

        return new DeclarativeExample(
            "insert-new-geometry-shape-path",
            "Minimal patch for a bespoke vector GeometryShape built from a typed PathGeometry. Reach for GeometryShape instead of RectShape/EllipseShape when you need arrows, chevrons, brackets, crop marks, icons, or letter fragments. Paths are authored as typed segment objects, NOT an SVG path string: a PathGeometry holds Figures, each PathFigure has a StartPoint plus Segments of LineSegment/CubicBezierSegment/QuadraticBezierSegment/ConicSegment/ArcSegment; Point values serialize as 'x, y'. GeometryShape sizes to its geometry bounds (no Width/Height), and the drawn center lands at the alignment-resolved center plus the path bounds origin — author coordinates with the artwork's top-left at (0, 0) as this example does, never centered on (0, 0). This example draws a closed right-pointing play/arrow triangle; add more Figures, set IsClosed=false for open strokes with a Pen, or swap LineSegment for CubicBezierSegment (ControlPoint1/ControlPoint2/EndPoint) to get curves. New Elements and Objects omit Id.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        ["$type"] = elementType,
                        [nameof(CoreObject.Name)] = "geometry-arrow-element",
                        [nameof(Element.Start)] = TimeSpan.Zero.ToString("c"),
                        [nameof(Element.Length)] = TimeSpan.FromSeconds(2).ToString("c"),
                        [nameof(Element.ZIndex)] = 15,
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject
                            {
                                ["$type"] = geometryShapeType,
                                [nameof(CoreObject.Name)] = "geometry-arrow",
                                [nameof(Shape.Fill)] = new JsonObject
                                {
                                    ["$type"] = solidBrushType,
                                    [nameof(SolidColorBrush.Color)] = "#ff3f34f0",
                                },
                                [nameof(GeometryShape.Data)] = new JsonObject
                                {
                                    ["$type"] = pathGeometryType,
                                    [nameof(PathGeometry.Figures)] = new JsonArray(
                                        new JsonObject
                                        {
                                            ["$type"] = pathFigureType,
                                            [nameof(PathFigure.StartPoint)] = "0, 0",
                                            [nameof(PathFigure.IsClosed)] = true,
                                            [nameof(PathFigure.Segments)] = new JsonArray(
                                                new JsonObject
                                                {
                                                    ["$type"] = lineSegmentType,
                                                    [nameof(LineSegment.Point)] = "100, 55",
                                                },
                                                new JsonObject
                                                {
                                                    ["$type"] = lineSegmentType,
                                                    [nameof(LineSegment.Point)] = "0, 110",
                                                }
                                            ),
                                        }
                                    ),
                                },
                            }
                        ),
                    }
                ),
            }
        );
    }

    private static DeclarativeExample CreateNewAnimatedTextElementExample()
    {
        string elementType = IdentityHelper.WriteDiscriminator(typeof(Element));
        string textType = IdentityHelper.WriteDiscriminator(typeof(TextBlock));
        JsonObject opacityAnimation = CreateFloatAnimationWithLocalClock(
            (0, 0, typeof(LinearEasing)),
            (0.35, 100, typeof(SineEaseOut)),
            (1.65, 100, typeof(LinearEasing)),
            (2, 0, typeof(LinearEasing))
        );

        return new DeclarativeExample(
            "insert-new-animated-text-keyframes",
            "Minimal patch for inserting one new TextBlock object with a valid KeyFrameAnimation<float> on Opacity. New Elements and Objects omit Id; use schema-returned discriminators and keep UseGlobalClock=false key times inside Element.Length.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        ["$type"] = elementType,
                        [nameof(CoreObject.Name)] = "animated-text-element",
                        [nameof(Element.Start)] = TimeSpan.Zero.ToString("c"),
                        [nameof(Element.Length)] = TimeSpan.FromSeconds(2).ToString("c"),
                        [nameof(Element.ZIndex)] = 20,
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject
                            {
                                ["$type"] = textType,
                                [nameof(CoreObject.Name)] = "animated-text",
                                [nameof(TextBlock.Text)] = "Animated",
                                ["Animations"] = new JsonObject { ["Opacity"] = opacityAnimation },
                            }
                        ),
                    }
                ),
            }
        );
    }

    private static DrawableGroup CreateCameraRigGroup(string name)
    {
        return new DrawableGroup
        {
            Name = { Value = name },
            Transform =
            {
                Value = new TransformGroup { Children = { new TranslateTransform(0, 0), new ScaleTransform() } },
            },
        };
    }

    private static JsonObject GetFlowGroupJson(JsonObject elementJson)
    {
        string groupDiscriminator = IdentityHelper.WriteDiscriminator(typeof(DrawableGroup));
        return ((JsonArray)elementJson[nameof(Element.Objects)]!)
            .OfType<JsonObject>()
            .Single(obj =>
                string.Equals(obj["$type"]?.GetValue<string>(), groupDiscriminator, StringComparison.Ordinal)
            );
    }

    private static void AddCameraRigPushInAnimations(JsonObject rigJson)
    {
        JsonObject scaleJson = GetTransformChildJson(rigJson, typeof(ScaleTransform));
        AddFloatAnimation(
            scaleJson,
            nameof(ScaleTransform.Scale),
            (0, 100, typeof(SineEaseInOut)),
            (8, 106, typeof(SineEaseInOut))
        );
        JsonObject translateJson = GetTransformChildJson(rigJson, typeof(TranslateTransform));
        AddFloatAnimation(
            translateJson,
            nameof(TranslateTransform.X),
            (0, 0, typeof(SineEaseInOut)),
            (8, -48, typeof(SineEaseInOut))
        );
    }

    private static DeclarativeExample CreateCameraRigPushInExample()
    {
        DrawableGroup rig = CreateCameraRigGroup("[role:camera-rig] Shot 1 camera");
        var title = new TextBlock
        {
            Name = { Value = "Shot 1 hero title" },
            Text = { Value = "Camera move" },
            Size = { Value = 96 },
            Fill = { Value = new SolidColorBrush(Colors.White) },
        };

        Element element = CreateElement("[role:camera-rig] Shot 1 rig", zIndex: 10, s_exampleElementLength, title);
        element.AddObject(rig);
        JsonObject elementJson = SerializeWithoutIds(element);
        AddCameraRigPushInAnimations(GetFlowGroupJson(elementJson));

        return new DeclarativeExample(
            "insert-camera-rig-push-in",
            "Camera move for a 2D shot with a single input, using same-Element flow; with more than one object use insert-camera-rig-portal so each keeps its own timeline row. Element.Objects contains the title, PortalObject(Count=0, Clear=false), then the [role:camera-rig] DrawableGroup with empty Children. The group consumes the earlier drawable; author the input in Element.Objects rather than in the group's Children. Keep the portal immediately before the group. Count=0 pulls no timeline rows and Clear=false retains the earlier object. Animate the rig's TransformGroup for a slow eased push-in (ScaleTransform.Scale 100 -> 106, in percent) and slight pan (TranslateTransform.X; camera-left = rig-right). The input shares the Element's Start/Length. Keep locked background plates outside the rig in their own Elements.",
            new JsonObject { ["Elements"] = new JsonArray(elementJson) }
        );
    }

    private static DeclarativeExample CreateCameraRigPortalExample()
    {
        DrawableGroup rig = CreateCameraRigGroup("[role:camera-rig] Shot 2 camera");
        Element rigElement = CreateElement("[role:camera-rig] Shot 2 rig", zIndex: 10, s_exampleElementLength, rig);
        ((PortalObject)rigElement.Objects[0]).Count.Value = 2;

        Element plateElement = CreateElement(
            "[role:text-backing] Shot 2 title plate",
            zIndex: 11,
            s_exampleElementLength,
            new RectShape
            {
                Name = { Value = "[role:text-backing] Shot 2 title plate" },
                Width = { Value = 760 },
                Height = { Value = 240 },
                Fill = { Value = CreateLinearGradient("#ff1c2a4a", "#ff2f4a7a") },
            }
        );

        Element titleElement = CreateElement(
            "Shot 2 hero title",
            zIndex: 12,
            s_exampleElementLength,
            new TextBlock
            {
                Name = { Value = "Shot 2 hero title" },
                Text = { Value = "Camera move" },
                Size = { Value = 96 },
                Fill = { Value = new SolidColorBrush(Colors.White) },
            }
        );

        JsonObject rigJson = SerializeWithoutIds(rigElement);
        AddCameraRigPushInAnimations(GetFlowGroupJson(rigJson));

        return new DeclarativeExample(
            "insert-camera-rig-portal",
            "Camera move for a 2D shot using timeline flow, preferred so each input keeps its own timing and timeline row. The rig Element at ZIndex 10 holds PortalObject(Count=2) followed by a DrawableGroup with empty Children. Put the source drawables in Elements on the two rows below it (ZIndex 11 and 12), rather than in the group's Children. The portal pulls active Elements in the inclusive span rigZIndex+1..rigZIndex+Count out of normal composition, and the group consumes their output while each source keeps its own Start/Length. Count is a layer span, not an object count. Keep the rig active while its sources need grouping; sources render ungrouped outside that time. The same input arrangement applies to other IFlowOperators such as DrawableDecorator, SoundGroup, DrawableObject3D, and Scene3D, using their compatible input types. See insert-camera-rig-push-in for same-Element inputs and insert-scene3d-camera-rig for a 3D camera rig.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    rigJson,
                    SerializeWithoutIds(plateElement),
                    SerializeWithoutIds(titleElement)
                ),
            }
        );
    }

    private static DeclarativeExample CreateBrushAndEffectExample()
    {
        var brush = new LinearGradientBrush
        {
            GradientStops =
            {
                new GradientStop(Color.FromRgb(0x1a, 0xd8, 0xff), 0),
                new GradientStop(Color.FromRgb(0xff, 0x45, 0xb5), 1),
            },
        };

        var effects = new FilterEffectGroup { Children = { CreateBlur(8), CreateBrightness(115) } };

        return new DeclarativeExample(
            "apply-gradient-fill-and-effect-chain",
            "Patch snippet for applying a gradient brush and a filter effect chain to a drawable such as RectShape. Omit Id on new nested objects to insert them; include Ids from read_document to update or delete existing GradientStops and effect Children.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = "<element-id>",
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject
                            {
                                [nameof(CoreObject.Id)] = "<drawable-id>",
                                [nameof(Shape.Fill)] = SerializeWithoutIds(brush),
                                [nameof(Drawable.FilterEffect)] = SerializeWithoutIds(effects),
                            }
                        ),
                    }
                ),
            }
        );
    }

    private static DeclarativeExample CreateScene3DCubeAndLightsExample()
    {
        var scene3D = new Scene3D
        {
            Name = { Value = "3D scene" },
            AmbientIntensity = { Value = 0.25f },
            Camera =
            {
                Value = new PerspectiveCamera
                {
                    Position = { Value = new Vector3(0, -140, -820) },
                    Target = { Value = Vector3.Zero },
                    Up = { Value = -Vector3.UnitY },
                    FieldOfView = { Value = 55f },
                },
            },
        };
        Element sceneElement = CreateElement("3D scene", zIndex: 10, s_exampleElementLength, scene3D);
        ((PortalObject)sceneElement.Objects[0]).Count.Value = 3;

        var cube = new Cube3D
        {
            Name = { Value = "Hero cube" },
            Width = { Value = 200f },
            Height = { Value = 200f },
            Depth = { Value = 200f },
            Rotation = { Value = new Vector3(18f, 32f, 0f) },
            Material =
            {
                Value = new PBRMaterial
                {
                    Albedo = { Value = Color.Parse("#ff4a90e2") },
                    Metallic = { Value = 0.2f },
                    Roughness = { Value = 0.4f },
                },
            },
        };
        Element cubeElement = CreateElement("Hero cube", zIndex: 11, s_exampleElementLength, cube);

        var keyLight = new DirectionalLight3D
        {
            Name = { Value = "Key light" },
            Direction = { Value = new Vector3(0.5f, 1f, 1f) },
            Intensity = { Value = 1.5f },
            CastsShadow = { Value = true },
        };
        Element keyLightElement = CreateElement("Key light", zIndex: 12, s_exampleElementLength, keyLight);

        var fillLight = new PointLight3D
        {
            Name = { Value = "Fill light" },
            Position = { Value = new Vector3(-380f, -260f, -420f) },
            Color = { Value = Color.Parse("#ffffd9a8") },
            Intensity = { Value = 1.2f },
            Range = { Value = 3000f },
        };
        Element fillLightElement = CreateElement("Fill light", zIndex: 13, s_exampleElementLength, fillLight);

        return new DeclarativeExample(
            "insert-scene3d-cube-and-lights",
            "Minimal 3D scene setup using timeline portal flow: the Scene3D Element at ZIndex 10 holds PortalObject(Count=3) + Scene3D with a PerspectiveCamera, and pulls the Cube3D, DirectionalLight3D, and PointLight3D Elements from ZIndex 11..13 so each can be retimed independently. Beutl 3D uses +X right, +Y down, +Z away from the viewer (1 unit = 1 px at z = 0 for a 1080 px render height under the default camera at '0,0,-935.3074' with Up='0,-1,0'; other render heights scale proportionally). Inspect the evaluated hierarchy and projected bounds with read_scene3d; 3D rendering requires a GPU context.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    SerializeWithoutIds(sceneElement),
                    SerializeWithoutIds(cubeElement),
                    SerializeWithoutIds(keyLightElement),
                    SerializeWithoutIds(fillLightElement)
                ),
            }
        );
    }

    private static DeclarativeExample CreateScene3DCameraKeyframesExample()
    {
        var camera = new PerspectiveCamera
        {
            Position = { Value = new Vector3(0, 0, -935.3074f) },
            Target = { Value = Vector3.Zero },
            Up = { Value = -Vector3.UnitY },
            FieldOfView = { Value = 60f },
        };
        JsonObject cameraJson = SerializeWithoutIds(camera);
        AddVector3Animation(
            cameraJson,
            nameof(Camera3D.Position),
            (0, new Vector3(0, 0, -935.3074f), typeof(LinearEasing)),
            (4, new Vector3(280, -160, -760), typeof(SineEaseInOut)),
            (8, new Vector3(0, -60, -640), typeof(CubicEaseOut))
        );
        AddVector3Animation(
            cameraJson,
            nameof(Camera3D.Target),
            (0, Vector3.Zero, typeof(LinearEasing)),
            (8, new Vector3(0, -40, 0), typeof(SineEaseInOut))
        );
        JsonObject fovAnimation = CreateFloatAnimationWithLocalClock(
            (0, 60f, typeof(LinearEasing)),
            (8, 45f, typeof(SineEaseInOut))
        );
        ((JsonObject)cameraJson["Animations"]!)[nameof(PerspectiveCamera.FieldOfView)] = fovAnimation;

        return new DeclarativeExample(
            "animate-scene3d-camera-keyframes",
            "Targeted merge patch for animating a Scene3D's PerspectiveCamera across Position (Vector3), Target (Vector3), and FieldOfView (float). Replace <element-id> and <scene3d-id> with Ids from read_scene3d or read_document_summary. Keep Up='0,-1,0' because Beutl 3D uses +Y down. Keyframes also accept the compact $kf shorthand (e.g. {\"$kf\": [[0, \"0,0,-935.3074\"], [4, \"280,-160,-760\", \"SineEaseInOut\"]]}).",
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = "<element-id>",
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject
                            {
                                [nameof(CoreObject.Id)] = "<scene3d-id>",
                                [nameof(Scene3D.Camera)] = cameraJson,
                            }
                        ),
                    }
                ),
            }
        );
    }

    private static DeclarativeExample CreateSwap3DMaterialExample()
    {
        var material = new PBRMaterial
        {
            Albedo = { Value = Color.Parse("#ffe6b84c") },
            Metallic = { Value = 0.85f },
            Roughness = { Value = 0.22f },
            Emissive = { Value = Color.Parse("#ff1a0d00") },
            EmissiveIntensity = { Value = 0.4f },
        };

        return new DeclarativeExample(
            "swap-3d-material",
            "Targeted merge patch for replacing the Material of a direct Object3D inside Element.Objects (such as Cube3D, Sphere3D, or Extrusion3D). Replace <element-id> and <object3d-id> with Ids from read_scene3d. To override a MeshObject3D child inside Model3D.Children (or Group3D.Children), target the parent Model3D/Group3D Id in Element.Objects and nest the child Id under its Children array, through every Group3D that read_scene3d shows between them, instead of placing the child Id directly in Element.Objects. Omit Id on the new Material object so apply_edit swaps the material cleanly across PBRMaterial, BasicMaterial, UnlitMaterial, and TransparentMaterial.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = "<element-id>",
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject
                            {
                                [nameof(CoreObject.Id)] = "<object3d-id>",
                                [nameof(Object3D.Material)] = SerializeWithoutIds(material),
                            }
                        ),
                    }
                ),
            }
        );
    }

    private static DeclarativeExample CreateSwap3DModelExample()
    {
        return new DeclarativeExample(
            "swap-3d-model",
            "Targeted merge patch for swapping a Model3D's Source file (e.g. .glb, .gltf, .obj) and adjusting its Scale. Replace <element-id>, <model3d-id>, and <path-to-model.glb> (absolute or project-relative path). Changing Source regenerates Model3D.Children (MeshObject3D parts, inside a Group3D where the file groups them); call read_scene3d after applying to discover the generated child MeshObject3D Ids before overriding individual part materials.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        [nameof(CoreObject.Id)] = "<element-id>",
                        [nameof(Element.Objects)] = new JsonArray(
                            new JsonObject
                            {
                                [nameof(CoreObject.Id)] = "<model3d-id>",
                                [nameof(Model3D.Source)] = "<path-to-model.glb>",
                                [nameof(Object3D.Scale)] = "100,100,100",
                            }
                        ),
                    }
                ),
            }
        );
    }

    private static DeclarativeExample CreateScene3DCameraRigExample()
    {
        var scene3D = new Scene3D
        {
            Name = { Value = "[role:camera-rig-3d] Shot camera" },
            AmbientIntensity = { Value = 0.25f },
            Camera =
            {
                Value = new PerspectiveCamera
                {
                    Position = { Value = new Vector3(0, 0, -935.3074f) },
                    Target = { Value = Vector3.Zero },
                    Up = { Value = -Vector3.UnitY },
                    FieldOfView = { Value = 60f },
                },
            },
        };
        Element rigElement = CreateElement(
            "[role:camera-rig-3d] Shot rig",
            zIndex: 10,
            s_exampleElementLength,
            scene3D
        );
        ((PortalObject)rigElement.Objects[0]).Count.Value = 3;

        JsonObject rigJson = SerializeWithoutIds(rigElement);
        string scene3DDiscriminator = IdentityHelper.WriteDiscriminator(typeof(Scene3D));
        JsonObject scene3DJson = ((JsonArray)rigJson[nameof(Element.Objects)]!)
            .OfType<JsonObject>()
            .Single(obj =>
                string.Equals(obj["$type"]?.GetValue<string>(), scene3DDiscriminator, StringComparison.Ordinal)
            );
        JsonObject cameraJson = (JsonObject)scene3DJson[nameof(Scene3D.Camera)]!;
        AddVector3Animation(
            cameraJson,
            nameof(Camera3D.Position),
            (0, new Vector3(-160, -40, -980), typeof(LinearEasing)),
            (8, new Vector3(140, -90, -760), typeof(SineEaseInOut))
        );
        AddVector3Animation(
            cameraJson,
            nameof(Camera3D.Target),
            (0, new Vector3(0, 0, -40), typeof(LinearEasing)),
            (8, new Vector3(0, -20, 40), typeof(SineEaseInOut))
        );
        ((JsonObject)cameraJson["Animations"]!)[nameof(PerspectiveCamera.FieldOfView)] =
            CreateFloatAnimationWithLocalClock((0, 60f, typeof(LinearEasing)), (8, 50f, typeof(SineEaseInOut)));

        var group = new Group3D
        {
            Name = { Value = "Subject group" },
            Position = { Value = new Vector3(0, 40, 120) },
            Children =
            {
                new Cube3D
                {
                    Name = { Value = "Subject cube" },
                    Width = { Value = 220f },
                    Height = { Value = 220f },
                    Depth = { Value = 220f },
                    Rotation = { Value = new Vector3(12f, 28f, 0f) },
                    Material =
                    {
                        Value = new PBRMaterial
                        {
                            Albedo = { Value = Color.Parse("#ff3b82f6") },
                            Metallic = { Value = 0.3f },
                            Roughness = { Value = 0.35f },
                        },
                    },
                },
            },
        };
        Element subjectElement = CreateElement("3D subject", zIndex: 11, s_exampleElementLength, group);

        var title = new TextBlock
        {
            Name = { Value = "Foreground title" },
            Text = { Value = "3D Camera Rig" },
            Size = { Value = 96 },
            Fill = { Value = new SolidColorBrush(Colors.White) },
        };
        var card = new DrawableObject3D
        {
            Name = { Value = "Foreground title card" },
            Position = { Value = new Vector3(0, -140, -140) },
        };
        Element titleCardElement = CreateElement("Foreground title card", zIndex: 12, s_exampleElementLength, title);
        titleCardElement.AddObject(card);

        var light = new DirectionalLight3D
        {
            Name = { Value = "Key light" },
            Direction = { Value = new Vector3(0.4f, 1f, 0.9f) },
            Intensity = { Value = 1.6f },
            CastsShadow = { Value = true },
        };
        Element lightElement = CreateElement("Key light", zIndex: 13, s_exampleElementLength, light);

        return new DeclarativeExample(
            "insert-scene3d-camera-rig",
            "3D camera rig using timeline portal flow, mirroring insert-camera-rig-portal in true 3D space. The [role:camera-rig-3d] Element at ZIndex 10 holds PortalObject(Count=3) + Scene3D with an animated PerspectiveCamera (dolly/orbit push-in on Position, Target, and FieldOfView). Rows ZIndex 11..13 supply a Group3D subject at z=+120, a foreground 2D TextBlock card wrapped by DrawableObject3D at z=-140 for depth parallax, and a DirectionalLight3D. Each row keeps its own Start/Length; inspect evaluated transforms and screen projections with read_scene3d.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    rigJson,
                    SerializeWithoutIds(subjectElement),
                    SerializeWithoutIds(titleCardElement),
                    SerializeWithoutIds(lightElement)
                ),
            }
        );
    }

    private static DeclarativeExample CreateTextWordStaggerExample()
    {
        var translate = new TranslateTransform();
        var transformEffect = new TransformEffect
        {
            Transform = { Value = new TransformGroup { Children = { translate } } },
        };
        var opacityEffect = new OpacityEffect();
        var delay = new DelayAnimationEffect
        {
            Delay = { Value = 80 },
            DelayMode = { Value = DelayAnimationMode.PerStep },
            Unit = { Value = TextAnimationUnit.Words },
            Effect = { Value = new FilterEffectGroup { Children = { transformEffect, opacityEffect } } },
        };
        var title = new TextBlock
        {
            Name = { Value = "Word stagger title" },
            Text = { Value = "Make every word land" },
            Size = { Value = 96 },
            Fill = { Value = new SolidColorBrush(Colors.White) },
            SplitByCharacters = { Value = true },
            FilterEffect = { Value = delay },
        };
        Element element = CreateElement("Word stagger title", zIndex: 10, s_exampleElementLength, title);
        JsonObject elementJson = SerializeWithoutIds(element);
        JsonObject textJson = GetFirstObjectJson(elementJson);
        JsonObject delayJson = (JsonObject)textJson[nameof(Drawable.FilterEffect)]!;
        JsonObject groupJson = (JsonObject)delayJson[nameof(DelayAnimationEffect.Effect)]!;
        JsonArray childrenJson = (JsonArray)groupJson[nameof(FilterEffectGroup.Children)]!;
        JsonObject transformJson = childrenJson
            .OfType<JsonObject>()
            .Single(obj => DiscriminatorEquals(obj, typeof(TransformEffect)));
        JsonObject opacityJson = childrenJson
            .OfType<JsonObject>()
            .Single(obj => DiscriminatorEquals(obj, typeof(OpacityEffect)));
        JsonObject transformGroupJson = (JsonObject)transformJson[nameof(TransformEffect.Transform)]!;
        JsonObject translateJson = (JsonObject)((JsonArray)transformGroupJson[nameof(TransformGroup.Children)]!)[0]!;

        AddLocalFloatAnimation(
            translateJson,
            nameof(TranslateTransform.Y),
            (0, 48, new LinearEasing()),
            (0.7, 0, new SpringEasing(mass: 1, stiffness: 300, damping: 24))
        );
        AddLocalFloatAnimation(
            opacityJson,
            nameof(OpacityEffect.Opacity),
            (0, 0, new LinearEasing()),
            (0.2, 100, new CubicEaseOut())
        );

        return new DeclarativeExample(
            "insert-text-word-stagger",
            "Words of one TextBlock enter one after another: SplitByCharacters=true and a DelayAnimationEffect (Unit=Words, Delay=80 ms, DelayMode=PerStep). Its Effect is a FilterEffectGroup with a TransformEffect that raises each word by 48 px with a SpringEasing (Stiffness 300, Damping 24, ~5% overshoot, 0 to 0.7 s) and an OpacityEffect from 0 to 100 over 0.2 s. The child keyframes describe one word, and a word holds the first keyframe value before its delayed turn. Change Unit to Characters or Lines, Order, or DelayMode=Total to cap the whole cascade at Delay milliseconds. A word is a run of non-whitespace characters counted across lines; unspaced scripts give one word per line, so use Characters or Lines there.",
            new JsonObject { ["Elements"] = new JsonArray(elementJson) }
        );
    }

    private static DeclarativeExample CreateWordSyncedCaptionExample()
    {
        const int WordCount = 4;
        const float SlotPercent = 100f / WordCount;
        var range = new RangeAnimatorEffect
        {
            RangeStart = { Value = 0 },
            RangeEnd = { Value = SlotPercent },
            Smoothness = { Value = 0 },
            Shape = { Value = RangeAnimatorShape.Square },
            Unit = { Value = TextAnimationUnit.Words },
            Color = { Value = Color.Parse("#ffff5c33") },
            ColorAmount = { Value = 100 },
            Scale = { Value = 104 },
        };
        var caption = new TextBlock
        {
            Name = { Value = "Word-synced caption" },
            Text = { Value = "Highlight spoken words now" },
            Size = { Value = 96 },
            Fill = { Value = new SolidColorBrush(Colors.White) },
            TextAlignment = { Value = TextAlignment.Center },
            SplitByCharacters = { Value = true },
            FilterEffect = { Value = range },
        };
        Element element = CreateElement("Word-synced caption", zIndex: 10, s_exampleElementLength, caption);
        JsonObject elementJson = SerializeWithoutIds(element);
        JsonObject captionJson = GetFirstObjectJson(elementJson);
        JsonObject rangeJson = (JsonObject)captionJson[nameof(Drawable.FilterEffect)]!;
        rangeJson["Animations"] = new JsonObject
        {
            [nameof(RangeAnimatorEffect.RangeOffset)] = CreateLocalFloatAnimation(
                (0, -100, typeof(LinearEasing)),
                (0.20, 0, typeof(HoldEasing)),
                (0.55, SlotPercent, typeof(HoldEasing)),
                (0.80, SlotPercent * 2, typeof(HoldEasing)),
                (1.45, SlotPercent * 3, typeof(HoldEasing))
            ),
        };

        return new DeclarativeExample(
            "insert-word-synced-caption",
            "One caption Element highlights the word being spoken. With SplitByCharacters=true, RangeAnimatorEffect (Unit=Words, Shape=Square, Smoothness=0, ColorAmount=100, Scale=104) selects one word: with N words, RangeStart=0 and RangeEnd=100/N make one slot, so RangeOffset=k*100/N selects word k (from 0); RangeOffset=-100 selects none. RangeOffset keyframes with HoldEasing jump at each word start (here 0.20, 0.55, 0.80 and 1.45 s from the Element's start). Word times come from transcribe_audio's words or any word-timed transcript, minus the Element start and earlier cuts. Scale enlarges each character around its own center, so larger values close the gaps between letters. To keep spoken words coloured, set RangeStart=0 and RangeOffset=0 and animate RangeEnd=(k+1)*100/N at the same times. Use Characters or Lines for unspaced text.",
            new JsonObject { ["Elements"] = new JsonArray(elementJson) }
        );
    }

    private static DeclarativeExample CreateScene3DTextCardsExample()
    {
        const float CameraDistance = 935.3074f;
        const float BackZ = 360f;
        const float FrontZ = -240f;
        var camera = new PerspectiveCamera
        {
            Position = { Value = new Vector3(-260, 40, -1130) },
            Target = { Value = new Vector3(0, 0, 40) },
            Up = { Value = -Vector3.UnitY },
            FieldOfView = { Value = 60f },
        };
        var scene3D = new Scene3D { Name = { Value = "Text card depth scene" }, Camera = { Value = camera } };
        Element rigElement = CreateElement("3D text card rig", zIndex: 10, s_exampleElementLength, scene3D);
        ((PortalObject)rigElement.Objects[0]).Count.Value = 3;

        JsonObject rigJson = SerializeWithoutIds(rigElement);
        JsonObject scene3DJson = ((JsonArray)rigJson[nameof(Element.Objects)]!)
            .OfType<JsonObject>()
            .Single(obj => DiscriminatorEquals(obj, typeof(Scene3D)));
        JsonObject cameraJson = (JsonObject)scene3DJson[nameof(Scene3D.Camera)]!;
        AddVector3Animation(
            cameraJson,
            nameof(Camera3D.Position),
            (0, new Vector3(-260, 40, -1130), typeof(LinearEasing)),
            (6, new Vector3(150, -50, -880), typeof(SineEaseInOut))
        );
        AddVector3Animation(
            cameraJson,
            nameof(Camera3D.Target),
            (0, new Vector3(0, 0, 40), typeof(LinearEasing)),
            (6, new Vector3(0, -10, 20), typeof(SineEaseInOut))
        );

        var backText = new TextBlock
        {
            Name = { Value = "Back card text" },
            Text = { Value = "Back" },
            Size = { Value = 84 },
            Fill = { Value = new SolidColorBrush(Color.Parse("#ff38bdf8")) },
        };
        var backCard = new DrawableObject3D
        {
            Name = { Value = "Back card" },
            Position = { Value = new Vector3(-430, -220, BackZ) },
            Scale = { Value = new Vector3((CameraDistance + BackZ) / CameraDistance) },
        };
        Element backElement = CreateElement("Back card element", zIndex: 11, s_exampleElementLength, backText);
        backElement.AddObject(backCard);

        var middlePlate = new RectShape
        {
            Name = { Value = "Middle card plate" },
            Width = { Value = 520 },
            Height = { Value = 180 },
            Fill = { Value = new SolidColorBrush(Color.Parse("#ffff9f1c")) },
        };
        var middleText = new TextBlock
        {
            Name = { Value = "Middle card text" },
            Text = { Value = "Middle" },
            Size = { Value = 88 },
            Fill = { Value = new SolidColorBrush(Color.Parse("#ff1f2937")) },
        };
        var middleCard = new DrawableObject3D
        {
            Name = { Value = "Middle card" },
            Position = { Value = new Vector3(-20, 20, 0) },
            Scale = { Value = Vector3.One },
        };
        Element middleElement = CreateElement("Middle card element", zIndex: 12, s_exampleElementLength, middlePlate);
        middleElement.AddObject(middleText);
        middleElement.AddObject(middleCard);

        var frontText = new TextBlock
        {
            Name = { Value = "Front card text" },
            Text = { Value = "Front" },
            Size = { Value = 96 },
            Fill = { Value = new SolidColorBrush(Color.Parse("#ff22c55e")) },
        };
        var frontCard = new DrawableObject3D
        {
            Name = { Value = "Front card" },
            Position = { Value = new Vector3(400, 220, FrontZ) },
            Scale = { Value = new Vector3((CameraDistance + FrontZ) / CameraDistance) },
        };
        Element frontElement = CreateElement("Front card element", zIndex: 13, s_exampleElementLength, frontText);
        frontElement.AddObject(frontCard);

        JsonObject backJson = SerializeCardElement(backElement);
        JsonObject middleJson = SerializeCardElement(middleElement);
        JsonObject frontJson = SerializeCardElement(frontElement);

        return new DeclarativeExample(
            "insert-scene3d-text-cards",
            "Three 2D text cards at distinct depths in a Scene3D: a back TextBlock card at z=360, a middle TextBlock over a RectShape backing in the same Element at z=0, and a front TextBlock card at z=-240. Each card is its own Element at ZIndex 11..13, pulled in by PortalObject(Count=3). A PerspectiveCamera pushes in and orbits slightly with SineEaseInOut keyframes on Position and Target over 6 s. DrawableObject3D uses its built-in unlit material, so no light is needed; drawables before it in the Element become the card. Object3D.Scale is a ratio: set each card's Scale to (935.3 + z) / 935.3 to keep its 2D size at depth (~1.385 back, ~0.743 front). See insert-scene3d-camera-rig for a cube, light and single-card rig; inspect projections with read_scene3d.",
            new JsonObject { ["Elements"] = new JsonArray(rigJson, backJson, middleJson, frontJson) }
        );
    }

    private static JsonObject SerializeCardElement(Element element)
    {
        JsonObject elementJson = SerializeWithoutIds(element);
        JsonObject cardJson = ((JsonArray)elementJson[nameof(Element.Objects)]!)
            .OfType<JsonObject>()
            .Single(obj => DiscriminatorEquals(obj, typeof(DrawableObject3D)));
        // The card always carries its own unlit material.
        cardJson.Remove(nameof(Object3D.Material));
        return elementJson;
    }

    private static bool DiscriminatorEquals(JsonObject obj, Type type)
    {
        return string.Equals(
            obj["$type"]?.GetValue<string>(),
            IdentityHelper.WriteDiscriminator(type),
            StringComparison.Ordinal
        );
    }

    private static void AddLocalFloatAnimation(
        JsonObject target,
        string property,
        params (double Seconds, float Value, Easing Easing)[] keyframes
    )
    {
        JsonObject animations = target["Animations"] as JsonObject ?? [];
        animations[property] = CreateLocalFloatAnimation(keyframes);
        target["Animations"] = animations;
    }

    private static JsonObject CreateLocalFloatAnimation(params (double Seconds, float Value, Easing Easing)[] keyframes)
    {
        JsonObject animation = CreateFloatAnimation(keyframes);
        animation[nameof(IKeyFrameAnimation.UseGlobalClock)] = false;
        return animation;
    }

    private static JsonObject CreateLocalFloatAnimation(params (double Seconds, float Value, Type Easing)[] keyframes)
    {
        JsonObject animation = CreateFloatAnimation(keyframes);
        animation[nameof(IKeyFrameAnimation.UseGlobalClock)] = false;
        return animation;
    }
}
