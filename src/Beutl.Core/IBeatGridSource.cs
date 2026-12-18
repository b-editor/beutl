namespace Beutl;

// A scene's beat grid as expressions read it with Beat(n): the time on the timeline of beat n, n counted from the grid's
// offset in beats of 60 / BPM seconds.
internal interface IBeatGridSource
{
    bool TryGetBeatTime(double beat, out MediaTime time);
}
