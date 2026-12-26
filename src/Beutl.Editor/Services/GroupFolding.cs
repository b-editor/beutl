using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>An element as a stripe in the bar of the folded group that holds it.</summary>
/// <param name="Start">Where it starts, from 0 at the start of the group to 1 at its end.</param>
/// <param name="End">Where it ends, on the same scale.</param>
/// <param name="Slot">Its line among the stripes, from the top. Elements on one row share it.</param>
internal readonly record struct FoldedStripe(Element Element, double Start, double End, int Slot);

/// <summary>What the bar of a folded group shows.</summary>
/// <param name="Lines">How many lines the parts beside the bar need, and one at least.</param>
internal sealed record FoldedGroup(IReadOnlyList<FoldedStripe> Stripes, int Lines)
{
    public bool Equals(FoldedGroup? other) =>
        other is not null && Lines == other.Lines && Stripes.SequenceEqual(other.Stripes);

    public override int GetHashCode() => HashCode.Combine(Lines, Stripes.Count);
}

/// <summary>An element in a folded group that has time beside the group, where it still shows.</summary>
/// <param name="Group">The folded group.</param>
/// <param name="Line">Its line beside the bar, from the top.</param>
/// <param name="Parts">The parts of its time beside the group, from 0 at its start to 1 at its end.</param>
internal sealed record FoldedTail(Element Group, int Line, (double Start, double End)[] Parts)
{
    public bool Equals(FoldedTail? other) =>
        other is not null && Group == other.Group && Line == other.Line && Parts.AsSpan().SequenceEqual(other.Parts);

    public override int GetHashCode() => HashCode.Combine(Group, Line, Parts.Length);
}

/// <summary>
/// What the timeline shows while groups are folded: their bars with a miniature of the content, the parts of the content
/// beside them, and the rows that take no room.
/// </summary>
internal sealed class GroupFolding
{
    public const int StripesPerLine = 4;

    public static readonly GroupFolding None = new([], [], [], [], [], []);

    // A part beside the bar and the stripe it goes on from should lie on one height, so the stripe takes the middle of the line.
    private static readonly int[] s_stripesBesideTail = [2, 1, 3, 0];

    private readonly HashSet<Element> _hidden;
    private readonly HashSet<int> _usedRows;

    // The rows of the bars with those that they hide, from the top. None overlap.
    private readonly List<(int Layer, long LastLayer)> _spans;
    private readonly Dictionary<Element, HashSet<Element>> _contents;
    private readonly Dictionary<int, int> _lines = [];

    private GroupFolding(
        Dictionary<Element, FoldedGroup> groups,
        Dictionary<Element, FoldedTail> tails,
        HashSet<Element> hidden,
        HashSet<int> usedRows,
        List<(int Layer, long LastLayer)> spans,
        Dictionary<Element, HashSet<Element>> contents
    )
    {
        Groups = groups;
        Tails = tails;
        _hidden = hidden;
        _usedRows = usedRows;
        _spans = spans;
        _contents = contents;
        foreach ((Element group, FoldedGroup folded) in groups)
            _lines[group.ZIndex.Value] = Math.Max(_lines.GetValueOrDefault(group.ZIndex.Value), folded.Lines);
    }

    /// <summary>The folded groups that show. One in another folded group is content of that one.</summary>
    public IReadOnlyDictionary<Element, FoldedGroup> Groups { get; }

    public IReadOnlyDictionary<Element, FoldedTail> Tails { get; }

    /// <summary>The elements in the folded groups, which do not show on their rows.</summary>
    public IReadOnlyCollection<Element> Hidden => _hidden;

    public bool Hides(Element element) => _hidden.Contains(element);

    /// <summary>The element, or the folded group whose bar shows it when it shows nowhere else.</summary>
    public Element GetShown(Element element) =>
        Hides(element) && !Tails.ContainsKey(element)
            ? _contents.First(item => item.Value.Contains(element)).Key
            : element;

    /// <summary>Tells which elements the folded group holds, down through the groups in it.</summary>
    public Func<Element, bool> IsIn(Element group) => _contents.GetValueOrDefault(group, []).Contains;

    /// <summary>The elements that show beside the bars on the rows during the time.</summary>
    public IEnumerable<Element> FindTails(TimeRange range, int firstRow, int lastRow) =>
        Tails
            .Where(item =>
                item.Value.Group.ZIndex.Value >= firstRow
                && item.Value.Group.ZIndex.Value <= lastRow
                && item.Value.Parts.Any(part => GetTime(item.Key, part).Intersects(range))
            )
            .Select(item => item.Key);

