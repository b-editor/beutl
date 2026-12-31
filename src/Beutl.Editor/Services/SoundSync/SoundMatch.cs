namespace Beutl.Editor.Services.SoundSync;

// Where two recordings have the same sound. Shift is the time in the first one at which the second one starts, in seconds, as it is at the
// time At of the first one: the clocks of two recorders never run quite alike. Drift is by how much the shift changes in a second, or null
// where the recordings have too little in common to tell.
internal sealed record SoundMatch(double Shift, double At, double? Drift)
{
    public static SoundMatch SameFile { get; } = new(0, 0, 0);

    public double ShiftAt(double time) => Shift + ((Drift ?? 0) * (time - At));

    // The same, seen from the second one.
    public SoundMatch Invert() => new(-Shift, At - Shift, -Drift);
}
