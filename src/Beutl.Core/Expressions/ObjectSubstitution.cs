namespace Beutl;

// While a placement draws a scene, some objects stand in for others: a reference to a property of one of these reads
// the same property of its stand-in instead, outside the scene and at the time there.
internal sealed class ObjectSubstitution(
    IReadOnlyDictionary<Guid, CoreObject> standIns, MediaTime timeOffset, ObjectSubstitution? outer)
{
    internal bool TryGetStandIn(Guid id, out CoreObject standIn)
        => standIns.TryGetValue(id, out standIn!);

    internal MediaTime TimeOffset => timeOffset;

    internal ObjectSubstitution? Outer => outer;
}
