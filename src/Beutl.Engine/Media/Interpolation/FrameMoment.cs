namespace Beutl.Media.Interpolation;

// A time of a video as the frame before it, and how far it is on the way to the next one, in 64ths. Finer steps would not be seen, and
// these are found again when an element is moved or split by less than one.
internal readonly record struct FrameMoment(int Frame, int Phase)
{
    public const int Phases = 64;

    // The last frame that has a key.
    public const int MaxFrame = int.MaxValue / Phases - 1;

    // From 0, the frame itself, up to and without 1, the next one.
    public float Time => (float)Phase / Phases;

    // Names the moment among those of its video, in their order.
    public int Key => (Frame * Phases) + Phase;

    public static FrameMoment FromKey(int key) => new(key / Phases, key % Phases);
}
