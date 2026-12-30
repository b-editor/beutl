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
}

// Where a value that a stand-in gave was finally found: the clock of the scene it belongs to and the substitution active there.
internal readonly record struct StandInClock(MediaTime Time, ObjectSubstitution? Substitution);
