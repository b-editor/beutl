namespace Beutl.Audio.VoiceIsolation;

// The extremes of a file's sound after its voices were isolated, in blocks of a few milliseconds from the start of the file. The model
// takes seconds for a minute of sound, so a waveform that is zoomed, scrolled, cut or moved goes on with what is known.
internal sealed class IsolatedVoicePeaks
{
    public const int BlocksPerSecond = 400;
    private const int PageSize = 1024;
    private const int MaxFiles = 32;
    private static readonly Lock s_lock = new();
    private static readonly LinkedList<(string Key, IsolatedVoicePeaks Peaks)> s_files = [];
    // A block that is not known is not a number.
    private readonly Dictionary<long, (float Min, float Max)[]> _pages = [];
    private readonly Lock _lock = new();

    // The rate of the file, or 0 before anyone has told it.
    public int SampleRate { get; set; }

    // key says everything that the sound depends on. Those that were used last are kept.
    public static IsolatedVoicePeaks Get(string key)
    {
        lock (s_lock)
        {
            LinkedListNode<(string Key, IsolatedVoicePeaks Peaks)>? node = s_files.First;
            while (node is not null && node.Value.Key != key)
                node = node.Next;
            if (node is null)
                node = new((key, new IsolatedVoicePeaks()));
            else
                s_files.Remove(node);
            s_files.AddFirst(node);
            if (s_files.Count > MaxFiles)
                s_files.RemoveLast();
            return node.Value.Peaks;
        }
    }

    public void Set(long block, float min, float max)
    {
        lock (_lock)
        {
            long page = Math.DivRem(block, PageSize, out long index);
            if (!_pages.TryGetValue(page, out (float Min, float Max)[]? blocks))
            {
                _pages[page] = blocks = new (float Min, float Max)[PageSize];
                Array.Fill(blocks, (float.NaN, float.NaN));
            }

            blocks[index] = (min, max);
        }
    }

    // The extremes of the blocks from first to last, or null when one of them is not known, which missing then is.
    public (float Min, float Max)? Measure(long first, long last, out long missing)
    {
        float min = float.MaxValue;
        float max = float.MinValue;
        lock (_lock)
        {
            for (long block = first; block <= last; block++)
            {
                long page = Math.DivRem(block, PageSize, out long index);
                if (!_pages.TryGetValue(page, out (float Min, float Max)[]? blocks) || float.IsNaN(blocks[index].Min))
                {
                    missing = block;
                    return null;
                }

                min = Math.Min(min, blocks[index].Min);
                max = Math.Max(max, blocks[index].Max);
            }
        }

        missing = -1;
        return (min, max);
    }
}
