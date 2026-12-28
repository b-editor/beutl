using System.Globalization;
using System.Text.RegularExpressions;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Media;

namespace Beutl.Editor.Services;

// Which side of its keyframes a loop goes on at.
internal enum LoopSide
{
    Before,
    After,
    Both
}

// The loop that an expression over keyframes makes when it does nothing else, and the expression for one.
internal readonly partial record struct KeyFrameLoop(LoopMode Mode, LoopSide Side, int KeyFrameCount = 0)
{
    // LoopIn leaves the value as it is from the first keyframe on, so where it changes nothing, LoopOut can.
    public string ToExpression()
    {
        string arguments = KeyFrameCount == 0
            ? $"LoopMode.{Mode}"
            : string.Create(CultureInfo.InvariantCulture, $"LoopMode.{Mode}, {KeyFrameCount}");
        return Side switch
        {
            LoopSide.Before => $"LoopIn({arguments})",
            LoopSide.After => $"LoopOut({arguments})",
            _ => $"Value.Equals(LoopIn({arguments})) ? LoopOut({arguments}) : LoopIn({arguments})",
        };
    }

    // The loop of an expression that only loops, or null for every other one.
    public static KeyFrameLoop? Parse(string? expression)
    {
        if (expression is null || !expression.Contains("Loop", StringComparison.Ordinal)) return null;

        string text = Spaces().Replace(expression, "").TrimEnd(';');
        if (One().Match(text) is { Success: true } one)
        {
            LoopSide side = one.Groups["side"].ValueSpan is "In" ? LoopSide.Before : LoopSide.After;
            return ParseArguments(one.Groups["arguments"].Value, side);
        }

        return Both().Match(text) is { Success: true } both
            ? ParseArguments(both.Groups["arguments"].Value, LoopSide.Both)
            : null;
    }

    // The loop of property's keyframes. Properties that a row joins have a part of one expression each.
    public static KeyFrameLoop? Find(IProperty? property)
        => property is IExpressionProperty { Expression: { } expression } ? Find(expression) : null;

    public static KeyFrameLoop? Find(IExpression? expression)
        => Parse((expression as IComponentExpression)?.Source ?? expression?.ExpressionString);

    // The keyframe times that the loop makes in range beyond those in times, which are in order.
    public IEnumerable<MediaTime> Repeat(IReadOnlyList<MediaTime> times, TimeRange range)
    {
        MediaTime[] keys = [.. times.Distinct()];
        if (Mode == LoopMode.Continue || keys.Length < 2) return [];

        int count = KeyFrameCount == 0 ? keys.Length : Math.Min(KeyFrameCount, keys.Length);
        IEnumerable<MediaTime> made = [];
        if (Side != LoopSide.After) made = Repeat(keys[..count], range, -1).AsEnumerable().Reverse();
        if (Side != LoopSide.Before) made = made.Concat(Repeat(keys[^count..], range, 1));
        return made;
    }

    // A loop of a frame over an hour has more keyframes than anyone can tell apart.
    private const int MaxRepeats = 10000;

    private List<MediaTime> Repeat(MediaTime[] keys, TimeRange range, int direction)
    {
        var made = new List<MediaTime>();
        long duration = (keys[^1] - keys[0]).Flicks;
        long limit = direction > 0 ? range.End.Flicks : range.Start.Flicks;
        // The range can lie any number of cycles away from the keyframes. It starts within the cycle after the first one here,
        // or with the keyframe that the two share.
        long away = direction > 0 ? (range.Start - keys[^1]).Flicks : (keys[0] - range.End).Flicks;
        for (long cycle = Math.Max(1, away / duration); made.Count < MaxRepeats; cycle++)
        {
            // From the keyframe that this cycle shares with the one before.
            long from = (direction > 0 ? keys[^1] : keys[0]).Flicks + (direction * (cycle - 1) * duration);
            bool isReversed = Mode == LoopMode.PingPong && cycle % 2 == 1;
            for (int i = 1; i < keys.Length; i++)
            {
                bool countsFromStart = direction > 0 != isReversed;
                long passed = countsFromStart ? (keys[i] - keys[0]).Flicks : (keys[^1] - keys[^(i + 1)]).Flicks;
                long time = from + (direction * passed);
                if (direction > 0 ? time > limit : time < limit) return made;
                if (time >= range.Start.Flicks && time <= range.End.Flicks) made.Add(new MediaTime(time));
            }
        }

        return made;
    }

    // One keyframe is no stretch to repeat, so an expression that asks for it does not loop.
    private static KeyFrameLoop? ParseArguments(string arguments, LoopSide side)
    {
        if (Arguments().Match(arguments) is not { Success: true } match) return null;

        LoopMode mode = LoopMode.Cycle;
        if (match.Groups["mode"] is { Success: true } name && !Enum.TryParse(name.ValueSpan, out mode)) return null;

        int count = 0;
        if (match.Groups["count"] is { Success: true } number
            && (!int.TryParse(number.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out count) || count == 1))
        {
            return null;
        }

        return new KeyFrameLoop(mode, side, count);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^Loop(?<side>In|Out)\((?<arguments>[^()]*)\)$")]
    private static partial Regex One();

    [GeneratedRegex(@"^Value\.Equals\(LoopIn\((?<arguments>[^()]*)\)\)\?LoopOut\(\k<arguments>\):LoopIn\(\k<arguments>\)$")]
    private static partial Regex Both();

    [GeneratedRegex(@"^(?:(?:mode:)?LoopMode\.(?<mode>[A-Za-z]+))?(?:(?:^|,)(?:keyframes:)?(?<count>[0-9]+))?$")]
    private static partial Regex Arguments();
}
