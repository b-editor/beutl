using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;

namespace Beutl.AgentToolkit.Tools;

// apply_edit lists every change, validation outcome and created Id of an edit. That is the right answer for a rename
// and tens of thousands of characters for a rebuilt scene, which a client saves to a file and the agent reads back. An
// edit whose full response runs past the threshold gets a summary an agent can continue from instead. The edit is applied
// in full either way, and quiet says which answer is wanted.
public sealed partial class EditTools
{
    // Measured with elements as an agent writes them (a card of three objects, about 1,000 characters), the full response
    // takes about 730 characters for a rename, 8,700 for one inserted element, 25,600 for three and 762,000 for ninety,
    // and 44,300 for a Start changed on each of ninety elements. A rename and one insert keep it; a second element does not.
    internal const int SummaryThresholdCharacters = 16_000;

    // Descriptions are constants, so they state the limits as text. A test holds them to the numbers around them.
    internal const string SummaryThresholdText = "16,000";
    internal const string SummaryChangeLimitText = "5";

    private const int SummaryChangeLimit = 5;
    private const int SummaryCreatedIdLimit = 100;
    private const int SummaryKeptIdLimit = 100;
    private const int SummaryWarningLimit = 10;
    private const int SummaryValueLength = 80;

    // An agent that reads "pass quiet:false" may send the same edit again to see more; a patch without Ids would insert
    // its elements twice, so the hint says the edit is done and that quiet:false is for a later one.
    private const string SummaryHint =
        "Summary of a large edit. It is applied in full, so do not send it again. createdIds lists the entities the edit "
        + "inserted itself, and createdIdCount also counts what is nested in them; search_elements or read_document with "
        + "rootId reads those. changes, validation and appliedChangeSet are left out: pass quiet:false with a later edit "
        + "to get them.";

    private static bool IsLarge(ApplyEditResponse full) =>
        JsonSerializer.Serialize(full, ToolResultExtensions.ToolSerializerOptions).Length > SummaryThresholdCharacters;

    private static ApplyEditResponse CreateSummaryResponse(ReconcilePlan plan, IReadOnlyList<AppliedEntityId> created)
    {
        // What the edit inserted itself, such as its Elements. What is nested in them is counted in createdIdCount and
        // reached through them, so the list is as long as the edit has inserts, not as the scene it brought.
        var insertedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ChangeSetEntry change in plan.Changes)
        {
            if (change.Operation == ChangeOperations.InsertChild && change.TargetId is { } id)
            {
                insertedIds.Add(id);
            }
        }

        AppliedEntityId[] inserted = created.Where(item => insertedIds.Contains(item.Id)).ToArray();
        (List<ValidationOutcome> warnings, int distinctWarnings) = CreateSummaryWarnings(plan.Validation);
        string hint = SummaryHint;
        if (inserted.Length > SummaryCreatedIdLimit)
        {
            hint +=
                $" createdIds holds the first {SummaryCreatedIdLimit} of the {inserted.Length} entities the edit inserted itself.";
        }

        // The entries of a full desired document that kept the Ids of their siblings; keptIdCount counts them all.
        KeptEntityId[] kept = [.. plan.KeptIds];
        if (kept.Length > 0)
        {
            hint += " keptIds lists the entries that omitted Id and kept that of the sibling with their type and Name.";
        }

        if (kept.Length > SummaryKeptIdLimit)
        {
            hint += $" keptIds holds the first {SummaryKeptIdLimit} of the {kept.Length} entries that kept their Ids.";
            kept = kept[..SummaryKeptIdLimit];
        }

        if (distinctWarnings > warnings.Count)
        {
            hint += $" warnings holds the first {warnings.Count} of the {distinctWarnings} distinct warnings.";
        }

        return new ApplyEditResponse(
            plan.Valid,
            plan.Operations,
            plan.ChangeCount,
            plan.ValidationStatuses,
            plan.ValidationCount,
            inserted.Length > SummaryCreatedIdLimit ? inserted[..SummaryCreatedIdLimit] : inserted,
            created.Count,
            plan.KeptIds.Count == 0 ? null : kept,
            plan.KeptIds.Count == 0 ? null : plan.KeptIds.Count,
            Warnings: warnings,
            FirstChanges: plan.Changes.Take(SummaryChangeLimit).Select(CompactChange).ToArray(),
            Hint: hint
        );
    }

    // Every outcome that is not Ok, once for each distinct one and up to the limit, with how many distinct ones there are:
    // the same warning is raised for every object that has the problem, such as a font that is not installed on each text.
    // validationStatuses still counts all of them.
    private static (List<ValidationOutcome> Warnings, int Distinct) CreateSummaryWarnings(
        IReadOnlyList<ValidationOutcome> validation
    )
    {
        var warnings = new List<ValidationOutcome>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (ValidationOutcome outcome in validation)
        {
            if (outcome.Status is not (ValidationStatus.Warning or ValidationStatus.Coerced))
            {
                continue;
            }

            ValidationOutcome shortened = outcome with
            {
                OriginalValue = ShortValue(outcome.OriginalValue),
                CoercedValue = ShortValue(outcome.CoercedValue),
            };
            if (
                seen.Add(JsonSerializer.Serialize(shortened, ToolResultExtensions.ToolSerializerOptions))
                && warnings.Count < SummaryWarningLimit
            )
            {
                warnings.Add(shortened);
            }
        }

        return (warnings, seen.Count);
    }

    private static FirstChange CompactChange(ChangeSetEntry change) =>
        new(
            change.Operation,
            change.Path,
            change.TargetId,
            change.Index,
            ShortValue(change.OldValue),
            ShortValue(change.NewValue)
        );

    // A scalar short enough to read at a glance. An inserted or removed subtree is the bulk of a change and stays out.
    private static JsonNode? ShortValue(JsonNode? value) =>
        value is JsonValue && value.ToJsonString().Length <= SummaryValueLength ? value.DeepClone() : null;
}
