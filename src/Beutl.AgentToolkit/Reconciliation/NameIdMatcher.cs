using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Reconciliation;

// An entry of a full desired document that omitted its Id and kept that of the sibling it stands for: the sibling of the same
// type with the same Name. Type is null in a list whose entries are written without one, such as Markers and Inputs.
public sealed record KeptEntityId(Guid Id, string? Type, string Name);

// What matching the entries of a document to those of the scene decided: the entries that kept an Id, and a warning for each
// name that the document and the scene hold a different number of times.
internal sealed record NameIdMatches(IReadOnlyList<KeptEntityId> Kept, IReadOnlyList<ValidationOutcome> Warnings)
{
    public static NameIdMatches None { get; } = new([], []);
}

// A script that builds a whole scene writes its elements and objects without Ids, so each rebuild would give all of them new
// ones, and break whatever holds the old ones: a marker on an object, a link to a property, an Id the agent kept from the last
// answer. An entry that omits Id stands for the sibling of the scene with its type and Name, so it takes that sibling's Id.
//
// Siblings are the entries of one list, and the entries of a list inside an entry are matched against the lists of the sibling
// that entry took, or of the entry it names by Id. Siblings with the same type and Name match in order. An entry that has no
// Name, has a Name no sibling has, or carries an Id is left to the reconciler as before. Position never decides a match.
internal sealed class NameIdMatcher
{
    private static readonly string s_timelineLayerType = IdentityHelper.WriteDiscriminator(typeof(TimelineLayer));

    // The Ids the document names itself, and those it takes as the walk goes: no sibling is matched twice.
    private readonly HashSet<Guid> _named;
    private readonly List<KeptEntityId> _kept = [];
    private readonly List<ValidationOutcome> _warnings = [];

    private NameIdMatcher(HashSet<Guid> named)
    {
        _named = named;
    }

    // Writes the Id of each matched entry into desired.
    public static NameIdMatches Match(JsonObject current, JsonObject desired)
    {
        var matcher = new NameIdMatcher(CollectionReconciler.CollectIds(desired));
        matcher.MatchMembers(current, desired, "$");
        return matcher._kept.Count == 0 && matcher._warnings.Count == 0
            ? NameIdMatches.None
            : new NameIdMatches(matcher._kept, matcher._warnings);
    }

    // The lists of an object, and those of the objects it holds in its members, where the document and the scene mean the same
    // object.
    private void MatchMembers(JsonObject current, JsonObject desired, string path)
    {
        foreach ((string name, JsonNode? member) in desired.ToArray())
        {
            // Animations and keyframes carry Ids, but they are reached through the property that owns them, never by Id.
            if (name is "Animations" or "Expressions" || !current.TryGetPropertyValue(name, out JsonNode? held))
            {
                continue;
            }

            switch (member, held)
            {
                case (JsonArray desiredList, JsonArray currentList):
                    MatchList(currentList, desiredList, $"{path}/{name}");
                    break;
                case (JsonObject desiredObject, JsonObject currentObject)
                    when IsSameObject(currentObject, desiredObject):
                    KeepHeldId(currentObject, desiredObject);
                    MatchMembers(currentObject, desiredObject, $"{path}/{name}");
                    break;
            }
        }
    }

    // An object the document holds in a member is the one the scene holds there when it says so by Id, or leaves the Id out and
    // has the same type.
    private static bool IsSameObject(JsonObject current, JsonObject desired)
    {
        if (desired.ContainsKey(nameof(CoreObject.Id)))
        {
            return CollectionReconciler.TryGetId(desired, out Guid id)
                && CollectionReconciler.TryGetId(current, out Guid currentId)
                && id == currentId;
        }

        return ReadType(current) == ReadType(desired);
    }

    // An object held in a member that leaves its Id out takes the Id of the one the scene holds there, unless the document
    // names that Id elsewhere, so it is updated in place with the entries that keep their Ids in it, as a kept entry is.
    // Without it a new object would replace it, and those entries would start from the defaults.
    private void KeepHeldId(JsonObject current, JsonObject desired)
    {
        if (
            !desired.ContainsKey(nameof(CoreObject.Id))
            && CollectionReconciler.TryGetId(current, out Guid id)
            && _named.Add(id)
        )
        {
            desired[nameof(CoreObject.Id)] = id.ToString();
        }
    }

