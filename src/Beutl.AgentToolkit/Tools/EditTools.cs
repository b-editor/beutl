using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.JsonConverters;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;
using MergePatchApplier = Beutl.AgentToolkit.MergePatch.MergePatch;

namespace Beutl.AgentToolkit.Tools;

public sealed record CompositionRunSummary(
    string Name,
    string Seed,
    JsonObject InputProps,
    JsonObject ResolvedProps,
    CompositionMetadata Metadata,
    IReadOnlyList<CompositionSequenceDescriptor> Sequences,
    IReadOnlyList<CompositionTransitionDescriptor> Transitions
);

public sealed record CompositionPlanPreview(
    bool Valid,
    int ChangeCount,
    IReadOnlyDictionary<string, int> Operations,
    string UsageHint
);

public sealed record PlanCompositionResponse(
    string SchemaVersion,
    string PlanId,
    CompositionRunSummary Composition,
    CompositionPlanPreview Plan,
    ReconcilePlan? DetailedPlan
);

// Result is what apply_edit answers for the same change: the full response of a small composition, the summary of a large one.
public sealed record ApplyCompositionResponse(
    string SchemaVersion,
    CompositionRunSummary Composition,
    string? AppliedPlanId,
    ApplyEditResponse Result
);

public sealed record AppliedEntityId(string Id, string Path, string? Type, string? Name);

// A change as the summary of a large edit lists it: without the subtree an insert or a removal carries, and with
// a short scalar as a value only. A value that is left out is absent rather than null.
public sealed record FirstChange(
    string Operation,
    string Path,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Index = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonNode? OldValue = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonNode? NewValue = null
);

public sealed record ApplyEditResponse(
    bool Valid,
    IReadOnlyDictionary<string, int> Operations,
    int ChangeCount,
    IReadOnlyDictionary<string, int> ValidationStatuses,
    int ValidationCount,
    IReadOnlyList<AppliedEntityId> CreatedIds,
    int CreatedIdCount,
    // What a full desired document kept: the entries that omitted Id and took that of the sibling with their type and Name, and
    // how many there are. Both are left out when no entry did, as for every patch.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<KeptEntityId>? KeptIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? KeptIdCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<ChangeSetEntry>? Changes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<ValidationOutcome>? Validation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonArray? AppliedChangeSet = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonObject? Document = null,
    // The three below are written by the summary of a large edit only; see EditTools.ResponseSummary.cs.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ValidationOutcome>? Warnings =
        null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<FirstChange>? FirstChanges = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Hint = null
);

public sealed record DuplicateObjectResponse(
    bool Valid,
    string ElementId,
    string ObjectId,
    IReadOnlyList<AppliedEntityId> CreatedIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? GroupId = null
);

internal sealed record DuplicateObjectLocation(
    Element Element,
    EngineObject Source,
    DrawableGroup? ParentGroup,
    string? ParentGroupPath = null
);

internal sealed record ResolvedEdit(JsonObject Document, HashSet<Guid> KnownNewIds);

[McpServerToolType]
public sealed partial class EditTools(AgentSessionManager sessions) : ToolBase
{
    // Validates font families against the session's project fonts.
    private Reconciler ReconcilerFor(IEditingSession session) => new(session.Fonts);

    // For the edit of an agent, whose times written as numbers are seconds. An edit the toolkit builds, such as a duplicate,
    // holds flick counts and goes through ReconcilerFor. The full desired document of an agent keeps the Ids of the entries it
    // rebuilds, matched by type and Name; only Apply does that, as a patch carries the Ids it means. An Element that the agent
    // inserts with a composition for its page gets the Elements of the clips, as it does when a person adds the file.
    private Reconciler AgentReconcilerFor(IEditingSession session) =>
        new(session.Fonts)
        {
            ReadsNumbersAsSeconds = true,
            KeepsIdsByName = true,
            SplitsCompositions = true,
        };

    private readonly CompositionTemplateCatalog _compositionCatalog = new();

