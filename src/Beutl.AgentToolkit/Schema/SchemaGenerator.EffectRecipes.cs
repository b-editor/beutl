using System.Text;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using static Beutl.AgentToolkit.Schema.SamplePatchBuilder;

namespace Beutl.AgentToolkit.Schema;

public sealed partial class SchemaGenerator
{
    public IReadOnlyList<EffectRecipeSummary> ListEffectRecipes(string? intent = null)
    {
        TypeRegistration.EnsureRegistered();
        return _effectRecipeSpecs.Value
            .Select(spec => new { spec.Summary, Score = ScoreRecipe(spec.Summary, intent) })
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Summary.Name, StringComparer.Ordinal)
            .Select(item => item.Summary)
            .ToArray();
    }

    public EffectRecipe GetEffectRecipe(string? name = null, string? intent = null)
    {
        TypeRegistration.EnsureRegistered();
        EffectRecipeSpec? spec = !string.IsNullOrWhiteSpace(name)
            ? _effectRecipeSpecs.Value.FirstOrDefault(item => string.Equals(item.Summary.Name, name, StringComparison.OrdinalIgnoreCase))
            : string.IsNullOrWhiteSpace(intent)
                ? _effectRecipeSpecs.Value.FirstOrDefault()
            : _effectRecipeSpecs.Value
                .Select(item => new { Spec = item, Score = ScoreRecipe(item.Summary, intent) })
                .Where(item => item.Score > 0)
                .OrderByDescending(item => item.Score)
                .ThenBy(item => item.Spec.Summary.Name, StringComparer.Ordinal)
                .Select(item => item.Spec)
                .FirstOrDefault();

        if (spec is null)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.UnknownType,
                $"No effect recipe matched name='{name}' intent='{intent}'.",
                name ?? intent,
                "No matching recipe is available; this does not establish that the intended expression is unsupported. Compose supported building blocks using targeted get_schema calls, or use list_effect_recipes with an intent filter if another example would help."));
        }

        return new EffectRecipe(
            spec.Summary.Name,
            spec.Summary.Description,
            spec.Summary.IntentTags.ToArray(),
            spec.Summary.EffectNames.ToArray(),
            spec.Summary.Notes.ToArray(),
            (JsonObject)spec.Patch.DeepClone(),
            spec.Summary.Semantic);
    }

    private const string ClipTransitionPlacementNote =
        "Keep both Elements on the same ZIndex with the incoming Start at the outgoing end. They need no overlap: each holds its edge frame where the transition runs past its range.";

    private const string ClipTransitionSidesNote =
        "The incoming EnterTransition decides the blend, and the outgoing ExitTransition adds its Duration before the cut. Set one side alone to keep the whole transition on that side, or set a side to null to clear it.";

    private EffectRecipeSpec[] CreateEffectRecipeSpecs()
    {
        const string duplicateInputHint = "Apply to a COPY, never the original. Call duplicate_object: the copy of a direct Element.Objects drawable is an Element of its own, drawn right over the original for the same time. Apply this recipe's drawable patch to the returned ObjectId inside the returned ElementId. For a drawable already nested in DrawableGroup.Children, use wrapInGroup=true to copy inside the existing group, and apply the patch at the copy's actual path from read_document, preserving all parent groups.";
        const string backdropHint = "The copy blends with everything behind it. To blend it with the original alone, take both rows into a DrawableGroup through a PortalObject (see get_examples insert-camera-rig-portal).";
        EffectRecipeSpec[] curated =
        [
            CreateEffectRecipe(
                "glow-depth",
                "Cheap single-target inline luminous glow for text, nodes, panels, and highlight shapes; keeps the source sharp while a palette-neutral default glow color can be tinted to the accent. Use additive-bloom for a premium duplicated emissive bloom.",
                ["glow", "depth", "title", "node"],
                CreateFilterEffectGroup(
                    CreateDropShadow(0, 0, 16, "#b0ffffff"),
                    CreateBrightness(106))),
            CreateEffectRecipe(
                "additive-bloom",
                "Additive emissive bloom for a DUPLICATED drawable copy: soft blur + Plus (additive) blend + reduced opacity so the copy adds light over the untouched original for a true glow, not a drop-shadow fake.",
                ["glow", "bloom", "additive", "emissive", "duplicate"],
                CreateFilterEffectGroup(
                    CreateBlur(14),
                    CreateBrightness(115)),
                blendMode: BlendMode.Plus,
                opacity: 60f,
                duplicateInputHint,
                backdropHint,
                "Lower Opacity (e.g. 35-50) or switch BlendMode to Screen (14) for bright footage that blows out; BlendMode 12 is Plus (additive)."),
            CreateEffectRecipe(
                "screen-light-leak",
                "Soft Screen light-leak and lens-wash glow for a duplicated drawable copy: gentler than additive Plus and self-limiting on bright footage.",
                ["glow", "light-leak", "screen", "atmospheric", "duplicate"],
                CreateFilterEffectGroup(
                    CreateBlur(18),
                    CreateBrightness(120)),
                blendMode: BlendMode.Screen,
                opacity: 50f,
                duplicateInputHint,
                backdropHint,
                "BlendMode 14 is Screen; it cannot exceed white, making it the safe choice for bright content that would blow out under Plus."),
            CreateEffectRecipe(
                "multiply-contrast-glaze",
                "Multiply glaze for a duplicated drawable copy: a darkened blurred self-composite that deepens shadows and contrast for a moody grade.",
                ["grade", "contrast", "multiply", "moody", "duplicate"],
                CreateFilterEffectGroup(
                    CreateBlur(10),
                    CreateBrightness(80)),
                blendMode: BlendMode.Multiply,
                opacity: 50f,
                duplicateInputHint,
                "Then group the original and the copy, or the glaze darkens what is behind them too: on the row right before the original's, add an Element for the same time that holds PortalObject(Count=2, Clear=false) and then a DrawableGroup with empty Children. Where that row is taken, first raise the ZIndex of the original, the copy and the Elements drawn over them by one. A copy made with wrapInGroup=true is in a group already. See get_examples insert-camera-rig-portal.",
                "This is the self-composite darkening glaze part; for darker edges, add the Vignette effect instead of painting a dark radial fill."),
            CreateEffectRecipe(
                "chromatic-aberration-lite",
                "Subtle lens chromatic aberration that spreads the red and blue channels farther apart toward the edges.",
                ["chromatic", "aberration", "lens", "subtle", "stylize"],
                CreateFilterEffectGroup(
                    CreateLensChromaticAberration(2f))),
            CreateEffectRecipe(
                "soft-paper-depth",
                "Subtle paper/editorial depth chain that avoids heavy card shadows.",
                ["paper", "editorial", "subtle", "depth"],
                CreateFilterEffectGroup(
                    CreateDropShadow(4, 6, 5, "#33000000"),
                    CreateBrightness(103))),
            CreateEffectRecipe(
                "restrained-warm-grade",
                "Restrained photographic warmth for calmer palettes without neon saturation.",
                ["color", "grade", "warm", "palette", "restrained"],
                CreateFilterEffectGroup(
                    CreateColorGrading(
                        temperature: 15,
                        saturation: 6,
                        contrast: 4,
                        vibrance: 4))),
            CreateEffectRecipe(
                "fine-film-grain-field",
                "Fine monochrome film-grain overlay for texture when flat vector plates feel sterile.",
                ["grain", "texture", "organic", "field", "subtle"],
                CreateFilterEffectGroup(
                    new FilmGrain(),
                    CreateBrightness(102))),
            CreateEffectRecipe(
                "editorial-color-grade",
                "Color grading chain for stronger palette separation without changing geometry.",
                ["color", "grade", "editorial", "palette"],
                CreateFilterEffectGroup(
                    CreateSaturate(114),
                    CreateHueRotate(8),
                    CreateBrightness(105),
                    CreateHighContrast(8))),
            CreateEffectRecipe(
                "organic-shader-field",
                "SKSL shader field for organic heat, ink, glass, smoke, or caustic motion that would look flat as stacked gradients alone.",
                ["shader", "organic", "thermal", "ink", "glass", "field", "motion"],
                CreateFilterEffectGroup(
                    CreateOrganicShaderEffect(),
                    CreateBrightness(106))),
            CreateEffectRecipe(
                "digital-glitch",
                "Glitch chain with channel separation, mosaic sampling, and procedural shake.",
                ["glitch", "stylize", "motion", "distort"],
                CreateFilterEffectGroup(
                    CreateColorShift(14, 0, -12, 0),
                    CreateMosaic(18),
                    CreateShake(18, 7, 120))),
            CreateEffectRecipe(
                "graphic-outline",
                "Outline and flat-shadow chain for poster-like labels, icons, and hard-edged shapes.",
                ["outline", "graphic", "poster", "depth"],
                CreateFilterEffectGroup(
                    CreateStroke("#ff36f0ff", 6),
                    CreateFlatShadow(138, 34, "#aa05121f")),
                blendMode: null,
                opacity: null,
                "The neon cyan stroke (#ff36f0ff) is a STYLIZED ACCENT default; tint or override it to match the palette's accent."),
            CreateEffectRecipe(
                "pixel-sort-distortion",
                "Vulkan-backed pixel-sort chain for harsher scanline and data-corruption looks; runs via the bundled SwiftShader software fallback when no hardware GPU is present.",
                ["glitch", "pixel", "scanline", "gpu"],
                CreateFilterEffectGroup(
                    CreatePixelSort(),
                    CreateColorShift(8, 0, -8, 0))),
            CreateClipTransitionRecipe(
                "transition-cross-dissolve",
                "Built-in dissolve at a cut: both clips blend through the boundary with no overlap or keyframes.",
                "time passage / soft topic shift",
                ["transition", "dissolve", "crossfade", "cross-dissolve", "time-passage", "soft-topic-shift"],
                new CrossDissolveTransition(),
                "A side with no adjacent Element fades over the layers beneath."),
            CreateTransitionRecipe(
                "transition-overlap-dissolve-transform-continuation",
                "Overlap dissolve template with outgoing/incoming opacity ramps plus a shared slow transform continuation across the boundary. Use transition-cross-dissolve when nothing has to keep moving through the blend.",
                "time passage / soft topic shift",
                ["transition", "dissolve", "opacity", "continuity", "time-passage", "soft-topic-shift"],
                ["OpacityKeyframes", nameof(TranslateTransform)],
                CreateOverlapDissolveTransitionPatch(),
                "Overlap outgoing and incoming Elements by about 8-16 frames; fade one down while the other fades up.",
                "Keep one background or subject transform drifting through the overlap so the dissolve reads as continuity instead of a simple crossfade."),
            CreateClipTransitionRecipe(
                "transition-directional-sweep-wipe",
                "Built-in wipe at a cut: a straight edge reveals the incoming clip along the chosen Direction.",
                "location or topic change",
                ["transition", "sweep", "wipe", "directional", "topic-change", "location-change"],
                new WipeTransition { Direction = { Value = ClipTransitionDirection.RightToLeft } },
                "A side with no adjacent Element wipes over the layers beneath.",
                "Use one direction consistently for a sequence unless the brief records a deliberate directional grammar.",
                "For a decorative plate that crosses the cut, place a shape over both Elements and animate its TranslateTransform along the same direction."),
            CreateTransitionRecipe(
                "transition-mask-reveal",
                "Mask-reveal template for introducing or unveiling a new subject with a moving reveal plate or clipping edge.",
                "introduction / unveiling",
                ["transition", "mask", "reveal", "introduction", "unveiling"],
                [nameof(RectShape), nameof(TranslateTransform), "OpacityKeyframes"],
                CreateMaskRevealTransitionPatch(),
                "Use this when the incoming subject should feel discovered, introduced, or unveiled rather than simply cut in.",
                "When no moving plate is wanted, an EnterTransition with IrisTransition or WipeTransition reveals the subject without one.",
                "Pair the reveal with a named mask/reveal Element and align its Start/Length to the incoming shot."),
            CreateClipTransitionRecipe(
                "transition-dip-to-color",
                "Built-in dip at a cut: the outgoing clip fades to a color over the first half and the incoming clip fades in from it over the second.",
                "chapter break",
                ["transition", "dip", "dip-to-color", "chapter-break"],
                new DipToColorTransition { Color = { Value = Color.Parse("#ff101418") } },
                "A side with no adjacent Element still passes through the Color, which covers the layers beneath at the middle of the transition.",
                "Use a neutral, brand, or palette-derived Color.",
                "Best for chapter breaks, section dividers, or intentional breath points; avoid mixing it randomly with dissolves and wipes."),
            CreateTransitionRecipe(
                "transition-match-move-cut",
                "Match-move cut template that aligns outgoing and incoming focal elements by position, scale, or motion direction at the boundary.",
                "conceptual rhyme",
                ["transition", "match-cut", "match-move", "conceptual-rhyme", "continuity"],
                [nameof(TranslateTransform), nameof(ScaleTransform)],
                CreateMatchMoveCutTransitionPatch(),
                "Align the outgoing and incoming objects' focal position and motion vector at the boundary, then let the incoming object continue the move.",
                "Use this for visual rhymes, object-to-object associations, or conceptual continuity between shots.")
        ];

        EffectRecipeSpec[] individual = EnumerateFilterEffectTypes()
            .OrderBy(type => type.Name, StringComparer.Ordinal)
            .Select(CreateSingleEffectRecipe)
            .ToArray();

        return curated.Concat(individual)
            .DistinctBy(spec => spec.Summary.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static EffectRecipeSpec CreateEffectRecipe(
        string name,
        string description,
        IReadOnlyList<string> tags,
        FilterEffectGroup effects)
    {
        return CreateEffectRecipe(name, description, tags, effects, blendMode: null, opacity: null);
    }

    private static EffectRecipeSpec CreateEffectRecipe(
        string name,
        string description,
        IReadOnlyList<string> tags,
        FilterEffectGroup effects,
        BlendMode? blendMode,
        float? opacity,
        params string[] extraNotes)
    {
        string[] effectNames = effects.Children
            .Select(effect => effect.GetType().Name)
            .ToArray();
        bool containsPrebuiltSkslScript = ContainsPrebuiltSkslScript(effects);
        string[] notes = effects.Children
            .SelectMany(effect => GetEffectMetadata(effect.GetType()).Notes)
            .Where(note => !containsPrebuiltSkslScript || !IsShaderSourceRequirementNote(note))
            .Concat(extraNotes)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return new EffectRecipeSpec(
            new EffectRecipeSummary(name, description, tags.ToArray(), effectNames, notes),
            CreateEffectPatch(effects, blendMode, opacity));
    }

    private static EffectRecipeSpec CreateTransitionRecipe(
        string name,
        string description,
        string semantic,
        IReadOnlyList<string> tags,
        IReadOnlyList<string> effectNames,
        JsonObject patch,
        params string[] notes)
    {
        return new EffectRecipeSpec(
            new EffectRecipeSummary(
                name,
                description,
                tags
                    .Append("transition")
                    .Distinct(StringComparer.Ordinal)
                    .ToArray(),
                effectNames.ToArray(),
                notes.Distinct(StringComparer.Ordinal).ToArray(),
                semantic),
            patch);
    }

    private static EffectRecipeSpec CreateClipTransitionRecipe(
        string name,
        string description,
        string semantic,
        IReadOnlyList<string> tags,
        ClipTransition transition,
        params string[] notes)
    {
        return CreateTransitionRecipe(
            name,
            description,
            semantic,
            tags,
            [transition.GetType().Name],
            CreateClipTransitionPatch(transition),
            [ClipTransitionPlacementNote, ClipTransitionSidesNote, .. notes]);
    }

    private static JsonObject CreateOverlapDissolveTransitionPatch()
    {
        return CreateTransitionPatch(
            new JsonObject
            {
                [nameof(CoreObject.Id)] = "<outgoing-drawable-id>",
                ["Animations"] = new JsonObject
                {
                    [nameof(Drawable.Opacity)] = CreateFloatAnimationWithLocalClock(
                        (0, 100, typeof(SineEaseInOut)),
                        (0.28, 0, typeof(SineEaseInOut)))
                }
            },
            new JsonObject
            {
                [nameof(CoreObject.Id)] = "<incoming-drawable-id>",
                ["Animations"] = new JsonObject
                {
                    [nameof(Drawable.Opacity)] = CreateFloatAnimationWithLocalClock(
                        (0, 0, typeof(SineEaseInOut)),
                        (0.28, 100, typeof(SineEaseInOut)))
                }
            });
    }

    private static JsonObject CreateClipTransitionPatch(ClipTransition transition)
    {
        // A quarter second on each side centers half a second on the cut.
        transition.Duration.Value = MediaTime.FromSeconds(0.25);
        JsonObject side = SerializeWithoutIds(transition);
        return new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = "<outgoing-element-id>",
                    [nameof(Element.ExitTransition)] = side
                },
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = "<incoming-element-id>",
                    [nameof(Element.EnterTransition)] = side.DeepClone()
                })
        };
    }

    private static JsonObject CreateMaskRevealTransitionPatch()
    {
        return CreateTransitionPatch(new JsonObject
        {
            [nameof(CoreObject.Id)] = "<incoming-reveal-mask-or-plate-id>",
            ["Name"] = "[role:decorative] [role:motion] mask reveal transition",
            ["Animations"] = new JsonObject
            {
                [nameof(Drawable.Opacity)] = CreateFloatAnimationWithLocalClock(
                    (0, 0, typeof(CubicEaseOut)),
                    (0.16, 100, typeof(CubicEaseOut)),
                    (0.44, 100, typeof(SineEaseInOut)))
            },
            ["PlacementGuidance"] = "Move a clipping edge, mask plate, or reveal shape across the incoming subject while the incoming Element begins."
        });
    }

    private static JsonObject CreateMatchMoveCutTransitionPatch()
    {
        return CreateTransitionPatch(
            new JsonObject
            {
                [nameof(CoreObject.Id)] = "<outgoing-focal-drawable-id>",
                ["PlacementGuidance"] = "End this object's transform at the same screen position, scale, and direction as the incoming focal object."
            },
            new JsonObject
            {
                [nameof(CoreObject.Id)] = "<incoming-focal-drawable-id>",
                ["PlacementGuidance"] = "Start this object's transform at the outgoing object's boundary pose, then continue the motion vector after the cut."
            });
    }

    private static JsonObject CreateTransitionPatch(params JsonObject[] objects)
    {
        return new JsonObject
        {
            ["Elements"] = new JsonArray(objects
                .Select((obj, index) => new JsonObject
                {
                    [nameof(CoreObject.Id)] = $"<transition-element-id-{index + 1}>",
                    [nameof(Element.Objects)] = new JsonArray(obj)
                })
                .ToArray<JsonNode?>())
        };
    }

    private static JsonObject CreateFloatAnimationWithLocalClock(params (double Seconds, float Value, Type Easing)[] keyframes)
    {
        JsonObject animation = CreateFloatAnimation(keyframes);
        animation[nameof(IKeyFrameAnimation.UseGlobalClock)] = false;
        return animation;
    }

    private static bool ContainsPrebuiltSkslScript(FilterEffectGroup effects)
    {
        return effects.Children
            .OfType<SKSLScriptEffect>()
            .Any(effect => !string.IsNullOrWhiteSpace(effect.Script.Value));
    }

    private static bool IsShaderSourceRequirementNote(string note)
    {
        return note.Contains("Requires shader source", StringComparison.OrdinalIgnoreCase)
               || note.Contains("validate_shader", StringComparison.OrdinalIgnoreCase);
    }

    private static EffectRecipeSpec CreateSingleEffectRecipe(Type type)
    {
        FilterEffect effect = CreateRecipeEffectInstance(type);
        EffectMetadata metadata = GetEffectMetadata(type);
        string displayName = TypeNameToWords(type.Name);
        string name = $"effect-{ToKebabCase(type.Name)}";
        IEnumerable<string> recipeTags = metadata.IntentTags;
        if (type == typeof(SKSLScriptEffect))
        {
            recipeTags = recipeTags
                .Where(tag => !string.Equals(tag, "organic", StringComparison.OrdinalIgnoreCase))
                .Concat(["blank", "scaffold"]);
        }

        string[] tags = recipeTags
            .Append("single-effect")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        string[] notes = type == typeof(SKSLScriptEffect)
            ? metadata.Notes
                .Append("This recipe is a blank pass-through SKSL scaffold for authoring your own shader; use organic-shader-field for a ready-made organic field and the built-in FilmGrain effect (fine-film-grain-field) for grain.")
                .Append("Colour space: the shader runs in LINEAR, premultiplied-alpha space. src.eval() returns linear premultiplied values and main must return the same; the sRGB encode happens after the effect. An sRGB constant pasted straight into the shader therefore reads far brighter than intended — convert it (roughly pow(c, 2.2)) before mixing, and un-premultiply before any operation that assumes straight alpha.")
                .Distinct(StringComparer.Ordinal)
                .ToArray()
            : metadata.Notes.ToArray();
        string description = type == typeof(SKSLScriptEffect)
            ? "Single-effect recipe for SKSL script effect. This is a blank pass-through scaffold for authoring your own shader; use organic-shader-field for a ready-made organic field or the built-in FilmGrain effect for grain."
            : $"Single-effect recipe for {displayName}. Use this when you want to intentionally exercise the {type.Name} filter.";
        JsonObject patch = type == typeof(FilterEffectGroup)
            ? CreateEffectPatch((FilterEffectGroup)effect)
            : CreateEffectPatch(CreateFilterEffectGroup(effect));

        return new EffectRecipeSpec(
            new EffectRecipeSummary(
                name,
                description,
                tags,
                [type.Name],
                notes),
            patch);
    }

    private static FilterEffect CreateRecipeEffectInstance(Type type)
    {
        FilterEffect effect = Activator.CreateInstance(type) as FilterEffect
                              ?? throw new InvalidOperationException($"Filter effect '{type.FullName}' does not have a usable parameterless constructor.");

        TuneEffectDefaults(effect);
        return effect;
    }

    private static void TuneEffectDefaults(FilterEffect effect)
    {
        switch (effect)
        {
            case FilterEffectGroup group:
                group.Children.Add(CreateBlur(4));
                group.Children.Add(CreateBrightness(108));
                break;
            case Bokeh bokeh:
                bokeh.Radius.Value = 10;
                bokeh.Shape.Value = BokehShape.Polygon;
                bokeh.Highlight.Value = 200;
                break;
            case Blur blur:
                blur.Sigma.Value = new Size(8, 8);
                break;
            case Sharpen sharpen:
                sharpen.Amount.Value = 150;
                sharpen.Radius.Value = 3;
                break;
            case DropShadow dropShadow:
                dropShadow.Position.Value = new Point(8, 10);
                dropShadow.Sigma.Value = new Size(18, 18);
                dropShadow.Color.Value = Color.Parse("#aa36f0ff");
                break;
            case InnerShadow innerShadow:
                innerShadow.Position.Value = new Point(10, 12);
                innerShadow.Sigma.Value = new Size(18, 18);
                innerShadow.Color.Value = Color.Parse("#aa000000");
                break;
            case FlatShadow flatShadow:
                flatShadow.Angle.Value = 138;
                flatShadow.Length.Value = 34;
                flatShadow.Brush.Value = new SolidColorBrush(Color.Parse("#aa05121f"));
                break;
            case StrokeEffect stroke:
                stroke.Pen.Value = CreatePen("#ff36f0ff", 6);
                break;
            case Clipping clipping:
                clipping.Left.Value = 16;
                clipping.Top.Value = 16;
                clipping.Right.Value = 16;
                clipping.Bottom.Value = 16;
                break;
            case Dilate dilate:
                dilate.RadiusX.Value = 6;
                dilate.RadiusY.Value = 6;
                break;
            case Erode erode:
                erode.RadiusX.Value = 4;
                erode.RadiusY.Value = 4;
                break;
            case HighContrast highContrast:
                highContrast.Contrast.Value = 18;
                break;
            case HueRotate hueRotate:
                hueRotate.Angle.Value = 24;
                break;
            case Lighting lighting:
                lighting.Multiply.Value = Color.Parse("#ffffffff");
                lighting.Add.Value = Color.Parse("#221ad8ff");
                break;
            case Saturate saturate:
                saturate.Amount.Value = 136;
                break;
            case Threshold threshold:
                threshold.Value.Value = 52;
                threshold.Smoothness.Value = 18;
                threshold.Strength.Value = 70;
                break;
            case EdgeDetection edgeDetection:
                edgeDetection.Thickness.Value = 1.5f;
                edgeDetection.Original.Value = EdgeDetectionOriginal.Behind;
                break;
            case Brightness brightness:
                brightness.Amount.Value = 116;
                break;
            case OpacityEffect opacity:
                opacity.Opacity.Value = 55;
                break;
            case Gamma gamma:
                gamma.Amount.Value = 92;
                gamma.Strength.Value = 65;
                break;
            case ToneMapping toneMapping:
                toneMapping.Operator.Value = ToneMappingOperator.Aces;
                toneMapping.Exposure.Value = 1f;
                break;
            case ColorGrading colorGrading:
                colorGrading.Temperature.Value = -8;
                colorGrading.Tint.Value = 5;
                colorGrading.Contrast.Value = 12;
                colorGrading.Saturation.Value = 18;
                colorGrading.Vibrance.Value = 20;
                break;
            case Invert invert:
                invert.Amount.Value = 80;
                invert.ExcludeAlphaChannel.Value = true;
                break;
            case BlendEffect blend:
                blend.Brush.Value = new SolidColorBrush(Color.Parse("#7736f0ff"));
                blend.BlendMode.Value = BlendMode.Plus;
                break;
            case Negaposi negaposi:
                negaposi.Red.Value = 255;
                negaposi.Blue.Value = 255;
                negaposi.Strength.Value = 65;
                break;
            case BackgroundRemoval backgroundRemoval:
                backgroundRemoval.Feather.Value = 1;
                break;
            case ChromaKey chromaKey:
                chromaKey.Color.Value = Color.Parse("#ff00ff00");
                chromaKey.HueRange.Value = 12;
                chromaKey.SaturationRange.Value = 35;
                chromaKey.Boundary.Value = 3;
                chromaKey.SpillSuppression.Value = 50;
                break;
            case ColorKey colorKey:
                colorKey.Color.Value = Color.Parse("#ffffffff");
                colorKey.Range.Value = 18;
                colorKey.Boundary.Value = 3;
                break;
            case LumaKey lumaKey:
                lumaKey.Lower.Value = 30;
                lumaKey.Softness.Value = 10;
                break;
            case SplitEffect split:
                split.HorizontalDivisions.Value = 3;
                split.VerticalDivisions.Value = 2;
                split.HorizontalSpacing.Value = 12;
                split.VerticalSpacing.Value = 8;
                break;
            case RepeatEffect repeat:
                repeat.Columns.Value = 4;
                repeat.Rows.Value = 3;
                repeat.Spacing.Value = new Size(16, 16);
                break;
            case TransformEffect transform:
                transform.Transform.Value = new RotationTransform(8);
                transform.TransformOrigin.Value = RelativePoint.Center;
                break;
            case MosaicEffect mosaic:
                mosaic.TileSize.Value = new Size(18, 18);
                break;
            case ColorShift colorShift:
                colorShift.RedOffset.Value = new PixelPoint(12, 0);
                colorShift.BlueOffset.Value = new PixelPoint(-12, 0);
                break;
            case LensChromaticAberration lensChromaticAberration:
                lensChromaticAberration.Amount.Value = 8f;
                break;
            case ShakeEffect shake:
                shake.StrengthX.Value = 18;
                shake.StrengthY.Value = 7;
                shake.Speed.Value = 120;
                break;
            case DisplacementMapEffect displacement:
                if (displacement.Transform.Value is DisplacementMapTranslateTransform translate)
                {
                    translate.X.Value = 18;
                    translate.Y.Value = 10;
                }

                displacement.Signed.Value = true;
                break;
            case MeshWarp meshWarp:
                // An identity mesh renders as a pass-through. Push the center point gently up and to the right.
                MeshWarpGrid grid = meshWarp.Mesh.Value;
                Point center = grid.GetRestPoint(grid.Rows / 2, grid.Columns / 2);
                meshWarp.Mesh.Value = grid.WithPoint(grid.Rows / 2, grid.Columns / 2, new Point(center.X + 0.04f, center.Y - 0.06f));
                break;
            case CornerPin cornerPin:
                cornerPin.TopLeft.Value = new RelativePoint(0.23f, 0.22f, RelativeUnit.Relative);
                cornerPin.TopRight.Value = new RelativePoint(0.83f, 0.07f, RelativeUnit.Relative);
                break;
            case Puppet puppet:
                // Pins left at their rest positions render as a pass-through. Hold the left and the middle, and lift the right.
                puppet.Pins.Add(CreatePuppetPin(new Point(0.2f, 0.5f), new Point(0.2f, 0.5f)));
                puppet.Pins.Add(CreatePuppetPin(new Point(0.5f, 0.5f), new Point(0.5f, 0.5f)));
                puppet.Pins.Add(CreatePuppetPin(new Point(0.8f, 0.5f), new Point(0.8f, 0.42f)));
                break;
            case Curves curves:
                // An S-curve: darker shadows and brighter highlights.
                curves.MasterCurve.Value = new CurveMap(
                [
                    new CurveControlPoint(0, 0),
                    new CurveControlPoint(0.25f, 0.16f),
                    new CurveControlPoint(0.75f, 0.84f),
                    new CurveControlPoint(1, 1),
                ]);
                break;
            case PathFollowEffect pathFollow:
                pathFollow.Geometry.Value = PathGeometry.Parse("M 0 0 Q 100 -80 200 0");
                pathFollow.Progress.Value = 42;
                pathFollow.FollowRotation.Value = true;
                break;
            case DelayAnimationEffect delay:
                delay.Delay.Value = 55;
                delay.Unit.Value = TextAnimationUnit.Lines;
                delay.Effect.Value = CreateDropShadow(0, 0, 18, "#9936f0ff");
                break;
            case RangeAnimatorEffect range:
                range.RangeStart.Value = 20;
                range.RangeEnd.Value = 65;
                range.Unit.Value = TextAnimationUnit.Words;
                range.Position.Value = new Point(0, -30);
                range.Opacity.Value = 55;
                break;
            case PixelSortEffect pixelSort:
                pixelSort.Direction.Value = PixelSortDirection.Horizontal;
                pixelSort.SortKey.Value = PixelSortKey.Hue;
                pixelSort.ThresholdMin.Value = 18;
                pixelSort.ThresholdMax.Value = 82;
                break;
            case SKSLScriptEffect sksl:
                sksl.Script.Value = CreateNeutralShaderScript();
                break;
        }
    }

    private static JsonObject CreateEffectPatch(FilterEffectGroup effects)
    {
        return CreateEffectPatch(effects, blendMode: null, opacity: null);
    }

    private static JsonObject CreateEffectPatch(FilterEffectGroup effects, BlendMode? blendMode, float? opacity)
    {
        var drawable = new JsonObject
        {
            [nameof(CoreObject.Id)] = "<drawable-id>",
            [nameof(Drawable.FilterEffect)] = SerializeWithoutIds(effects)
        };

        if (blendMode is { } mode)
        {
            drawable[nameof(Drawable.BlendMode)] = (int)mode;
        }

        if (opacity is { } value)
        {
            drawable[nameof(Drawable.Opacity)] = value;
        }

        return new JsonObject
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                [nameof(CoreObject.Id)] = "<element-id>",
                [nameof(Element.Objects)] = new JsonArray(drawable)
            })
        };
    }

    private static FilterEffectGroup CreateFilterEffectGroup(params FilterEffect[] effects)
    {
        var group = new FilterEffectGroup();
        foreach (FilterEffect effect in effects)
        {
            group.Children.Add(effect);
        }

        return group;
    }

    private static SKSLScriptEffect CreateOrganicShaderEffect()
    {
        var effect = new SKSLScriptEffect();
        effect.Script.Value = CreateOrganicShaderScript();
        return effect;
    }

    private static string CreateOrganicShaderScript()
    {
        return """
               uniform shader src;
               uniform float time;
               uniform float progress;
               uniform float2 iResolution;

               half4 main(float2 fragCoord) {
                   float2 res = float2(max(iResolution.x, 1.0), max(iResolution.y, 1.0));
                   float2 uv = fragCoord / res;
                   float wave = sin(uv.x * 14.0 + time * 1.2) * 0.5 + 0.5;
                   float plume = sin((uv.x + uv.y) * 9.0 - time * 0.9) * 0.5 + 0.5;
                   half4 base = src.eval(fragCoord);
                   half luminance = dot(base.rgb, half3(0.2126, 0.7152, 0.0722));
                   half contrast = half(0.90 + wave * 0.22);
                   half lift = half((plume - 0.5) * 0.10);
                   half3 modulated = (base.rgb - half3(luminance)) * contrast + half3(luminance + lift);
                   half3 field = clamp(modulated * half3(1.05, 1.0, 0.95), half3(0.0), half3(1.0));
                   return half4(mix(base.rgb, field, 0.2), base.a);
               }
               """;
    }

    private static string CreateNeutralShaderScript()
    {
        return """
               uniform shader src;

               half4 main(float2 fragCoord) {
                   return src.eval(fragCoord);
               }
               """;
    }

    private static string ToKebabCase(string name)
    {
        var builder = new StringBuilder(name.Length + 8);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (char.IsUpper(c) && i > 0 && (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
            {
                builder.Append('-');
            }

            builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }

    private static string TypeNameToWords(string name)
    {
        return ToKebabCase(name).Replace('-', ' ');
    }

    private static ColorGrading CreateColorGrading(
        float temperature,
        float saturation = 0,
        float contrast = 0,
        float vibrance = 0,
        float tint = 0)
    {
        var colorGrading = new ColorGrading();
        colorGrading.Temperature.Value = temperature;
        colorGrading.Saturation.Value = saturation;
        colorGrading.Contrast.Value = contrast;
        colorGrading.Vibrance.Value = vibrance;
        colorGrading.Tint.Value = tint;
        return colorGrading;
    }

    private static ShakeEffect CreateShake(float strengthX, float strengthY, float speed)
    {
        var shake = new ShakeEffect();
        shake.StrengthX.Value = strengthX;
        shake.StrengthY.Value = strengthY;
        shake.Speed.Value = speed;
        return shake;
    }

    private static StrokeEffect CreateStroke(string color, float thickness)
    {
        var stroke = new StrokeEffect();
        stroke.Pen.Value = CreatePen(color, thickness);
        return stroke;
    }

    private static FlatShadow CreateFlatShadow(float angle, float length, string color)
    {
        var flatShadow = new FlatShadow();
        flatShadow.Angle.Value = angle;
        flatShadow.Length.Value = length;
        flatShadow.Brush.Value = new SolidColorBrush(Color.Parse(color));
        return flatShadow;
    }

    private static PuppetPin CreatePuppetPin(Point restPosition, Point position)
    {
        var pin = new PuppetPin();
        pin.RestPosition.Value = restPosition;
        pin.Position.Value = position;
        return pin;
    }

    private static PixelSortEffect CreatePixelSort()
    {
        var pixelSort = new PixelSortEffect();
        pixelSort.Direction.Value = PixelSortDirection.Horizontal;
        pixelSort.SortKey.Value = PixelSortKey.Hue;
        pixelSort.ThresholdMin.Value = 18;
        pixelSort.ThresholdMax.Value = 82;
        return pixelSort;
    }
}
