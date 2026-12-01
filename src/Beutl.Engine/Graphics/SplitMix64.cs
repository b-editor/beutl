namespace Beutl.Graphics;

// One SplitMix64 step: advance the state by the golden-ratio increment and finalize it.
internal static class SplitMix64
{
    public const ulong Increment = 0x9E3779B97F4A7C15UL;

    public static ulong Mix(ulong value)
    {
        unchecked
        {
            value += Increment;
            value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL;
            value = (value ^ (value >> 27)) * 0x94D049BB133111EBUL;
            return value ^ (value >> 31);
        }
    }
}