    [McpServerTool(Name = "apply_edit")]
    [Description(
        "Atomically applies a declarative desired document or JSON Merge Patch through Beutl history. In live MCP, pass sceneId on each call; the visible editor selection stays unchanged. Supply exactly one of desired, patch, desiredPath, or patchPath; prefer patch (or patchPath for large script-generated patches) for targeted edits. Locks are honored as in the timeline: an Element with IsLocked=true, or whose ZIndex has a Layers entry with IsLocked=true, cannot be changed, moved, deleted, grouped or ungrouped, and no element can be inserted or moved onto a locked layer. Agents may set IsLocked to true on an element or a layer but cannot unlock either; only the user can. For file-backed sessions, call save_project after each major successful apply_edit. The response is compact by default: appliedChangeSet plus createdIds for follow-up edits. createdIds lists only entities you can address later — animations and keyframes are reached through their owning property, never by Id, so they are excluded; pass quiet:true to narrow it further to named entities. createdIdCount always carries the true total. A full desired document (desired or desiredPath) keeps the Ids of what it rebuilds: an entry that omits Id in a list of Id-bearing entries (Elements, Objects, effect and transform Children, Markers, Inputs, Layers) takes the Id of the sibling with the same $type and the same Name (Layers entries match TimelineLayer even when $type is omitted), so the markers, links and Ids you hold survive a rebuild from a script. Siblings with the same Name match in order; an entry with no Name, a new Name or an Id is handled as before, and a Name that the document holds a different number of times than the scene is a warning. keptIds, with keptIdCount, lists the entries that kept an Id. A response that would run past "
            + SummaryThresholdText
            + " characters (roughly two inserted elements of three objects each, or thirty changed properties) is a summary instead, and the edit is applied in full all the same: valid, operations, counts, createdIds limited to the entities the edit inserted itself (reach the objects inside them with search_elements, or read_document with rootId), keptIds (cut when long), warnings, firstChanges (the first "
            + SummaryChangeLimitText
            + " changes, with a value only where it is a short scalar) and a hint, without changes, validation and appliedChangeSet; pass quiet:false with the edit to get those in full. Set includeDocument=true only when you need the full updated document. A time in a document (Element Start and Length, Scene Duration, a keyframe's KeyTime, any other time property) is "
            + AgentTime.Forms
            + "; a document shows its times as TimeSpan strings. Keyframes accept a shorthand: Animations.<Property> = {\"$kf\": [[seconds, value, easing?], ...]} or [{\"t\": seconds, \"v\": value, \"easing\": name}, ...]. The animation and keyframe $type discriminators are inferred from the property's value type and the easing takes a bare name such as CubicEaseOut. Sibling members (UseGlobalClock, Id) still apply; the explicit form is also accepted."
    )]
    public ToolResult<ApplyEditResponse> ApplyEdit(
        [Description(
            "Full desired declarative document. Uses PascalCase properties, $type discriminators, stable Id fields, typed properties for transforms/geometry/pens/brushes/effects, Animations.<Property>.KeyFrames for keyframes, and schemaVersion. Full desired documents are authoritative: omitted child arrays such as Elements or Objects can delete existing content, so use patch for partial edits. An entry that omits Id keeps the Id of the sibling with the same $type and Name, so give entries Names to keep their Ids."
        )]
            JsonObject? desired = null,
        [Description(
            "JSON Merge Patch. Objects follow RFC 7396; Id-bearing arrays such as Elements, Objects, GradientStops, transform/effect Children, audio effect Children, and KeyFrames are merged by Id. Omit Id to insert; use {Id,$delete:true} to delete; use $index/$after/$before to reorder non-keyframe arrays. Unmentioned siblings are preserved. To wholesale-replace an Id-bearing array (e.g. swap a FilterEffectGroup.Children chain) instead of merging into it, make the FIRST array element the sentinel {\"$replace\":true}; the remaining elements rebuild the array in order (they may omit Id to be minted fresh, or reuse an Id to keep that child), and an array of just [{\"$replace\":true}] clears it. Replacement elements cannot also carry $delete or $index/$after/$before."
        )]
            JsonObject? patch = null,
        [Description(
            "Declarative document schema version. Required for patch/patchPath; for desired/desiredPath, pass it here or include schemaVersion in the document. Mismatches are rejected instead of silently dropping content."
        )]
            string? schemaVersion = null,
        [Description(
            "Return the full updated document. Defaults to false to keep apply_edit responses compact; prefer createdIds or read_document_summary for follow-up edits."
        )]
            bool includeDocument = false,
        [Description(
            "When true, return only validity, operation/validation counts, and the named entries of createdIds. Set false when you need detailed changes, validation, or appliedChangeSet even from a large edit. Omit it to get them from an edit whose response stays under "
                + SummaryThresholdText
                + " characters and a summary from a larger one. createdIdCount always reports how many entities were created, so a trimmed list never hides the total."
        )]
            bool? quiet = null,
        [Description(
            "Absolute path to a UTF-8 JSON file containing the full desired declarative document object. Mutually exclusive with desired, patch, and patchPath."
        )]
            string? desiredPath = null,
        [Description(
            "Absolute path to a UTF-8 JSON file containing a JSON Merge Patch object. Mutually exclusive with desired, patch, and desiredPath."
        )]
            string? patchPath = null,
        CancellationToken cancellationToken = default
    )
    {
        return Execute(() =>
        {
            IEditingSession session = sessions.RequireSession();
            RequireExactlyOneEdit(desired, patch, desiredPath, patchPath);
            JsonObject? desiredDocument = desiredPath is not null
                ? ToolJsonFiles.ReadObject(desiredPath, nameof(desiredPath))
                : desired;
            JsonObject? patchDocument = patchPath is not null
                ? ToolJsonFiles.ReadObject(patchPath, nameof(patchPath))
                : patch;
            ReconcileResult result = desiredDocument is not null
                ? AgentReconcilerFor(session)
                    .Apply(
                        session,
                        ResolveDesiredEdit(desiredDocument, schemaVersion),
                        cancellationToken: cancellationToken
                    )
                // Resolve the patch inside the reconcile dispatch so the read + merge is atomic with
                // the mutation on a live session (see Reconciler.ApplyFromCurrent).
                : AgentReconcilerFor(session)
                    .ApplyFromCurrent(
                        session,
                        current =>
                        {
                            ResolvedEdit resolved = ResolvePatchEdit(current, patchDocument!, schemaVersion);
                            return (resolved.Document, resolved.KnownNewIds);
                        },
                        cancellationToken
                    );

            return CreateApplyEditResponse(result, includeDocument, quiet);
        });
    }

