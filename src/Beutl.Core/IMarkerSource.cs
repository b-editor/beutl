namespace Beutl;

// A scene's markers as expressions read them with Marker(name): the time on the timeline of the marker that has the name.
internal interface IMarkerSource
{
    bool TryGetMarkerTime(string name, out MediaTime time);
}
