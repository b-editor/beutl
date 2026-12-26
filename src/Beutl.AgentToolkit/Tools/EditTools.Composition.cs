using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed partial class EditTools
{
    private const string CustomPatchAdvice =
        "For original creative briefs, author a custom patch and pass it to apply_edit.";

    [McpServerTool(Name = "plan_composition")]
    [Description(
        "Dry-runs an explicitly named reusable composition template without returning a huge patch. Use only when the user asked for a template/starter or a named composition style."
    )]
    public ToolResult<PlanCompositionResponse> PlanComposition(
        string? name = null,
        // Unused because a name is required; kept so calls that pass it stay valid.
        string? tag = null,
        JsonObject? inputProps = null,
        string? seed = null,
        bool includeDetailedPlan = false
    )
    {
        return Execute(() =>
        {
            CompositionTemplateCatalog.RequireCompositionName(name, CustomPatchAdvice);
            IEditingSession session = sessions.RequireSession();
            CompositionRender composition = _compositionCatalog.Render(
                name,
                inputProps,
                sessions.ResolveCompositionSeed(seed)
            );
            // Resolve the patch and plan inside the session dispatch so a LiveEditor plan does not
            // read the UI-owned scene on the MCP request thread.
            ResolvedEdit resolved = null!;
            ReconcilePlan plan = ReconcilerFor(session)
                .PlanFromCurrent(session, current =>
                {
                    JsonObject patch = CompositionTemplateCatalog.OffsetPatchElementStarts(
                        composition.Patch,
                        ReadSceneStart(current)
                    );
                    resolved = ResolvePatchEdit(current, patch, SchemaVersion.Current);
                    return (resolved.Document, resolved.KnownNewIds);
                });
            CompositionPlanState state = sessions.StoreCompositionPlan(
                sessions.GetSessionKey(session),
                composition.Name,
                composition.Seed,
                composition.InputProps,
                resolved.Document,
                plan.ExpectedChangeSet,
                resolved.KnownNewIds
            );

            return new PlanCompositionResponse(
                SchemaVersion.Current,
                state.Id,
                CreateCompositionRunSummary(composition),
                CreateCompositionPlanPreview(plan),
                includeDetailedPlan ? plan : null
            );
        });
    }

    [McpServerTool(Name = "apply_composition")]
    [Description(
        "Applies an explicitly named reusable composition template through the declarative editor loop. Prefer planId from plan_composition for compact plan/apply parity; expectedChangeSet remains supported. Its result is what apply_edit answers for the same change, next to the composition that ran. A response that would run past "
            + SummaryThresholdText
            + " characters is a summary instead, and the composition is applied in full all the same: valid, operations, counts, createdIds limited to the entities the composition inserted itself (reach the objects inside them with search_elements, or read_document with rootId), warnings, firstChanges (the first "
            + SummaryChangeLimitText
            + " changes, with a value only where it is a short scalar) and a hint, without changes, validation and appliedChangeSet; pass quiet:false to get those in full. Set includeDocument=true only when you need the full updated document."
    )]
    public ToolResult<ApplyCompositionResponse> ApplyComposition(
        string? name = null,
        // Unused because a name is required; kept so calls that pass it stay valid.
        string? tag = null,
        JsonObject? inputProps = null,
        string? seed = null,
        string? planId = null,
        JsonNode? expectedChangeSet = null,
        [Description(
            "Return the full updated document. Defaults to false to keep apply_composition responses compact; prefer createdIds or read_document_summary for follow-up edits."
        )]
            bool includeDocument = false,
        [Description(
            "When true, return only validity, operation/validation counts, and the named entries of createdIds. Set false when you need detailed changes, validation, or appliedChangeSet even from a large composition. Omit it to get them from a composition whose response stays under "
                + SummaryThresholdText
                + " characters and a summary from a larger one. createdIdCount always reports how many entities were created, so a trimmed list never hides the total."
        )]
            bool? quiet = null,
        CancellationToken cancellationToken = default
    )
    {
        return Execute(() =>
        {
            IEditingSession session = sessions.RequireSession();
            if (!string.IsNullOrWhiteSpace(planId))
            {
                // Validate the plan against the captured session's key, not the current one:
                // ApplyValidated mutates this captured session, so a swap between RequireSession and
                // the lookup must not let a plan for the swapped-in project apply to this scene.
                CompositionPlanState state = sessions.GetCompositionPlan(
                    planId.Trim(),
                    sessions.GetSessionKey(session)
                );
                ReconcileResult storedResult = ReconcilerFor(session)
                    .ApplyValidated(
                        session,
                        _ => ((JsonObject)state.DesiredDocument.DeepClone(), state.KnownNewIds.ToHashSet()),
                        plan =>
                            ChangeSetMatches(plan, state.ExpectedChangeSet)
                                ? null
                                : new ToolError(
                                    ErrorCode.ValidationRejected,
                                    "The live composition change set differs from the stored planId.",
                                    planId,
                                    "Run plan_composition again and pass the new planId."
                                ),
                        cancellationToken
                    );
                sessions.RemoveCompositionPlan(state.Id);
                return new ApplyCompositionResponse(
                    SchemaVersion.Current,
                    CreateCompositionRunSummary(
                        _compositionCatalog.Render(
                            state.CompositionName,
                            inputProps: state.InputProps,
                            seed: state.Seed
                        )
                    ),
                    state.Id,
                    CreateApplyEditResponse(storedResult, includeDocument, quiet)
                );
            }

            CompositionTemplateCatalog.RequireCompositionName(name, CustomPatchAdvice);
            CompositionRender composition = _compositionCatalog.Render(
                name,
                inputProps,
                sessions.ResolveCompositionSeed(seed)
            );
            JsonArray? normalizedExpectedChangeSet = NormalizeExpectedChangeSet(expectedChangeSet);
            ReconcileResult result = ReconcilerFor(session)
                .ApplyValidated(
                    session,
                    current =>
                    {
                        JsonObject patch = CompositionTemplateCatalog.OffsetPatchElementStarts(
                            composition.Patch,
                            ReadSceneStart(current)
                        );
                        ResolvedEdit resolved = ResolvePatchEdit(current, patch, SchemaVersion.Current);
                        return (resolved.Document, resolved.KnownNewIds);
                    },
                    plan =>
                        normalizedExpectedChangeSet is null || ChangeSetMatches(plan, normalizedExpectedChangeSet)
                            ? null
                            : new ToolError(
                                ErrorCode.ValidationRejected,
                                "The live composition change set differs from expectedChangeSet.",
                                null,
                                "Run plan_composition again and submit the updated expectedChangeSet."
                            ),
                    cancellationToken
                );
            return new ApplyCompositionResponse(
                SchemaVersion.Current,
                CreateCompositionRunSummary(composition),
                null,
                CreateApplyEditResponse(result, includeDocument, quiet)
            );
        });
    }

    private static CompositionRunSummary CreateCompositionRunSummary(CompositionRender composition)
    {
        return new CompositionRunSummary(
            composition.Name,
            composition.Seed,
            (JsonObject)composition.InputProps.DeepClone(),
            (JsonObject)composition.ResolvedProps.DeepClone(),
            composition.Metadata,
            composition.Sequences.ToArray(),
            composition.Transitions.ToArray()
        );
    }

    private static CompositionPlanPreview CreateCompositionPlanPreview(ReconcilePlan plan)
    {
        return new CompositionPlanPreview(
            plan.Valid,
            plan.Changes.Count,
            plan.Changes.GroupBy(change => change.Operation, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal),
            "Pass planId to apply_composition for compact plan/apply parity. Set includeDetailedPlan=true only if you explicitly need expectedChangeSet."
        );
    }

    private static TimeSpan ReadSceneStart(JsonObject current)
    {
        return
            current["Start"] is JsonValue value
            && value.TryGetValue(out string? text)
            && TimeSpan.TryParseExact(text, "c", CultureInfo.InvariantCulture, out TimeSpan start)
            ? start
            : TimeSpan.Zero;
    }

    private static bool ChangeSetMatches(ReconcilePlan plan, JsonArray expectedChangeSet)
    {
        if (plan.Changes.Count != expectedChangeSet.Count)
        {
            return false;
        }

        for (int i = 0; i < plan.Changes.Count; i++)
        {
            if (expectedChangeSet[i] is not JsonObject expected || !EntryMatches(plan.Changes[i], expected))
            {
                return false;
            }
        }

        return true;
    }

    private static JsonArray? NormalizeExpectedChangeSet(JsonNode? expectedChangeSet)
    {
        if (expectedChangeSet is null)
        {
            return null;
        }

        if (expectedChangeSet is JsonArray array)
        {
            if (array.Count == 1 && TryReadString(array[0], out string? singleText))
            {
                return ParseExpectedChangeSet(singleText);
            }

            var normalized = new JsonArray();
            foreach (JsonNode? item in array)
            {
                if (item is JsonObject obj)
                {
                    normalized.Add(obj.DeepClone());
                }
                else if (TryReadString(item, out string? text))
                {
                    JsonNode? parsed = JsonNode.Parse(text);
                    if (parsed is not JsonObject parsedObject)
                    {
                        throw InvalidExpectedChangeSet();
                    }

                    normalized.Add(parsedObject);
                }
                else
                {
                    throw InvalidExpectedChangeSet();
                }
            }

            return normalized;
        }

        if (TryReadString(expectedChangeSet, out string? serialized))
        {
            return ParseExpectedChangeSet(serialized);
        }

        throw InvalidExpectedChangeSet();
    }

    private static JsonArray ParseExpectedChangeSet(string serialized)
    {
        try
        {
            return JsonNode.Parse(serialized) switch
            {
                JsonArray parsedArray => parsedArray,
                JsonObject parsedObject => new JsonArray(parsedObject),
                _ => throw InvalidExpectedChangeSet(),
            };
        }
        catch (JsonException)
        {
            throw InvalidExpectedChangeSet();
        }
    }

    private static bool TryReadString(JsonNode? node, [NotNullWhen(true)] out string? text)
    {
        text = null;
        if (node is null || node.GetValueKind() != JsonValueKind.String)
        {
            return false;
        }

        text = node.GetValue<string>();
        return true;
    }

    private static ReconcileException InvalidExpectedChangeSet()
    {
        return new ReconcileException(
            new ToolError(
                ErrorCode.ValidationRejected,
                "expectedChangeSet must be the JSON array returned by plan_composition, not a shorthand summary.",
                null,
                "Pass plan_composition.expectedChangeSet verbatim. If a client exposes it as strings, pass either the whole JSON array string or one JSON object string per change entry; do not replace it with text like '2 changes'."
            )
        );
    }

    private static bool EntryMatches(ChangeSetEntry actual, JsonObject expected)
    {
        return string.Equals(
                actual.Operation,
                ReadString(expected, nameof(ChangeSetEntry.Operation)),
                StringComparison.Ordinal
            )
            && string.Equals(actual.Path, ReadString(expected, nameof(ChangeSetEntry.Path)), StringComparison.Ordinal)
            && string.Equals(
                actual.TargetId,
                ReadNullableString(expected, nameof(ChangeSetEntry.TargetId)),
                StringComparison.Ordinal
            )
            && actual.Index == ReadNullableInt(expected, nameof(ChangeSetEntry.Index))
            && JsonNode.DeepEquals(actual.OldValue, ReadNode(expected, nameof(ChangeSetEntry.OldValue)))
            && JsonNode.DeepEquals(actual.NewValue, ReadNode(expected, nameof(ChangeSetEntry.NewValue)));
    }

    private static JsonNode? ReadNode(JsonObject obj, string name)
    {
        return obj[name] ?? obj[JsonNamingPolicy.CamelCase.ConvertName(name)];
    }

    private static string? ReadString(JsonObject obj, string name)
    {
        return ReadNode(obj, name)?.GetValue<string>();
    }

    private static string? ReadNullableString(JsonObject obj, string name)
    {
        JsonNode? node = ReadNode(obj, name);
        return node?.GetValueKind() == JsonValueKind.Null ? null : node?.GetValue<string>();
    }

    private static int? ReadNullableInt(JsonObject obj, string name)
    {
        JsonNode? node = ReadNode(obj, name);
        return node?.GetValueKind() == JsonValueKind.Null ? null : node?.GetValue<int>();
    }
}
