namespace Beutl.Matting;

// What a tracked frame leaves behind. It is rounded as it is kept in the file, also while the track goes on in memory, so that a track
// that is taken up from the file goes on as one that never stopped.
internal sealed class TrackEntry
{
    // The logits are kept in quarters, between about -32 and 32. Beyond that the mask is as sure as it gets.
    private const float Step = 4;

    public TrackEntry(float presence, Half[] pointer, sbyte[] mask)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(pointer.Length, ITrackerModel.PointerLength);
        ArgumentOutOfRangeException.ThrowIfNotEqual(mask.Length, ITrackerModel.MaskLength);
        Presence = presence;
        Pointer = pointer;
        Mask = mask;
    }

    public float Presence { get; }

    public bool IsThere => Presence > 0;

    public Half[] Pointer { get; }

    public sbyte[] Mask { get; }

    public float[] Logits
    {
        get
        {
            var logits = new float[Mask.Length];
            for (int i = 0; i < logits.Length; i++)
                logits[i] = Mask[i] / Step;
            return logits;
        }
    }

    public float[] PointerValues => [.. Pointer.Select(static value => (float)value)];

    public static TrackEntry Of(TrackedMask mask)
    {
        var values = new sbyte[ITrackerModel.MaskLength];
        for (int i = 0; i < values.Length; i++)
            values[i] = (sbyte)Math.Clamp(MathF.Round(mask.Logits[i] * Step), -sbyte.MaxValue, sbyte.MaxValue);
        return new TrackEntry(mask.Presence, [.. mask.Pointer.Select(static value => (Half)value)], values);
    }
}
