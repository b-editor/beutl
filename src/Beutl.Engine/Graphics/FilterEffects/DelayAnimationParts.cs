using System.Text;
using Beutl.Graphics.Shapes;

namespace Beutl.Graphics.Effects;

// One of the parts that DelayAnimationEffect moves one after the other: the text it shows, or null for one that is no text,
// and what the delay is multiplied by before it starts.
internal readonly record struct DelayAnimationPart(string? Text, float Rank);

// The parts that the effect moved when a preview drew it last, in the order of the text or of the drawing, with the settings
// that gave them their ranks.
internal sealed class DelayAnimationParts
{
    private readonly Source[] _sources;
    private readonly float[] _ranks;

    private DelayAnimationParts(
        DelayAnimationMode mode, TextAnimationUnit unit, DelayAnimationOrder order, int randomSeed,
        TextAnimationUnit? textUnit, DelayAnimationPart[] parts, Source[] sources, float[] ranks)
    {
        Mode = mode;
        Unit = unit;
        Order = order;
        RandomSeed = randomSeed;
        TextUnit = textUnit;
        Parts = parts;
        _sources = sources;
        _ranks = ranks;
    }

    public DelayAnimationMode Mode { get; }

    public TextAnimationUnit Unit { get; }

    public DelayAnimationOrder Order { get; }

    public int RandomSeed { get; }

    // What each part is, which the order can make a line whatever the unit is. Null for parts that are no text, or that are
    // not all the same.
    public TextAnimationUnit? TextUnit { get; }

    public IReadOnlyList<DelayAnimationPart> Parts { get; }

    // Whether the targets of another frame give these parts, which spares that frame from making them again.
    public bool AreFrom(
        DelayAnimationMode mode, TextAnimationUnit unit, DelayAnimationOrder order, int randomSeed,
        EffectTargets targets, ReadOnlySpan<float> ranks)
    {
        if ((mode, unit, order, randomSeed) != (Mode, Unit, Order, RandomSeed) || !ranks.SequenceEqual(_ranks)) return false;

        for (int i = 0; i < _sources.Length; i++)
        {
            if (Source.Of(targets[i]) != _sources[i]) return false;
        }

        return true;
    }

    public static DelayAnimationParts Create(
        DelayAnimationMode mode, TextAnimationUnit unit, DelayAnimationOrder order, int randomSeed,
        EffectTargets targets, ReadOnlySpan<float> ranks)
    {
        var units = new HashSet<TextAnimationUnit?>();
        var sources = new Source[ranks.Length];
        var parts = new SortedList<(int Occurrence, int Index), DelayAnimationPart>();
        var occurrences = new Dictionary<(long Id, int Revision), (int Place, Dictionary<int, string> Texts)>();
        for (int i = 0; i < ranks.Length; i++)
        {
            sources[i] = Source.Of(targets[i]);
            if (targets[i].TextPart is not { } text)
            {
                units.Add(null);
                parts.Add((i, -1), new DelayAnimationPart(null, Math.Max(ranks[i], 0)));
                continue;
            }

            if (text.Indices.Character < 0) continue;

            units.Add(TextAnimationOrdering.GetUnit(unit, order, text.WritingMode));
            if (!occurrences.TryGetValue((text.OccurrenceId, text.LayoutRevision), out var occurrence))
            {
                occurrence = (i, ReadTexts(text, unit, order));
                occurrences.Add((text.OccurrenceId, text.LayoutRevision), occurrence);
            }

            // The glyphs of a character, and the characters of a word or a line, start together.
            int index = TextAnimationOrdering.GetUnitIndex(unit, order, text);
            if (!parts.ContainsKey((occurrence.Place, index)))
            {
                parts.Add((occurrence.Place, index),
                    new DelayAnimationPart(occurrence.Texts.GetValueOrDefault(index), Math.Max(ranks[i], 0)));
            }
        }

        TextAnimationUnit? textUnit = units.Count == 1 ? units.Single() : null;
        return new DelayAnimationParts(mode, unit, order, randomSeed, textUnit, [.. parts.Values], sources, ranks.ToArray());
    }

    private static Dictionary<int, string> ReadTexts(TextPartTag text, TextAnimationUnit unit, DelayAnimationOrder order)
    {
        var found = new Dictionary<int, StringBuilder>();
        if (text.Positions is { } positions)
        {
            int word = -1;
            for (int i = 0; i < positions.Characters.Length; i++)
            {
                TextPartIndices indices = positions.Characters[i].Indices;
                int index = TextAnimationOrdering.GetUnitIndex(unit, order, text with { Indices = indices });
                if (!found.TryGetValue(index, out StringBuilder? unitText))
                    found.Add(index, unitText = new StringBuilder());
                // The space between two words is no character of its own.
                else if (indices.Word != word)
                    unitText.Append(' ');

                word = indices.Word;
                unitText.Append(positions.Texts[i]);
            }
        }

        return found.ToDictionary(item => item.Key, item => item.Value.ToString());
    }

    private readonly record struct Source(long Occurrence, int Revision, int Character)
    {
        public static Source Of(EffectTarget target)
            => target.TextPart is { } text ? new(text.OccurrenceId, text.LayoutRevision, text.Indices.Character) : default;
    }
}
