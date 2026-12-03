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
                ["Elements"] = new JsonArray(new JsonObject
                {
                    ["$type"] = elementType,
                    [nameof(CoreObject.Name)] = "new-text-element",
                    [nameof(Element.Start)] = TimeSpan.Zero.ToString("c"),
                    [nameof(Element.Length)] = TimeSpan.FromSeconds(2).ToString("c"),
                    [nameof(Element.ZIndex)] = 10,
                    [nameof(Element.Objects)] = new JsonArray(new JsonObject
                    {
                        ["$type"] = textType,
                        [nameof(CoreObject.Name)] = "new-text",
                        [nameof(TextBlock.Text)] = "Title"
                    })
                })
            });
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
                ["Elements"] = new JsonArray(new JsonObject
                {
                    ["$type"] = elementType,
                    [nameof(CoreObject.Name)] = "geometry-arrow-element",
                    [nameof(Element.Start)] = TimeSpan.Zero.ToString("c"),
                    [nameof(Element.Length)] = TimeSpan.FromSeconds(2).ToString("c"),
                    [nameof(Element.ZIndex)] = 15,
                    [nameof(Element.Objects)] = new JsonArray(new JsonObject
                    {
                        ["$type"] = geometryShapeType,
                        [nameof(CoreObject.Name)] = "geometry-arrow",
                        [nameof(Shape.Fill)] = new JsonObject
                        {
                            ["$type"] = solidBrushType,
                            [nameof(SolidColorBrush.Color)] = "#ff3f34f0"
                        },
                        [nameof(GeometryShape.Data)] = new JsonObject
                        {
                            ["$type"] = pathGeometryType,
                            [nameof(PathGeometry.Figures)] = new JsonArray(new JsonObject
                            {
                                ["$type"] = pathFigureType,
                                [nameof(PathFigure.StartPoint)] = "0, 0",
                                [nameof(PathFigure.IsClosed)] = true,
                                [nameof(PathFigure.Segments)] = new JsonArray(
                                    new JsonObject
                                    {
                                        ["$type"] = lineSegmentType,
                                        [nameof(LineSegment.Point)] = "100, 55"
                                    },
                                    new JsonObject
                                    {
                                        ["$type"] = lineSegmentType,
                                        [nameof(LineSegment.Point)] = "0, 110"
                                    })
                            })
                        }
                    })
                })
            });
    }

    private static DeclarativeExample CreateNewAnimatedTextElementExample()
    {
        string elementType = IdentityHelper.WriteDiscriminator(typeof(Element));
        string textType = IdentityHelper.WriteDiscriminator(typeof(TextBlock));
        JsonObject opacityAnimation = CreateFloatAnimationWithLocalClock(
            (0, 0, typeof(LinearEasing)),
            (0.35, 100, typeof(SineEaseOut)),
            (1.65, 100, typeof(LinearEasing)),
            (2, 0, typeof(LinearEasing)));

        return new DeclarativeExample(
            "insert-new-animated-text-keyframes",
            "Minimal patch for inserting one new TextBlock object with a valid KeyFrameAnimation<float> on Opacity. New Elements and Objects omit Id; use schema-returned discriminators and keep UseGlobalClock=false key times inside Element.Length.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    ["$type"] = elementType,
                    [nameof(CoreObject.Name)] = "animated-text-element",
                    [nameof(Element.Start)] = TimeSpan.Zero.ToString("c"),
                    [nameof(Element.Length)] = TimeSpan.FromSeconds(2).ToString("c"),
                    [nameof(Element.ZIndex)] = 20,
                    [nameof(Element.Objects)] = new JsonArray(new JsonObject
                    {
                        ["$type"] = textType,
                        [nameof(CoreObject.Name)] = "animated-text",
                        [nameof(TextBlock.Text)] = "Animated",
                        ["Animations"] = new JsonObject
                        {
                            ["Opacity"] = opacityAnimation
                        }
                    })
                })
            });
    }

    private static DrawableGroup CreateCameraRigGroup(string name)
    {
        return new DrawableGroup
        {
            Name = { Value = name },
            Transform =
            {
                Value = new TransformGroup
                {
                    Children =
                    {
                        new TranslateTransform(0, 0),
                        new ScaleTransform()
                    }
                }
            }
        };
    }

    private static JsonObject GetFlowGroupJson(JsonObject elementJson)
    {
        string groupDiscriminator = IdentityHelper.WriteDiscriminator(typeof(DrawableGroup));
        return ((JsonArray)elementJson[nameof(Element.Objects)]!)
            .OfType<JsonObject>()
            .Single(obj => string.Equals(obj["$type"]?.GetValue<string>(), groupDiscriminator, StringComparison.Ordinal));
    }

    private static void AddCameraRigPushInAnimations(JsonObject rigJson)
    {
        JsonObject scaleJson = GetTransformChildJson(rigJson, typeof(ScaleTransform));
        AddFloatAnimation(scaleJson, nameof(ScaleTransform.Scale), (0, 100, typeof(SineEaseInOut)), (8, 106, typeof(SineEaseInOut)));
        JsonObject translateJson = GetTransformChildJson(rigJson, typeof(TranslateTransform));
        AddFloatAnimation(translateJson, nameof(TranslateTransform.X), (0, 0, typeof(SineEaseInOut)), (8, -48, typeof(SineEaseInOut)));
    }

    private static DeclarativeExample CreateCameraRigPushInExample()
    {
        DrawableGroup rig = CreateCameraRigGroup("[role:camera-rig] Shot 1 camera");
        var title = new TextBlock
        {
            Name = { Value = "Shot 1 hero title" },
            Text = { Value = "Camera move" },
            Size = { Value = 96 },
            Fill = { Value = new SolidColorBrush(Colors.White) }
        };

        Element element = CreateElement("[role:camera-rig] Shot 1 rig", zIndex: 10, s_exampleElementLength, title);
        element.AddObject(rig);
        JsonObject elementJson = SerializeWithoutIds(element);
        AddCameraRigPushInAnimations(GetFlowGroupJson(elementJson));

        return new DeclarativeExample(
            "insert-camera-rig-push-in",
            "Camera move for a 2D shot with a single input, using same-Element flow; with more than one object use insert-camera-rig-portal so each keeps its own timeline row. Element.Objects contains the title, PortalObject(Count=0, Clear=false), then the [role:camera-rig] DrawableGroup with empty Children. The group consumes the earlier drawable; author the input in Element.Objects rather than in the group's Children. Keep the portal immediately before the group. Count=0 pulls no timeline rows and Clear=false retains the earlier object. Animate the rig's TransformGroup for a slow eased push-in (ScaleTransform.Scale 100 -> 106, in percent) and slight pan (TranslateTransform.X; camera-left = rig-right). The input shares the Element's Start/Length. Keep locked background plates outside the rig in their own Elements.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(elementJson)
            });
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
                Fill = { Value = CreateLinearGradient("#ff1c2a4a", "#ff2f4a7a") }
            });

        Element titleElement = CreateElement(
            "Shot 2 hero title",
            zIndex: 12,
            s_exampleElementLength,
            new TextBlock
            {
                Name = { Value = "Shot 2 hero title" },
                Text = { Value = "Camera move" },
                Size = { Value = 96 },
                Fill = { Value = new SolidColorBrush(Colors.White) }
            });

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
                    SerializeWithoutIds(titleElement))
            });
    }

    private static DeclarativeExample CreateBrushAndEffectExample()
    {
        var brush = new LinearGradientBrush
        {
            GradientStops =
            {
                new GradientStop(Color.FromRgb(0x1a, 0xd8, 0xff), 0),
                new GradientStop(Color.FromRgb(0xff, 0x45, 0xb5), 1)
            }
        };

        var effects = new FilterEffectGroup
        {
            Children =
            {
                CreateBlur(8),
                CreateBrightness(115)
            }
        };

        return new DeclarativeExample(
            "apply-gradient-fill-and-effect-chain",
            "Patch snippet for applying a gradient brush and a filter effect chain to a drawable such as RectShape. Omit Id on new nested objects to insert them; include Ids from read_document to update or delete existing GradientStops and effect Children.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = "<element-id>",
                    [nameof(Element.Objects)] = new JsonArray(new JsonObject
                    {
                        [nameof(CoreObject.Id)] = "<drawable-id>",
                        [nameof(Shape.Fill)] = SerializeWithoutIds(brush),
                        [nameof(Drawable.FilterEffect)] = SerializeWithoutIds(effects)
                    })
                })
            });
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
                    FieldOfView = { Value = 55f }
                }
            }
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
                    Roughness = { Value = 0.4f }
                }
            }
        };
        Element cubeElement = CreateElement("Hero cube", zIndex: 11, s_exampleElementLength, cube);

        var keyLight = new DirectionalLight3D
        {
            Name = { Value = "Key light" },
            Direction = { Value = new Vector3(0.5f, 1f, 1f) },
            Intensity = { Value = 1.5f },
            CastsShadow = { Value = true }
        };
        Element keyLightElement = CreateElement("Key light", zIndex: 12, s_exampleElementLength, keyLight);

        var fillLight = new PointLight3D
        {
            Name = { Value = "Fill light" },
            Position = { Value = new Vector3(-380f, -260f, -420f) },
            Color = { Value = Color.Parse("#ffffd9a8") },
            Intensity = { Value = 1.2f },
            Range = { Value = 3000f }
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
                    SerializeWithoutIds(fillLightElement))
            });
    }

    private static DeclarativeExample CreateScene3DCameraKeyframesExample()
    {
        var camera = new PerspectiveCamera
        {
            Position = { Value = new Vector3(0, 0, -935.3074f) },
            Target = { Value = Vector3.Zero },
            Up = { Value = -Vector3.UnitY },
            FieldOfView = { Value = 60f }
        };
        JsonObject cameraJson = SerializeWithoutIds(camera);
        AddVector3Animation(
            cameraJson,
            nameof(Camera3D.Position),
            (0, new Vector3(0, 0, -935.3074f), typeof(LinearEasing)),
            (4, new Vector3(280, -160, -760), typeof(SineEaseInOut)),
            (8, new Vector3(0, -60, -640), typeof(CubicEaseOut)));
        AddVector3Animation(
            cameraJson,
            nameof(Camera3D.Target),
            (0, Vector3.Zero, typeof(LinearEasing)),
            (8, new Vector3(0, -40, 0), typeof(SineEaseInOut)));
        JsonObject fovAnimation = CreateFloatAnimationWithLocalClock(
            (0, 60f, typeof(LinearEasing)),
            (8, 45f, typeof(SineEaseInOut)));
        ((JsonObject)cameraJson["Animations"]!)[nameof(PerspectiveCamera.FieldOfView)] = fovAnimation;

        return new DeclarativeExample(
            "animate-scene3d-camera-keyframes",
            "Targeted merge patch for animating a Scene3D's PerspectiveCamera across Position (Vector3), Target (Vector3), and FieldOfView (float). Replace <element-id> and <scene3d-id> with Ids from read_scene3d or read_document_summary. Keep Up='0,-1,0' because Beutl 3D uses +Y down. Keyframes also accept the compact $kf shorthand (e.g. {\"$kf\": [[0, \"0,0,-935.3074\"], [4, \"280,-160,-760\", \"SineEaseInOut\"]]}).",
            new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = "<element-id>",
                    [nameof(Element.Objects)] = new JsonArray(new JsonObject
                    {
                        [nameof(CoreObject.Id)] = "<scene3d-id>",
                        [nameof(Scene3D.Camera)] = cameraJson
                    })
                })
            });
    }

    private static DeclarativeExample CreateSwap3DMaterialExample()
    {
        var material = new PBRMaterial
        {
            Albedo = { Value = Color.Parse("#ffe6b84c") },
            Metallic = { Value = 0.85f },
            Roughness = { Value = 0.22f },
            Emissive = { Value = Color.Parse("#ff1a0d00") },
            EmissiveIntensity = { Value = 0.4f }
        };

        return new DeclarativeExample(
            "swap-3d-material",
            "Targeted merge patch for replacing the Material of a direct Object3D inside Element.Objects (such as Cube3D, Sphere3D, or Extrusion3D). Replace <element-id> and <object3d-id> with Ids from read_scene3d. To override a MeshObject3D child inside Model3D.Children (or Group3D.Children), target the parent Model3D/Group3D Id in Element.Objects and nest the child Id under its Children array instead of placing the child Id directly in Element.Objects. Omit Id on the new Material object so apply_edit swaps the material cleanly across PBRMaterial, BasicMaterial, UnlitMaterial, and TransparentMaterial.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = "<element-id>",
                    [nameof(Element.Objects)] = new JsonArray(new JsonObject
                    {
                        [nameof(CoreObject.Id)] = "<object3d-id>",
                        [nameof(Object3D.Material)] = SerializeWithoutIds(material)
                    })
                })
            });
    }

    private static DeclarativeExample CreateSwap3DModelExample()
    {
        return new DeclarativeExample(
            "swap-3d-model",
            "Targeted merge patch for swapping a Model3D's Source file (e.g. .glb, .gltf, .obj) and adjusting its Scale. Replace <element-id>, <model3d-id>, and <path-to-model.glb> (absolute or project-relative path). Changing Source regenerates Model3D.Children (MeshObject3D parts); call read_scene3d after applying to discover the generated child MeshObject3D Ids before overriding individual part materials.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = "<element-id>",
                    [nameof(Element.Objects)] = new JsonArray(new JsonObject
                    {
                        [nameof(CoreObject.Id)] = "<model3d-id>",
                        [nameof(Model3D.Source)] = "<path-to-model.glb>",
                        [nameof(Object3D.Scale)] = "100,100,100"
                    })
                })
            });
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
                    FieldOfView = { Value = 60f }
                }
            }
        };
        Element rigElement = CreateElement("[role:camera-rig-3d] Shot rig", zIndex: 10, s_exampleElementLength, scene3D);
        ((PortalObject)rigElement.Objects[0]).Count.Value = 3;

        JsonObject rigJson = SerializeWithoutIds(rigElement);
        string scene3DDiscriminator = IdentityHelper.WriteDiscriminator(typeof(Scene3D));
        JsonObject scene3DJson = ((JsonArray)rigJson[nameof(Element.Objects)]!)
            .OfType<JsonObject>()
            .Single(obj => string.Equals(obj["$type"]?.GetValue<string>(), scene3DDiscriminator, StringComparison.Ordinal));
        JsonObject cameraJson = (JsonObject)scene3DJson[nameof(Scene3D.Camera)]!;
        AddVector3Animation(
            cameraJson,
            nameof(Camera3D.Position),
            (0, new Vector3(-160, -40, -980), typeof(LinearEasing)),
            (8, new Vector3(140, -90, -760), typeof(SineEaseInOut)));
        AddVector3Animation(
            cameraJson,
            nameof(Camera3D.Target),
            (0, new Vector3(0, 0, -40), typeof(LinearEasing)),
            (8, new Vector3(0, -20, 40), typeof(SineEaseInOut)));
        ((JsonObject)cameraJson["Animations"]!)[nameof(PerspectiveCamera.FieldOfView)] = CreateFloatAnimationWithLocalClock(
            (0, 60f, typeof(LinearEasing)),
            (8, 50f, typeof(SineEaseInOut)));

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
                            Roughness = { Value = 0.35f }
                        }
                    }
                }
            }
        };
        Element subjectElement = CreateElement("3D subject", zIndex: 11, s_exampleElementLength, group);

        var title = new TextBlock
        {
            Name = { Value = "Foreground title" },
            Text = { Value = "3D Camera Rig" },
            Size = { Value = 96 },
            Fill = { Value = new SolidColorBrush(Colors.White) }
        };
        var card = new DrawableObject3D
        {
            Name = { Value = "Foreground title card" },
            Position = { Value = new Vector3(0, -140, -140) }
        };
        Element titleCardElement = CreateElement("Foreground title card", zIndex: 12, s_exampleElementLength, title);
        titleCardElement.AddObject(card);

        var light = new DirectionalLight3D
        {
            Name = { Value = "Key light" },
            Direction = { Value = new Vector3(0.4f, 1f, 0.9f) },
            Intensity = { Value = 1.6f },
            CastsShadow = { Value = true }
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
                    SerializeWithoutIds(lightElement))
            });
    }
}
