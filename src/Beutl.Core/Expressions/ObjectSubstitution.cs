namespace Beutl;

// While a placement draws a scene, properties of other objects stand in for those of some of its objects: a reference to
// one of these reads its stand-in instead, outside the scene and at the time there.
internal sealed class ObjectSubstitution(
    IReadOnlyDictionary<Guid, IReadOnlyList<IProperty>> standIns, MediaTime timeOffset, ObjectSubstitution? outer)
{
    // The property that stands in for the one of the object that a path names, whose case does not count.
    internal IProperty? FindStandIn(Guid objectId, string propertyName)
        => standIns.TryGetValue(objectId, out IReadOnlyList<IProperty>? properties)
            ? properties.FirstOrDefault(property => string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            : null;

    internal MediaTime TimeOffset => timeOffset;

    internal ObjectSubstitution? Outer => outer;

    private IReadOnlyDictionary<Guid, IReadOnlyList<IProperty>> StandIns => standIns;

    // Whether two substitutions stand in for the same properties at the same times, even as separate instances.
    internal static bool AreEquivalent(ObjectSubstitution? left, ObjectSubstitution? right)
        => left is null ? right is null : right is not null && left.IsEquivalentTo(right);

    private bool IsEquivalentTo(ObjectSubstitution other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (TimeOffset != other.TimeOffset || StandIns.Count != other.StandIns.Count)
            return false;

        foreach (KeyValuePair<Guid, IReadOnlyList<IProperty>> entry in StandIns)
        {
            if (!other.StandIns.TryGetValue(entry.Key, out IReadOnlyList<IProperty>? otherProperties)
                || otherProperties is null
                || !PropertiesMatch(entry.Value, otherProperties))
                return false;
        }

        return AreEquivalent(Outer, other.Outer);
    }

    private static bool PropertiesMatch(IReadOnlyList<IProperty> left, IReadOnlyList<IProperty> right)
    {
        if (left.Count != right.Count)
            return false;
        for (int i = 0; i < left.Count; i++)
        {
            if (!ReferenceEquals(left[i], right[i]))
                return false;
        }
        return true;
    }
}

// Where a value that a stand-in gave was finally found: the clock of the scene it belongs to and the substitution active there.
internal readonly record struct StandInClock(MediaTime Time, ObjectSubstitution? Substitution);