    private static TimeRange GetTime(Element element, (double Start, double End) part)
    {
        long length = element.Length.Value.Flicks;
        return TimeRange.FromRange(
            element.Start.Value + new MediaTime((long)(part.Start * length)),
            element.Start.Value + new MediaTime((long)(part.End * length))
        );
    }

    /// <summary>Whether a row takes no room: a folded group holds it, and nothing on it shows.</summary>
    public bool HidesRow(int row) => !_usedRows.Contains(row) && FindBarRow(row) is not null;

    /// <summary>The row, or that of the bar which shows what is on it when it takes no room.</summary>
    public int GetShownRow(int row) => !_usedRows.Contains(row) && FindBarRow(row) is { } bar ? bar : row;

    /// <summary>The row where the element shows: that of the bar for one that shows beside it.</summary>
    public int GetShownRow(Element element) =>
        Tails.GetValueOrDefault(element)?.Group.ZIndex.Value ?? element.ZIndex.Value;

    /// <summary>The lines that the bars on a row need below it, or none.</summary>
    public int GetLines(int row) => _lines.GetValueOrDefault(row);

    private int? FindBarRow(int row)
    {
        int low = 0;
        int high = _spans.Count;
        while (low < high)
        {
            int middle = low + ((high - low) / 2);
            if (_spans[middle].LastLayer < row)
                low = middle + 1;
            else
                high = middle;
        }

        return low < _spans.Count && _spans[low].Layer < row ? _spans[low].Layer : null;
    }

    public static GroupFolding Create(Scene scene, Func<Element, bool> isFolded)
    {
        Dictionary<GroupElement, HashSet<Element>> contents = [];
        foreach (GroupElement group in scene.GroupElements)
        {
            if (!isFolded(group.Element))
                continue;

            HashSet<Element> content = scene.IncludeGroupContents([group.Element]);
            content.Remove(group.Element);
            contents.Add(group, content);
        }

        if (contents.Count == 0)
            return None;

        HashSet<Element> hidden = [.. contents.Values.SelectMany(content => content)];
        (Element Group, HashSet<Element> Content)[] shown =
        [
            .. contents
                .Where(item => !hidden.Contains(item.Key.Element))
                .Select(item => (item.Key.Element, item.Value)),
        ];
        Dictionary<Element, FoldedTail> tails = CreateTails(shown);
        var groups = new Dictionary<Element, FoldedGroup>();
        foreach ((Element group, HashSet<Element> content) in shown)
        {
            Element[] elements =
            [
                .. content.OrderBy(element => element.ZIndex.Value).ThenBy(element => element.Start.Value),
            ];
            int lines = 1;
            var stripeRows = new Dictionary<int, int>();
            foreach (Element element in elements)
            {
                if (tails.GetValueOrDefault(element) is not { } tail || tail.Group != group)
                    continue;

                lines = Math.Max(lines, tail.Line + 1);
                foreach (int stripe in s_stripesBesideTail)
                {
                    int slot = (tail.Line * StripesPerLine) + stripe;
                    if (!stripeRows.ContainsKey(element.ZIndex.Value) && !stripeRows.ContainsValue(slot))
                        stripeRows.Add(element.ZIndex.Value, slot);
                }
            }

            groups.Add(
                group,
                new FoldedGroup(CreateStripes(elements, group.Range, stripeRows, lines * StripesPerLine), lines)
            );
        }

        return new GroupFolding(
            groups,
            tails,
            hidden,
            [.. scene.Children.Where(element => !hidden.Contains(element)).Select(element => element.ZIndex.Value)],
            CreateSpans(contents.Where(item => groups.ContainsKey(item.Key.Element))),
            shown.ToDictionary(item => item.Group, item => item.Content)
        );
    }

    private static List<(int Layer, long LastLayer)> CreateSpans(
        IEnumerable<KeyValuePair<GroupElement, HashSet<Element>>> shown
    )
    {
        var spans = new List<(int Layer, long LastLayer)>();
        foreach ((GroupElement group, HashSet<Element> content) in shown.OrderBy(item => item.Key.Layer))
        {
            long last = content.Aggregate(group.LastLayer, (last, element) => Math.Max(last, element.ZIndex.Value));
            if (spans.Count > 0 && spans[^1] is var before && group.Layer <= before.LastLayer)
                spans[^1] = before with { LastLayer = Math.Max(before.LastLayer, last) };
            else
                spans.Add((group.Layer, last));
        }

        return spans;
    }

