using Beutl.Collections.Pooled;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed class ElementAlignmentService : IElementAlignmentService
{
    private readonly HistoryManager _historyManager;
    private readonly EditorConfig _configuration;

    public ElementAlignmentService(HistoryManager historyManager, EditorConfig configuration)
    {
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
        _configuration = configuration;
    }

    // What moves as one: the elements that are lined up, and all that goes with them.
    private sealed class Block(IEnumerable<Element> picked, IEnumerable<Element> moving)
    {
        public HashSet<Element> Picked { get; } = [.. picked];

        public HashSet<Element> Moving { get; } = [.. moving];

        public MediaTime Start => Picked.Min(element => element.Start.Value);

        public MediaTime End => Picked.Max(element => element.Range.End);

        public int Layer => Picked.Min(element => element.ZIndex.Value);

        public void Add(Block other)
        {
            Picked.UnionWith(other.Picked);
            Moving.UnionWith(other.Moving);
        }
    }

    public bool Align(
        Scene scene,
        IReadOnlyCollection<Element> elements,
        ElementAlignment alignment,
        MediaTime playhead
    )
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);
        bool isSequence = alignment == ElementAlignment.Sequence;
        Block[] blocks =
        [
            .. CreateBlocks(scene, elements, joinsRows: !isSequence)
                .OrderBy(block => block.Start)
                .ThenBy(block => block.Layer),
        ];
        if (blocks.Length == 0)
            return false;

        HashSet<Element> all = [.. blocks.SelectMany(block => block.Moving)];
        MediaTime start = blocks[0].Start;
        MediaTime end = blocks.Max(block => block.End);
        MediaTime next = start;
        var moves = new List<(Block Block, MediaTime Delta)>();
        // Where the blocks before this one end up.
        var placed = new List<(int Layer, TimeRange Range)>();
        foreach (Block block in blocks)
        {
            MediaTime target = alignment switch
            {
                ElementAlignment.End => end - (block.End - block.Start),
                ElementAlignment.Playhead => playhead,
                ElementAlignment.Sequence => next,
                _ => start,
            };
            MediaTime delta = FindRoom(scene, block.Moving, target - block.Start, all, placed, goesOn: isSequence);
            next = block.End + delta;
            placed.AddRange(block.Moving.Select(element => (element.ZIndex.Value, element.Range.AddStart(delta))));
            if (delta != MediaTime.Zero)
                moves.Add((block, delta));
        }

        if (moves.Count == 0)
            return false;

        _historyManager.ExecuteInTransaction(
            () =>
            {
                GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, moves.SelectMany(move => move.Block.Moving));
                foreach ((Block block, MediaTime delta) in moves)
                {
                    foreach (Element element in block.Moving)
                        element.Start.Value += delta;
                }

                MediaTime last = moves.SelectMany(move => move.Block.Moving).Max(element => element.Range.End);
                if (_configuration.AutoAdjustSceneDuration.Value && last > scene.Start.Value + scene.Duration.Value)
                    scene.Duration.Value = last - scene.Start.Value;
                boxes?.Apply();
            },
            CommandNames.AlignElements
        );
        return true;
    }

    private static List<Block> CreateBlocks(Scene scene, IReadOnlyCollection<Element> elements, bool joinsRows)
    {
        // What is in one of the groups goes with that group.
        GroupElement[] groups = [.. elements.Select(GroupElement.Of).OfType<GroupElement>()];
        var blocks = new List<Block>();
        foreach (Element element in elements)
        {
            if (scene.IsElementLocked(element) || Array.Exists(groups, group => group.Holds(element)))
                continue;

            var block = new Block(
                [element],
                DuplicateHelper.FindTargets(scene, [element.Id.Value]).Where(target => !scene.IsElementLocked(target))
            );
            for (int i = blocks.Count - 1; i >= 0; i--)
            {
                if (!Belongs(block, blocks[i]))
                    continue;

                block.Add(blocks[i]);
                blocks.RemoveAt(i);
            }

            blocks.Add(block);
        }

        return blocks;

        bool Belongs(Block block, Block other) =>
            block.Moving.Overlaps(other.Moving)
            || (
                joinsRows
                && block
                    .Moving.Select(element => element.ZIndex.Value)
                    .Intersect(other.Moving.Select(element => element.ZIndex.Value))
                    .Any()
            );
    }

    // The move closest to delta that puts none of the elements on one that stays, or on one that has its place already.
    // It comes back toward where they are, or goes on past what is in the way.
    private static MediaTime FindRoom(
        Scene scene,
        IReadOnlyCollection<Element> elements,
        MediaTime delta,
        IReadOnlySet<Element> moving,
        IReadOnlyCollection<(int Layer, TimeRange Range)> placed,
        bool goesOn
    )
    {
        bool later = goesOn || delta < MediaTime.Zero;
        using var found = new PooledList<Element>();
        while (delta != MediaTime.Zero || goesOn)
        {
            MediaTime? free = null;
            foreach (Element element in elements)
            {
                TimeRange range = element.Range.AddStart(delta);
                if (range.Start < MediaTime.Zero)
                    Take(-element.Start.Value);

                found.Clear();
                scene.ElementIndex.Query(range.Start, range.End, found, element.ZIndex.Value);
                IEnumerable<TimeRange> taken = found
                    .Where(other => !moving.Contains(other))
                    .Select(other => other.Range)
                    .Concat(placed.Where(other => other.Layer == element.ZIndex.Value).Select(other => other.Range));
                foreach (TimeRange other in taken)
                {
                    if (other.Intersects(range))
                        Take(later ? other.End - element.Start.Value : other.Start - element.Range.End);
                }

                // Nothing goes into a locked group.
                foreach (GroupElement group in scene.GroupElements)
                {
                    if (
                        !moving.Contains(group.Element)
                        && !group.Holds(element)
                        && scene.IsElementLocked(group.Element)
                        && group.Span.Holds(element, element.ZIndex.Value, range)
                    )
                    {
                        Take(
                            later
                                ? group.Element.Range.End - element.Start.Value
                                : group.Element.Start.Value - element.Range.End
                        );
                    }
                }
            }

            if (free is not { } next)
                return delta;
            // Back where they are now is always free.
            if (!goesOn && (later ? next >= MediaTime.Zero : next <= MediaTime.Zero))
                return MediaTime.Zero;
            delta = next;

            void Take(MediaTime candidate)
            {
                if (free is not { } current || (later ? candidate > current : candidate < current))
                    free = candidate;
            }
        }

        return delta;
    }
}