    private static void RequireExactlyOneEdit(
        JsonObject? desired,
        JsonObject? patch,
        string? desiredPath,
        string? patchPath
    )
    {
        int supplied =
            (desired is not null ? 1 : 0)
            + (patch is not null ? 1 : 0)
            + (desiredPath is not null ? 1 : 0)
            + (patchPath is not null ? 1 : 0);
        if (supplied != 1)
        {
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    "Supply exactly one of desired, patch, desiredPath, or patchPath."
                )
            );
        }
    }

    private static JsonObject ResolveDesiredEdit(JsonObject desired, string? schemaVersion)
    {
        JsonObject document = (JsonObject)desired.DeepClone();
        if (schemaVersion is not null)
        {
            document[SchemaVersion.PropertyName] = schemaVersion;
        }

        return document;
    }

    private static ResolvedEdit ResolvePatchEdit(JsonObject current, JsonObject patch, string? schemaVersion)
    {
        SchemaVersion.EnsureKnown(schemaVersion);
        JsonNode? merged = MergePatchApplier.Apply(current, patch, out HashSet<Guid> mintedIds);
        if (merged is not JsonObject mergedObject)
        {
            throw new ReconcileException(
                new ToolError(ErrorCode.ValidationRejected, "Patch must produce a document object.")
            );
        }

        SchemaVersion.Stamp(mergedObject);
        HashSet<Guid> knownNewIds = CollectionReconciler.CollectInsertedIds(current, mergedObject, mintedIds);
        knownNewIds.UnionWith(mintedIds);
        return new ResolvedEdit(mergedObject, knownNewIds);
    }

    // quiet: true asks for the counts and named Ids only, false for every change and outcome, and null leaves it to the size:
    // the full response when it stays under SummaryThresholdCharacters, else the summary.
    private static ApplyEditResponse CreateApplyEditResponse(ReconcileResult result, bool includeDocument, bool? quiet)
    {
        ReconcilePlan plan = result.Plan;
        IReadOnlyList<AppliedEntityId> created = CreateCreatedIdSummary(plan);
        // Only a matched entry is listed, and a match needs a Name, so every one is named.
        IReadOnlyList<KeptEntityId>? kept = plan.KeptIds.Count > 0 ? plan.KeptIds : null;
        JsonObject? document = includeDocument ? result.Document : null;
        if (quiet == true)
        {
            return new ApplyEditResponse(
                plan.Valid,
                plan.Operations,
                plan.ChangeCount,
                plan.ValidationStatuses,
                plan.ValidationCount,
                created.Where(item => !string.IsNullOrWhiteSpace(item.Name)).ToArray(),
                created.Count,
                kept,
                kept?.Count,
                Document: document
            );
        }

        var full = new ApplyEditResponse(
            plan.Valid,
            plan.Operations,
            plan.ChangeCount,
            plan.ValidationStatuses,
            plan.ValidationCount,
            created,
            created.Count,
            kept,
            kept?.Count,
            plan.Changes,
            plan.Validation,
            plan.ExpectedChangeSet
        );
        // A plan that is not valid is never applied, so it cannot reach here; its detail is what an agent needs, whatever its size.
        ApplyEditResponse response =
            quiet is null && plan.Valid && IsLarge(full) ? CreateSummaryResponse(plan, created) : full;
        return document is null ? response : response with { Document = document };
    }

    private static List<AppliedEntityId> CreateCreatedIdSummary(ReconcilePlan plan)
    {
        var ids = new List<AppliedEntityId>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ChangeSetEntry change in plan.Changes)
        {
            if (change.Operation == ChangeOperations.InsertChild)
            {
                AddCreatedIds(change.NewValue, change.Path, ids, seen);
            }
        }

        return ids;
    }

    private static void AddCreatedIds(JsonNode? node, string path, List<AppliedEntityId> ids, HashSet<string> seen)
    {
        if (node is JsonObject obj)
        {
            string currentPath = path;
            if (TryReadObjectString(obj, nameof(CoreObject.Id)) is { } id)
            {
                string idSelector = $"[Id={id}]";
                currentPath = path.EndsWith(idSelector, StringComparison.Ordinal) ? path : $"{path}{idSelector}";
                if (seen.Add(id))
                {
                    ids.Add(
                        new AppliedEntityId(
                            id,
                            currentPath,
                            TryReadObjectString(obj, "$type"),
                            TryReadObjectString(obj, nameof(CoreObject.Name))
                        )
                    );
                }
            }

            foreach (KeyValuePair<string, JsonNode?> pair in obj.ToArray())
            {
                // Animations and their keyframes carry Ids, but nothing addresses them by Id later —
                // they are reached through the owning property — so listing them is pure payload.
                if (pair.Key is "Animations" or nameof(IKeyFrameAnimation.KeyFrames))
                {
                    continue;
                }

                AddCreatedIds(pair.Value, $"{currentPath}/{pair.Key}", ids, seen);
            }
        }
        else if (node is JsonArray array)
        {
            for (int i = 0; i < array.Count; i++)
            {
                JsonNode? item = array[i];
                string itemPath =
                    item is JsonObject itemObject && TryReadObjectString(itemObject, nameof(CoreObject.Id)) is { } id
                        ? $"{path}[Id={id}]"
                        : $"{path}[{i}]";
                AddCreatedIds(item, itemPath, ids, seen);
            }
        }
    }

    private static string? TryReadObjectString(JsonObject obj, string name)
    {
        return
            obj.TryGetPropertyValue(name, out JsonNode? node)
            && node is not null
            && node.GetValueKind() == JsonValueKind.String
            ? node.GetValue<string>()
            : null;
    }
}