    // Each part beside a bar takes the first line on which it meets no other one, and no other bar on the row.
    private static Dictionary<Element, FoldedTail> CreateTails((Element Group, HashSet<Element> Content)[] shown)
    {
        var holders = new Dictionary<Element, List<Element>>();
        foreach ((Element group, HashSet<Element> content) in shown)
        {
            foreach (Element element in content)
            {
                if (holders.TryGetValue(element, out List<Element>? groups))
                    groups.Add(group);
                else
                    holders.Add(element, [group]);
            }
        }

        var found = new List<(Element Group, Element Element, (double Start, double End)[] Parts)>();
        foreach ((Element element, List<Element> groups) in holders)
        {
            // A long element can be in groups that follow each other. What it has after them shows beside the last one.
            (double Start, double End)[] parts = GroupLayout.Subtract(
                element.Range,
                groups.Select(group => group.Range)
            );
            if (parts.Length == 0)
                continue;

            Element beside =
                parts[^1].End < 1 ? groups.MinBy(group => group.Start.Value)! : groups.MaxBy(group => group.Range.End)!;
            found.Add((beside, element, parts));
        }

        var tails = new Dictionary<Element, FoldedTail>();
        ILookup<int, Element> bars = shown.Select(item => item.Group).ToLookup(group => group.ZIndex.Value);
        foreach (var row in found.GroupBy(item => item.Group.ZIndex.Value))
        {
            var lines = new List<LineTimes>();
            ILookup<Element, Element> besideBar = row.ToLookup(item => item.Group, item => item.Element);
            foreach (Element bar in bars[row.Key])
            {
                // A bar is as high as the parts that end at it, or start at it, need. Those of the other bars go below it.
                TimeRange range = bar.Range;
                int before = besideBar[bar].Count(element => element.Start.Value < range.Start);
                int after = besideBar[bar].Count(element => element.Range.End > range.End);
                for (int line = 0; line < Math.Max(1, Math.Max(before, after)); line++)
                    GetLine(line).Take(range);
            }

            foreach (
                (Element group, Element element, (double Start, double End)[] parts) in row.OrderBy(item =>
                        item.Element.ZIndex.Value
                    )
                    .ThenBy(item => item.Element.Start.Value)
            )
            {
                TimeRange[] times = [.. parts.Select(part => GetTime(element, part))];
                int line = 0;
                while (!times.All(GetLine(line).IsFree))
                    line++;
                foreach (TimeRange time in times)
                    lines[line].Take(time);
                tails.Add(element, new FoldedTail(group, line, parts));
            }

            LineTimes GetLine(int line)
            {
                if (line == lines.Count)
                    lines.Add(new LineTimes());
                return lines[line];
            }
        }

        return tails;
    }

    // The times that are taken on a line beside the bars, in order. They do not overlap.
    private sealed class LineTimes
    {
        private readonly List<TimeRange> _times = [];

        public bool IsFree(TimeRange time)
        {
            int next = FindNext(time.End);
            return next == 0 || !_times[next - 1].Intersects(time);
        }

        public void Take(TimeRange time) => _times.Insert(FindNext(time.Start), time);

        // The first that starts at the time or later.
        private int FindNext(MediaTime time)
        {
            int low = 0;
            int high = _times.Count;
            while (low < high)
            {
                int middle = low + ((high - low) / 2);
                if (_times[middle].Start < time)
                    low = middle + 1;
                else
                    high = middle;
            }

            return low;
        }
    }

    // The rows that have no line yet take the free ones from the top. The rest is left out.
    private static List<FoldedStripe> CreateStripes(
        Element[] elements,
        TimeRange range,
        Dictionary<int, int> rows,
        int slots
    )
    {
        var stripes = new List<FoldedStripe>();
        double length = range.Duration.Flicks;
        HashSet<int> taken = [.. rows.Values];
        int next = 0;
        foreach (Element element in elements)
        {
            // The bars of the groups in it say less than what they hold.
            if (GroupElement.Of(element) is not null || !element.Range.Intersects(range))
                continue;

            int row = element.ZIndex.Value;
            if (!rows.TryGetValue(row, out int slot))
            {
                while (taken.Contains(next))
                    next++;
                slot = next++;
                rows.Add(row, slot);
            }

            if (slot >= slots)
                continue;

            stripes.Add(
                new FoldedStripe(
                    element,
                    Math.Max(0, (element.Start.Value - range.Start).Flicks / length),
                    Math.Min(1, (element.Range.End - range.Start).Flicks / length),
                    slot
                )
            );
        }

        return stripes;
    }
}
