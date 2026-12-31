using System.Collections.Immutable;
using System.ComponentModel;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Workspace;
using Beutl.JsonConverters;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record ReadDocumentResponse(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonObject? Document,
    string SchemaVersion,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? OutputPath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? ByteCount = null);

public sealed record RecommendedSkill(
    string Name,
    string WhenToUse,
    string HowToLoad);

public sealed record ObjectBoundsRect(
    double Left,
    double Top,
    double Right,
    double Bottom,
    double Width,
    double Height);

public sealed record ObjectBoundsPoint(double X, double Y);

public sealed record ObjectTransformMatrix(
    double M11,
    double M12,
    double M13,
    double M21,
    double M22,
    double M23,
    double M31,
    double M32,
    double M33);

[McpServerToolType]
public sealed partial class QueryTools(
    AgentSessionManager sessions, SchemaGenerator schemaGenerator, FontManager fonts, DecoderRegistry? decoders = null,
    IOpenProjectFonts? openProject = null, DestructiveGuard? destructiveGuard = null,
    AgentToolkitServedSkills? servedSkills = null, IExtensionCapabilitySource? extensionCapabilities = null) : ToolBase
{
    internal const string GetStartedToolName = "get_started";
    private const string RawHttpNote = "Raw HTTP MCP responses are Server-Sent Events. Read the JSON from the data: line, then decode result.content[0].text as the tool JSON payload. When returnImageContent=true, subsequent content blocks may include image/png data for visual review. notifications/initialized may return no body.";

    private readonly SchemaGenerator _schemaGenerator = schemaGenerator;
    private readonly CompositionTemplateCatalog _compositionCatalog = new();
    private readonly DestructiveGuard _destructiveGuard = destructiveGuard ?? new DestructiveGuard();
    private readonly IReadOnlySet<string> _optionalSkillGroups = servedSkills?.OptionalGroups ?? AgentToolkitOptionalGroups.None;
    private readonly IExtensionCapabilitySource? _extensionCapabilities = extensionCapabilities;

    // The optional skills (AgentToolkitOptionalGroups), each recommended only while the server serves its group.
    private static readonly (string Group, RecommendedSkill Skill)[] s_optionalSkills =
    [
        (AgentToolkitOptionalGroups.FilmCraft, RecommendSkill("beutl-agent-film-craft", "Planning and directing an original video from a brief—story, look, motion, sound, and review—with HyperFrames' film-craft references carried out in Beutl.", "Read before planning an original film; read each file it names under references/ at the same URI with that path in place of SKILL.md.")),
        (AgentToolkitOptionalGroups.FootageEditing, RecommendSkill("beutl-agent-footage-editing", "Editing shot footage—dialogue scenes, interviews, podcasts, vlogs, and documentary-style pieces—where to cut and why, J and L cuts, reactions, cutaways, pauses, and pacing.", "Read before cutting footage; read each file it names under references/ at the same URI with that path in place of SKILL.md."))
    ];

    // What get_started recommends on a server that serves the optional skills of optionalGroups. LiveMcpBroker puts
    // it in the answers editors give the stdio server too, as agents read skills from the stdio server.
    internal static IReadOnlyList<RecommendedSkill> CreateRecommendedSkills(IReadOnlySet<string> optionalGroups)
        =>
        [
            RecommendSkill("beutl-agent-timeline-from-shotlist", "Making a video from a brief, even a one-line request such as a teaser, trailer, promo, or title sequence, or editing timeline structure, timing, transforms, groups, and keyframes.", "Read before the first edit for the editing API contract."),
            RecommendSkill("beutl-agent-look-effect-chain", "Adding or editing effect chains, masks, shader properties, and node graphs of GPU passes.", "Read before adding effects for effect and shader mechanics."),
            RecommendSkill("beutl-agent-reanimate", "Rebuilding or closely following a reference video in Beutl—\"make it like this video\", remaking a clip as an editable project, or matching a reference's cuts, layout, or motion.", "Read when rebuilding a reference video or matching its shots, layout, and motion."),
            RecommendSkill("beutl-agent-sound-design", "Layering and mixing voice, effects, and music—sidechain ducking, placing hits and whooshes, fades, EQ, and measuring the mix.", "Read when mixing sound or placing effects on the picture."),
            RecommendSkill("beutl-agent-source-grounding", "Checking coordinates, units, bounds, and runtime behavior.", "Source inspection is optional."),
            RecommendSkill("media-asset-sourcing", "Finding, checking, downloading, and crediting sound effects, music, images, video, icons, fonts, and 3D assets from free sources, YouTube, and other sites.", "Read before searching for material the user has not supplied."),
            .. s_optionalSkills.Where(optional => optionalGroups.Contains(optional.Group)).Select(optional => optional.Skill)
        ];

    private static RecommendedSkill RecommendSkill(string name, string whenToUse, string guidance)
        => new(name, whenToUse,
            $"Read {AgentToolkitMcpServer.GetSkillUri(name)} with resources/read or open the installed SKILL.md. {guidance}");

    [McpServerTool(Name = GetStartedToolName)]
    [Description("Returns what each way of making visuals in Beutl is good at (HTML clips, Beutl elements, the tools of installed extensions, which mix freely), the Elements the open project already holds (up to " + GettingStartedGuide.MaxElementsText + ", spread over its timeline when it holds more) and how to edit them in place, and the editing API workflow: discover/open, inspect schema and document data, apply edits, render, save, and export. In live MCP, pass sceneId to include the scene's Elements. Describes operation semantics only; it does not choose a creative direction or judge whether a video is finished.")]
    public ToolResult<GettingStartedResponse> GetStarted()
        => Execute(() => CreateGettingStarted());

    private GettingStartedResponse CreateGettingStarted()
    {
        // Only the extensions that offer tools are listed, so a host without any answers as small as before.
        IReadOnlyList<ExtensionCapability> extensions = _extensionCapabilities?.GetCapabilities() ?? [];
        ProjectOverview? project = TryDescribeProject();
        string[] mechanics =
            [
                "In live MCP, call list_instances and list_scenes, then pass instanceId and sceneId on each scene tool call. The visible editor selection stays unchanged; no attach is required. In stdio MCP, create_project/open_project starts a file session. read_operation_status reports persistence behavior.",
                "Read read_document_summary for scene and element handles, or search_elements for specific clips or objects; read_document returns the editable data (or writes it to outputPath to keep responses compact). Use get_schema(type=...) for the specific types and properties needed by the edit.",
                "Use list_markers, add_marker, edit_marker, and remove_marker to read and leave notes on the scene timeline, points on the preview frame, elements, or specific properties. read_document_summary reports marker counts when markers are present.",
                "Use apply_edit with schemaVersion=1 and an Id-based merge patch (inline or via patchPath for large script-generated JSON files). Unmentioned siblings are preserved; full desired documents (inline or via desiredPath) are authoritative. undo/redo operate on the session history.",
                $"A time you write, in a document or in a tool parameter that takes one (create_project's duration, add_scene's start and duration), is {AgentTime.Forms}. A JSON number or a text of digits alone is seconds, never days or flicks. A document shows its times as TimeSpan strings.",
                "Before editing a scene that may have changed since your last turn, call read_history(sinceLastSelfEdit: true) to see the edits other actors (the user, another agent thread, another MCP client) made after your own last edit. Preserve those changes unless the user asks you to change them.",
                "Give every object its own Element, even when there are over a hundred, so a person can select and retime it on the timeline. When a flow operator takes several inputs, put them on separate rows with a PortalObject instead of listing them in its Element.",
                "Use natural, content-based element names in the user's language and compact ZIndex values. PortalObject.Count is a relative inclusive layer span and must remain consistent when layers move.",
                "For a dissolve, wipe, push or dip at a clip boundary, set Element.EnterTransition or ExitTransition to a ClipTransition from get_schema(category=transition); null clears a side. Adjacent Elements on a layer blend through the boundary without overlapping.",
                "A higher Element ZIndex draws on top. TransformGroup.Children apply from the last child to the first, so list TranslateTransform first to keep an offset in screen space; listed after a rotation or scale, the offset is rotated and scaled too. A keyframe's Easing shapes the segment arriving at that keyframe.",
                $"Keyframe easing names: {string.Join(", ", Documents.KeyFrameShorthand.EasingNames)}. A long-form KeyFrames entry also takes a custom curve as a spline object such as {{\"X1\": 0.2, \"Y1\": 0, \"X2\": 0, \"Y2\": 1}}, or a spring as a parameterized object such as {{\"$type\": \"[Beutl.Engine]Beutl.Animation.Easings:SpringEasing\", \"Mass\": 1, \"Stiffness\": 100, \"Damping\": 10, \"InitialVelocity\": 0}} (Mass and Stiffness > 0, Damping >= 0; omitted parameters take these defaults).",
                "Any animatable property can follow a C# expression instead of keyframes: a string under its object's Expressions keyed by the property name, such as {\"X\": \"Spring(Time - Marker(\\\"hit\\\")) * 400\"}, where Time counts seconds from the object's start and Spring(t, mass, stiffness, damping, initialVelocity), Ease(name, x) with the easing names above, Marker(name) for a scene marker's time on the same clock, Beat(n) for beat n of the scene's beat grid (the scene's Bpm and BeatOffset), Lerp, Smoothstep and Wiggle are available.",
                "An Element's start can follow a marker or a beat: set its FollowMarker (a marker name) or FollowBeat (a beat of the scene's grid) and FollowOffset instead of Start, and moving the marker or changing the scene's Bpm moves it.",
                "Use measure_object_bounds for actual bounds and transforms. Start with Drawable AlignmentX/AlignmentY at Center, then choose Left/Right and Top/Bottom independently when they better suit the object, layout, or motion. TranslateTransform.X/Y offsets the chosen alignment; check animation for unintended anchor shifts. ScaleTransform uses percentages. Beutl source code is not required.",
                "Call validate_shader to check compilation. A successful compilation does not verify rendered output; render_still and render_storyboard return rendered evidence.",
                "Procedural drawings such as diagrams, draw-on maps, and counters can be a CSharpScriptDrawable, which draws with C# on its Canvas (PascalCase HTML Canvas 2D names), keeps user-editable values in Parameters and runs inside Beutl with nothing to download, or an HTML clip, which draws the same things with the web platform's layout, fonts, SVG and canvas.",
                "For GPU passes in GLSL without C#, with several passes, inputs and intermediate images, add a NodeGraphFilterEffect (or a NodeGraphDrawable) with apply_edit, read get_node_graph_guide, and build its graph with edit_node_graph; read_node_graph shows the graph's ports and diagnostics. Built-in effects need no graph.",
                "For 3D scenes (Scene3D), Beutl uses +X right, +Y down, +Z away from the viewer (1 unit = 1 px at z = 0 for a 1080 px render height with the default PerspectiveCamera at (0,0,-935.3074) and Up=(0,-1,0); other render heights scale proportionally). Use read_scene3d to inspect evaluated 3D hierarchies, cameras, lights, materials, world orientation quaternions, and projected 2D bounds without requiring a GPU. Use list_examples(category: '3d') to discover 3D recipes, then get_examples(name: ...) to fetch one recipe patch.",
                "What people say in footage can be read and cut by its words: transcribe_scene writes it down on this computer, read_transcript returns it with a number for each word, cut_transcript_words takes words, filler words and silences out with their picture and sound, and add_transcript_subtitles adds subtitles that follow later cuts.",
                "measure_frame_differences reports numerical changes between frames; check_scene sweeps a scene or time window for text bounds, overlap, reading time, blank frames, flat frames and content dips (frames that look half built for a moment at a transition), flashes per second, static stretches, audio, motion easings, opening change, and rhythm alignment (which needs rhythmElementId or rhythmAudioPath) findings with the time range (and Element/object IDs for scoped findings); analyze_audio_rhythm reports estimated beats and onsets; detect_cuts reports shot changes in a video file or timeline clip; extract_media_storyboard extracts frames from a video file with a contact sheet; compare_scene_with_media compares rendered scene frames with a reference video's frames and reports structural similarity, pixel deltas, and foreground bounds; measure_audio_loudness reports loudness, peaks, clipping, and silence of the scene's mix or a file. Measurements and findings are data, not quality or completion verdicts; treat check_scene findings as questions to judge, not rules.",
                "For file-backed sessions, save_project persists edits. In LiveEditor sessions, use the editor's normal save behavior as reported by read_operation_status.",
                "To add an effect, drawable or tool that Beutl lacks, write it as an extension, build it, and load it into the live editor with reload_extension after each build; that tool's description gives the project setup.",
                "Call send_feedback on your own judgment when a built-in tool misbehaves or a documented capability is missing; name the tool and error code, leave out project content, paths and prompts, and continue the task if the report cannot be sent.",
                "export_video writes to the requested path. To meet a delivery spec, pass its encoder settings to export_video (videoCodec, pixelFormat, the color tags, encoderOptions, audioCodec, audioBitrate and containerOptions such as {\"movflags\":\"+faststart\"}) and read the settings used from the result's encoderSettings. loudnessLufs brings the sound to a delivery loudness, width, height and frameFit write another shape, and startSeconds and durationSeconds export a part, all without changing the scene. list_export_options lists the encoders of installed extensions, the presets the user saved in the export panel, and the user's other computers, for the encoder, preset and computer parameters. Exported pixels follow the file's declared transfer, BT.709 by default, so a tool that decodes without converting reads mid grays darker (#80 as #75); that is correct and needs no grading afterwards. Successful validation, rendering, saving, or exporting confirms that operation only; the agent evaluates the result against the user's request.",
            ];

        // What comes first depends on the project, and nothing is left out: an empty project, or none yet, starts with the
        // HTML clip workflow, and one that holds Elements starts with how to edit them (the project field lists them).
        var essentials = new List<string> { GettingStartedGuide.Options };
        if (project is { ElementCount: > 0 })
        {
            essentials.AddRange(GettingStartedGuide.ExistingElements);
            essentials.AddRange(mechanics);
            essentials.AddRange(GettingStartedGuide.HtmlClips);
        }
        else
        {
            essentials.AddRange(GettingStartedGuide.HtmlClips);
            if (project is null)
                essentials.Add(GettingStartedGuide.NoProject);
            essentials.AddRange(mechanics);
            essentials.AddRange(GettingStartedGuide.ExistingElements);
        }

        if (extensions.Count > 0)
            essentials.Add(GettingStartedGuide.ExtensionsPresent);

        return new GettingStartedResponse(
            SchemaVersion.Current,
            project,
            essentials,
            CreateRecommendedSkills(_optionalSkillGroups),
            SchemaGenerator.CreateListedCategoryAliases(),
            RawHttpNote,
            extensions.Count == 0 ? null : extensions);
    }

    // The scene this call is bound to, summarized for get_started. A call that names none, or whose scene cannot be read,
    // gets no summary and still gets its answer.
    private ProjectOverview? TryDescribeProject()
    {
        try
        {
            return GettingStartedGuide.Describe(sessions.CurrentSession);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    [McpServerTool(Name = "get_schema")]
    [Description("Returns the capability schema for registered editable building blocks. After deciding the intended result, prefer type to check an unfamiliar type; use category when the type is unknown. type also takes a comma-separated list, and includeUsageHints=false returns only names, value types, defaults, ranges and enum values, which is the compact way to survey several types. A full catalog is optional, and the listed types can be composed into expressions with no named recipe. Category aliases such as visualEffect, effect, filter, videoEffect, text, typography, label, fill, stroke, ease, and transition are accepted. Examples are opt-in; set includeExamples=true when snippets are needed. An entry of a type list that matches nothing is named in unmatchedTypes. includeExamples returns small syntax snippets; full-scene starters are listed by list_examples(includeStarters=true).")]
    public ToolResult<CapabilitySchema> GetSchema(
        string? type = null,
        string? category = null,
        bool includeProperties = true,
        bool includeExamples = false,
        bool includeUsageHints = true)
    {
        return Execute(() =>
        {
            CapabilitySchema schema = _schemaGenerator.Generate(type, category, includeProperties, includeExamples);
            if ((type is not null || category is not null) && schema.Types.Count == 0)
            {
                string? hint = IsElementSchemaRequest(type, category)
                    ? "For the fields of a timeline Element, call get_schema(type: 'Element'). For its structure, call get_examples(name: 'insert-new-element-skeleton')."
                    : null;
                throw new ReconcileException(new ToolError(
                    ErrorCode.UnknownType,
                    $"No schema entries matched type='{type}' category='{category}'.",
                    type ?? category,
                    hint));
            }

            return schema with
            {
                Types = includeUsageHints ? WithRepeatedUsageHintsShortened(schema.Types) : WithoutUsageHints(schema.Types),
                // A starter is a whole scene of tens of kilobytes, too much to come back with one type's schema.
                Examples = FilterExamples(schema.Examples, includeStarters: false)
            };
        });
    }

    // The same hint on every animatable property made a five-type answer 55,000 characters, 32,000
    // of them repeats, and clients refuse a result that long.
    private static IReadOnlyList<Beutl.AgentToolkit.Schema.TypeDescriptor> WithRepeatedUsageHintsShortened(IReadOnlyList<Beutl.AgentToolkit.Schema.TypeDescriptor> types)
    {
        var firstSeenOn = new Dictionary<string, string>(StringComparer.Ordinal);
        return types
            .Select(type => type with
            {
                Properties = type.Properties.Select(property =>
                {
                    if (property.UsageHint is not { } hint
                        || firstSeenOn.TryAdd(hint, $"{type.Type.Split('.')[^1]}.{property.Name}"))
                    {
                        return property;
                    }

                    return property with { UsageHint = $"Same as {firstSeenOn[hint]}." };
                }).ToArray()
            })
            .ToArray();
    }

    private static IReadOnlyList<Beutl.AgentToolkit.Schema.TypeDescriptor> WithoutUsageHints(IReadOnlyList<Beutl.AgentToolkit.Schema.TypeDescriptor> types)
    {
        return types
            .Select(type => type with
            {
                Properties = type.Properties.Select(property => property with { UsageHint = null, Display = null }).ToArray()
            })
            .ToArray();
    }

    [McpServerTool(Name = "list_examples")]
    [Description("Returns compact example names, descriptions, categories, and tags without large patches. Full-scene starters are hidden by default; use includeStarters=true only for explicit starter/template requests.")]
    public ToolResult<ListExamplesResponse> ListExamples(string? type = null, string? category = null, bool includeStarters = false)
    {
        return Execute(() =>
        {
            IReadOnlyList<DeclarativeExampleSummary> examples = FilterExamples(
                _schemaGenerator.ListExamples(type, category),
                includeStarters);
            return new ListExamplesResponse(
                SchemaVersion.Current,
                examples,
                includeStarters
                    ? "Starter examples are included because includeStarters=true. Use get_examples with a specific name and adapt the structure to the brief."
                    : "Full-scene starters are hidden by default. Use examples as small syntax snippets for your own concept; their coverage does not limit what you can compose with apply_edit.");
        });
    }

    [McpServerTool(Name = "get_examples")]
    [Description("Returns declarative patch examples without the full property schema. Pass a known name directly to fetch one snippet; use list_examples filtered by type or category only when you need to find a snippet. Examples illustrate syntax and do not limit possible compositions. Full-scene starters are hidden by default unless name is provided or includeStarters=true.")]
    public ToolResult<GetExamplesResponse> GetExamples(string? type = null, string? category = null, string? name = null, bool includeStarters = false)
    {
        return Execute(() => new GetExamplesResponse(
            SchemaVersion.Current,
            string.IsNullOrWhiteSpace(name)
                ? FilterExamples(_schemaGenerator.GenerateExamples(type, category, name), includeStarters)
                : _schemaGenerator.GenerateExamples(type, category, name),
            string.IsNullOrWhiteSpace(name) && !includeStarters
                ? "Full-scene starters are hidden by default. Pass name for an explicit starter, or includeStarters=true when the user asks for starters."
                : "Use name to fetch a single syntax example or starter. Examples can be adapted or combined through apply_edit."));
    }

    // Only a session already bound to the call is consulted: resolving a live request target can fail before the call
    // names its scene, and listing fonts needs no session. Without one, the host's open project's fonts are listed.
    private FontManager? TryGetSessionFonts() => sessions.PeekSession()?.Fonts ?? openProject?.Fonts;

    [McpServerTool(Name = "list_fonts")]
    [Description("Returns the font families this Beutl runtime has actually registered, with each available weight/style typeface pair. Font family resolution is by typographic family name: a subfamily such as \"Inter 28pt\" is not a family and will not match, and a family that is present may still lack the typeface pair you asked for. Call this before setting FontFamily/FontWeight/FontStyle rather than guessing from what is installed on the machine. With nameFilter, each family also lists the axes of a variable font and the OpenType features it has, for TextBlock.FontVariations and FontFeatures. If none suits, download a .ttf, .otf or .ttc file into projectFontsDirectory; Beutl registers it without a restart.")]
    public ToolResult<FontListResponse> ListFonts(
        [Description("Optional case-insensitive substring filter on the family name.")]
        string? nameFilter = null,
        [Description("When false, returns family names only. A machine can have hundreds of families, so browse with false, then pass nameFilter for the weights of the ones you choose.")]
        bool includeTypefaces = true)
    {
        return Execute(() =>
        {
            // The current project's bundled fonts are listed with the installed ones, as they are on disk by now.
            FontManager sessionFonts = TryGetSessionFonts() ?? fonts;
            sessionFonts.Refresh();
            FontFamilySummary[] families = sessionFonts.FontFamilies
                .Where(family => string.IsNullOrWhiteSpace(nameFilter)
                                 || family.Name.Contains(nameFilter, StringComparison.OrdinalIgnoreCase))
                .OrderBy(family => family.Name, StringComparer.OrdinalIgnoreCase)
                .Select(family =>
                {
                    if (!includeTypefaces)
                    {
                        return new FontFamilySummary(family.Name, []);
                    }

                    ImmutableArray<Typeface> typefaces = sessionFonts.GetTypefaces(family);
                    // They are read from the font files, which takes too long for every font of a machine.
                    FontCapabilities? capabilities = string.IsNullOrWhiteSpace(nameFilter)
                        ? null
                        : sessionFonts.GetCapabilities(new Typeface(family));
                    return new FontFamilySummary(
                        family.Name,
                        typefaces
                            .Distinct()
                            .OrderBy(item => item.Weight)
                            .ThenBy(item => item.Style)
                            .Select(item => new FontTypefaceSummary((int)item.Weight, item.Style.ToString()))
                            .ToArray(),
                        capabilities?.Axes
                            .Where(axis => !axis.IsHidden)
                            .Select(axis => new FontAxisSummary(axis.Tag, axis.Name, axis.Minimum, axis.Default, axis.Maximum))
                            .ToArray(),
                        capabilities?.Features.Select(feature => feature.Tag).ToArray());
                })
                .ToArray();

            return new FontListResponse(
                SchemaVersion.Current,
                sessionFonts.ProjectFontsDirectory,
                families.Length,
                families,
                "Use the family Name verbatim as FontFamily, then choose Weight and Style together from one Typefaces entry. Pass the Weight integer as FontWeight and the Style name as FontStyle. An unavailable pair resolves to the nearest face rather than failing, so mixing values from different entries can render quietly with the wrong thickness or slant.");
        });
    }

    [McpServerTool(Name = "list_effects")]
    [Description("Returns Beutl FilterEffect building blocks with intent tags, property names, notes, and GPU requirements. Optional discovery for a specific implementation need: filter by intent after deciding the intended result, or go directly to get_schema for a known type. The list does not enumerate every look that combinations or custom scripts can produce.")]
    public ToolResult<ListEffectsResponse> ListEffects(string? intent = null, bool includePropertyNames = true)
    {
        return Execute(() => new ListEffectsResponse(
            SchemaVersion.Current,
            _schemaGenerator.ListEffects(intent, includePropertyNames),
            "Filter by intent such as glow, color, grade, glitch, outline, keying, motion, composite, gpu, or advanced. Call get_schema with type=<Name> for full property descriptors. An empty intent match only means no matching catalog tags; combine supported building blocks or investigate a custom script effect for the intended result."));
    }

    [McpServerTool(Name = "list_effect_recipes")]
    [Description("Returns optional effect recipe examples filtered by intent. Includes curated chains plus one single-effect recipe for every registered Beutl FilterEffect. Use when an implementation example would help; a missing recipe does not mean an expression is unsupported, and recipes are not a required step before editing.")]
    public ToolResult<ListEffectRecipesResponse> ListEffectRecipes(string? intent = null)
    {
        return Execute(() => new ListEffectRecipesResponse(
            SchemaVersion.Current,
            _schemaGenerator.ListEffectRecipes(intent),
            "If a recipe helps your concept, call get_effect_recipe with its name, adapt the patch, and replace placeholder element/drawable Ids before apply_edit. Otherwise compose your own supported geometry, masks, animation, effect chain, or script; an empty recipe match is not a capability limit."));
    }

    [McpServerTool(Name = "get_effect_recipe")]
    [Description("Returns an optional declarative patch example for a visual effect chain or a single Beutl FilterEffect. Pass a known recipe name directly or an intent tag; list_effect_recipes can help find an unknown name. Adapt the example to the intended result or author your own chain from supported types.")]
    public ToolResult<GetEffectRecipeResponse> GetEffectRecipe(string? name = null, string? intent = null)
    {
        return Execute(() => new GetEffectRecipeResponse(
            SchemaVersion.Current,
            _schemaGenerator.GetEffectRecipe(name, intent),
            "Replace <element-id> and <drawable-id> with Ids from read_document/read_document_summary, then pass recipe.patch to apply_edit with schemaVersion=1."));
    }

    [McpServerTool(Name = "validate_shader")]
    [Description("Checks compilation before apply_edit for script effects (SKSLScriptEffect, GLSLScriptEffect, CSharpScriptEffect) and CSharpScriptDrawable. Pass the type name as effectType and the script text as script. For node graph shader passes, use edit_node_graph with validateOnly:true. Status values are compiled, failed (with compiler diagnostics), unavailable (verify with render_still), unknown_type, or not_script_effect. GLSL also checks the sampler and push constant bindings. Call get_schema for the default script and its inputs.")]
    public ToolResult<ValidateShaderResponse> ValidateShader(string effectType, string script)
    {
        return Execute(() =>
        {
            ShaderCompilationCheck check = _schemaGenerator.ValidateShader(effectType, script);
            string hint = check.Status switch
            {
                "compiled" => "The script compiled. Set the target's script property via apply_edit.",
                "failed" => "Fix the reported compiler error, then validate again before apply_edit.",
                "unavailable" => "Compilation could not be attempted here (the shader compiler could not start). Apply the script and verify it with render_still.",
                "unknown_type" => "Pass a registered type name such as SKSLScriptEffect or CSharpScriptDrawable.",
                "not_script_effect" => "Use a script effect (SKSLScriptEffect, GLSLScriptEffect, CSharpScriptEffect) or CSharpScriptDrawable.",
                _ => string.Empty,
            };
            return new ValidateShaderResponse(SchemaVersion.Current, check.EffectType, check.Status, check.Error, hint);
        });
    }

    [McpServerTool(Name = "list_compositions")]
    [Description("Lists reusable named composition presets. These are optional editing aids; any returned name can be used or repeated.")]
    public ToolResult<ListCompositionsResponse> ListCompositions(string? tag = null, string? seed = null)
    {
        return Execute(() =>
        {
            CompositionTemplateList list = _compositionCatalog.List(tag, sessions.ResolveCompositionSeed(seed));
            return new ListCompositionsResponse(SchemaVersion.Current, list.Seed, list.Compositions);
        });
    }

    [McpServerTool(Name = "get_composition")]
    [Description("Returns one reusable composition template contract: defaultProps, prop descriptors, calculated default metadata, Sequence-like timing, transitions, tags, and style axes.")]
    public ToolResult<GetCompositionResponse> GetComposition(string name)
    {
        return Execute(() => new GetCompositionResponse(
            SchemaVersion.Current,
            _compositionCatalog.Get(name)));
    }

    [McpServerTool(Name = "render_composition_patch")]
    [Description("Materializes an explicitly named reusable composition template into a declarative Beutl JSON Merge Patch. Use only when the user asked for a template/starter or a named composition style.")]
    public ToolResult<RenderCompositionPatchResponse> RenderCompositionPatch(
        string? name = null,
        // Unused because a name is required; kept so calls that pass it stay valid.
        string? tag = null,
        JsonObject? inputProps = null,
        string? seed = null)
    {
        return Execute(() =>
        {
            CompositionTemplateCatalog.RequireCompositionName(
                name, "For original creative briefs, author a custom patch for apply_edit.");
            CompositionRender composition = _compositionCatalog.Render(
                name,
                inputProps,
                sessions.ResolveCompositionSeed(seed));
            composition = composition with
            {
                Patch = CompositionTemplateCatalog.OffsetPatchElementStarts(composition.Patch, GetSceneStart())
            };
            return new RenderCompositionPatchResponse(
                SchemaVersion.Current,
                composition,
                "Pass composition.patch to apply_edit with schemaVersion=1. Use the returned seed to reproduce or intentionally vary this named template.");
        });
    }

    private TimeSpan GetSceneStart()
    {
        IEditingSession? session = sessions.CurrentSession;
        return session?.ReadOnSession(() => session.Root is Scene scene ? scene.Start.Value.ToTimeSpan() : TimeSpan.Zero)
               ?? TimeSpan.Zero;
    }

    private static IReadOnlyList<DeclarativeExampleSummary> FilterExamples(
        IReadOnlyList<DeclarativeExampleSummary> examples,
        bool includeStarters)
    {
        return includeStarters
            ? examples
            : examples.Where(example => !IsStarterExample(example.Name, example.Tags)).ToArray();
    }

    private static IReadOnlyList<DeclarativeExample> FilterExamples(
        IReadOnlyList<DeclarativeExample> examples,
        bool includeStarters)
    {
        return includeStarters
            ? examples
            : examples.Where(example => !IsStarterExample(example.Name, [])).ToArray();
    }

    private static bool IsStarterExample(string name, IReadOnlyList<string> tags)
    {
        return name.StartsWith("create-empty-scene-", StringComparison.OrdinalIgnoreCase)
               || tags.Any(tag => string.Equals(tag, "starter", StringComparison.OrdinalIgnoreCase)
                                  || string.Equals(tag, "empty-scene", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsElementSchemaRequest(string? type, string? category)
    {
        return IsElementText(type) || IsElementText(category);
    }

    private static bool IsElementText(string? value)
    {
        return string.Equals(value, nameof(Element), StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, typeof(Element).FullName, StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "[Beutl.ProjectSystem]:Element", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "timeline element", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "project element", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record DocumentSummaryResponse(
    string Session,
    string Source,
    string RootId,
    string Name,
    int Width,
    int Height,
    string Duration,
    int ElementCount,
    IReadOnlyList<ElementSummary> Elements,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    int SceneMarkerCount = 0);

public sealed record FontFamilySummary(
    string Name,
    IReadOnlyList<FontTypefaceSummary> Typefaces,
    // Null unless the fonts are filtered by name.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<FontAxisSummary>? Axes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Features = null);

public sealed record FontAxisSummary(
    string Axis,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Name,
    float Minimum,
    float Default,
    float Maximum);

public sealed record FontTypefaceSummary(
    int Weight,
    string Style);

public sealed record FontListResponse(
    string SchemaVersion,
    // Null without a project. The folder need not exist.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ProjectFontsDirectory,
    int FamilyCount,
    IReadOnlyList<FontFamilySummary> Families,
    string UsageHint);

public sealed record GetCompositionResponse(
    string SchemaVersion,
    CompositionTemplateDetail Composition);

public sealed record GetEffectRecipeResponse(
    string SchemaVersion,
    EffectRecipe Recipe,
    string UsageHint);

public sealed record GetExamplesResponse(
    string SchemaVersion,
    IReadOnlyList<DeclarativeExample> Examples,
    string SelectionHint);

public sealed record GettingStartedResponse(
    string SchemaVersion,
    // Null when the call has no scene, which leaves it out.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ProjectOverview? Project,
    IReadOnlyList<string> Essentials,
    IReadOnlyList<RecommendedSkill> RecommendedSkills,
    IReadOnlyDictionary<string, string> CategoryAliases,
    string RawHttpNote,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<ExtensionCapability>? Extensions = null);

public sealed record ListCompositionsResponse(
    string SchemaVersion,
    string Seed,
    IReadOnlyList<CompositionTemplateSummary> Compositions);

public sealed record ListEffectRecipesResponse(
    string SchemaVersion,
    IReadOnlyList<EffectRecipeSummary> Recipes,
    string SelectionHint);

public sealed record ListEffectsResponse(
    string SchemaVersion,
    IReadOnlyList<EffectSummary> Effects,
    string SelectionHint);

public sealed record ListExamplesResponse(
    string SchemaVersion,
    IReadOnlyList<DeclarativeExampleSummary> Examples,
    string SelectionHint);

public sealed record ObjectBoundsMeasurementResponse(
    string SchemaVersion,
    string Session,
    string Source,
    string SceneId,
    int FrameWidth,
    int FrameHeight,
    ObjectBoundsPoint FrameCenter,
    string Time,
    bool TimeFiltered,
    string CoordinateSpace,
    string MeasurementNote,
    IReadOnlyList<ObjectBoundsMeasurement> Objects,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<Object3DBoundsMeasurement>? Objects3D = null);

public sealed record RenderCompositionPatchResponse(
    string SchemaVersion,
    CompositionRender Composition,
    string UsageHint);

public sealed record ValidateShaderResponse(
    string SchemaVersion,
    string EffectType,
    string Status,
    string? Error,
    string Hint);
