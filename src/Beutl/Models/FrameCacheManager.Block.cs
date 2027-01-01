using System.Collections.Immutable;

using Beutl.Editor.Models;

namespace Beutl.Models;

public partial class FrameCacheManager
{
    // |□■■■■□□□■□■■■□|
    // CalculateBlocks() -> [(1, 4), (8, 1), (10, 3)]
    public ImmutableArray<CacheBlock> CalculateBlocks()
    {
        return CalculateBlocks(int.MinValue, int.MaxValue);
    }

    public ImmutableArray<CacheBlock> CalculateBlocks(int start, int end)
    {
        lock (_lock)
            return CalculateBlocksCore(start, end);
    }

    // Under _lock.
    private ImmutableArray<CacheBlock> CalculateBlocksCore(int start, int end)
    {
        var list = new List<CacheBlock>();
        int blockStart = -1;
        int expect = 0;
        int count = 0;
        bool isLocked = false;

        foreach ((int key, bool isItemLocked) in GetReadyFrames(start, end))
        {
            if (blockStart == -1)
            {
                blockStart = key;
                isLocked = isItemLocked;
                expect = key;
            }

            if (expect == key && isLocked == isItemLocked)
            {
                count++;
                expect = key + 1;
            }
            else
            {
                list.Add(new(blockStart, count, isLocked));

                blockStart = key;
                isLocked = isItemLocked;
                expect = key + 1;
                count = 1;
            }
        }

        if (blockStart != -1)
        {
            list.Add(new(blockStart, count, isLocked));
        }

        return [.. list];
    }

    // Under _lock. In order, with those that are only on the disk.
    private IEnumerable<(int Frame, bool IsLocked)> GetReadyFrames(int start, int end)
    {
        IEnumerable<KeyValuePair<int, CacheEntry>> items
            = start == int.MinValue && end == int.MaxValue
                ? _entries
                : GetRange(_entries, start, end);
        int[] stored = Frames?.GetFrames(GetShape()) ?? [];
        int next = 0;
        foreach ((int frame, CacheEntry entry) in items)
        {
            for (; next < stored.Length && stored[next] < frame; next++)
            {
                if (start <= stored[next]) yield return (stored[next], false);
            }

            if (next < stored.Length && stored[next] == frame) next++;
            yield return (frame, entry.IsLocked);
        }

        for (; next < stored.Length; next++)
        {
            if (start <= stored[next] && stored[next] < end) yield return (stored[next], false);
        }
    }

    public void UpdateBlocks()
    {
        ImmutableArray<CacheBlock> blocks;
        long version;
        lock (_lock)
        {
            blocks = CalculateBlocksCore(int.MinValue, int.MaxValue);
            version = ++_blocksVersion;
        }

        PublishBlocks(blocks, version);
    }

    public record CacheBlock(int Start, int Length, bool IsLocked);
}