    private void MatchList(JsonArray current, JsonArray desired, string path)
    {
        // A list of plain values, such as the Ids of a group, has no entries to match.
        if (!CollectionReconciler.IsIdentityArray(current))
        {
            return;
        }

        string? defaultType = DefaultTypeFor(path);
        var currentById = new Dictionary<Guid, JsonObject>();
        // The siblings that no Id of the document names, by type and Name, in the order of the scene.
        var candidates = new Dictionary<EntryKey, List<(Guid Id, JsonObject Item)>>();
        foreach (JsonObject item in current.OfType<JsonObject>())
        {
            if (!CollectionReconciler.TryGetId(item, out Guid id) || !currentById.TryAdd(id, item))
            {
                continue;
            }

            if (!_named.Contains(id) && ReadName(item) is { } name)
            {
                EntryKey key = new(ReadType(item) ?? defaultType, name);
                if (!candidates.TryGetValue(key, out List<(Guid Id, JsonObject Item)>? siblings))
                {
                    candidates[key] = siblings = [];
                }

                siblings.Add((id, item));
            }
        }

        var taken = new Dictionary<EntryKey, int>();
        var wanted = new Dictionary<EntryKey, int>();
        var wantedInOrder = new List<EntryKey>();
        foreach (JsonObject entry in desired.OfType<JsonObject>())
        {
            if (entry.ContainsKey(nameof(CoreObject.Id)))
            {
                // An entry with an Id is the sibling it names, whatever its name; the entries inside it are matched against that one.
                if (
                    CollectionReconciler.TryGetId(entry, out Guid named)
                    && currentById.TryGetValue(named, out JsonObject? sibling)
                )
                {
                    MatchMembers(sibling, entry, $"{path}[Id={named}]");
                }

                continue;
            }

            if (ReadName(entry) is not { } name)
            {
                continue;
            }

            var entryKey = new EntryKey(ReadType(entry) ?? defaultType, name);
            if (wanted.TryAdd(entryKey, 1))
            {
                wantedInOrder.Add(entryKey);
            }
            else
            {
                wanted[entryKey]++;
            }

            if (!candidates.TryGetValue(entryKey, out List<(Guid Id, JsonObject Item)>? matching))
            {
                continue;
            }

            int used = taken.GetValueOrDefault(entryKey);
            if (used == matching.Count)
            {
                continue;
            }

            taken[entryKey] = used + 1;
            (Guid id, JsonObject match) = matching[used];
            entry[nameof(CoreObject.Id)] = id.ToString();
            _named.Add(id);
            _kept.Add(new KeptEntityId(id, entryKey.Type, entryKey.Name));
            MatchMembers(match, entry, $"{path}[Id={id}]");
        }

        // The same name held a different number of times: which entries the document means is a guess, so it is said.
        foreach (EntryKey key in wantedInOrder)
        {
            if (
                candidates.TryGetValue(key, out List<(Guid Id, JsonObject Item)>? siblings)
                && siblings.Count != wanted[key]
            )
            {
                _warnings.Add(CreateWarning(path, key, wanted[key], siblings.Count));
            }
        }
    }

    // Scene.Layers holds TimelineLayer, so an entry that omits $type stands for TimelineLayer even though read_document writes $type.
    private static string? DefaultTypeFor(string path) =>
        string.Equals(path, "$/Layers", StringComparison.Ordinal) ? s_timelineLayerType : null;

    private static ValidationOutcome CreateWarning(string path, EntryKey key, int inDocument, int inScene)
    {
        string subject = key.Type is null ? $"'{key.Name}'" : $"'{key.Name}' of type '{key.Type}'";
        int rest = Math.Abs(inScene - inDocument);
        string verb = rest == 1 ? "is" : "are";
        string result =
            inDocument < inScene
                ? $"they kept the Ids of the first {inDocument} in the scene, and the other {rest} in the scene {verb} removed"
                : $"the first {inScene} kept their Ids, and the other {rest} {verb} inserted as new";
        return ValidationOutcome.Warning(
            key.Name,
            $"The document has {Entries(inDocument)} named {subject} at '{path}' and the scene has {inScene}, so they were matched in order: {result}.",
            options: null,
            "Give the entries distinct Names, or carry the Id of each one so that none is matched by its place. read_document shows the Ids."
        );

        static string Entries(int count) => count == 1 ? "1 entry" : $"{count} entries";
    }

    private static string? ReadName(JsonObject obj)
    {
        return
            obj.TryGetPropertyValue(nameof(CoreObject.Name), out JsonNode? node)
            && node is JsonValue value
            && value.TryGetValue(out string? name)
            && name.Length > 0
            ? name
            : null;
    }

    private static string? ReadType(JsonObject obj)
    {
        return
            obj.TryGetPropertyValue("$type", out JsonNode? node)
            && node is JsonValue value
            && value.TryGetValue(out string? type)
            ? type
            : null;
    }

    private readonly record struct EntryKey(string? Type, string Name);
}
