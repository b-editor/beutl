namespace Beutl.Media.TextFormatting;

// The room that a line takes: Height across it, of which Before is on the side of the line before it, from its baseline or from the
// middle of a column. Readings is how far the readings reach on that side, from the same place.
internal readonly record struct LineExtent(float Before, float Height, float Readings)
{
    // Puts lines one after the other, with spacing times the distance that they need, and gives the room they take together.
    // positions, unless it is empty, gets where their baselines, or the middles of their columns, are in it.
    public static float Place(ReadOnlySpan<LineExtent> lines, float spacing, Span<float> positions)
    {
        // A reading that does not fit above its line moves all lines apart by the same distance, so that it stays even.
        float room = 0;
        foreach (LineExtent line in lines)
            room = MathF.Max(room, line.Readings - line.Before);

        float start = 0;
        float bottom = 0;
        float end = 0;
        float after = 0;
        bool isFirst = true;
        for (int i = 0; i < lines.Length; i++)
        {
            LineExtent line = lines[i];
            // A blank row takes no room.
            if (line.Height > 0)
            {
                float above = isFirst ? MathF.Max(0, line.Readings - line.Before) : room;
                float top = bottom + above;
                if (!isFirst) top += (spacing - 1) * (after + above + line.Before);
                start = MathF.Min(start, top - above);
                bottom = top + line.Height;
                end = MathF.Max(end, bottom);
                after = line.Height - line.Before;
                isFirst = false;
                if (!positions.IsEmpty) positions[i] = top + line.Before;
            }
            else if (!positions.IsEmpty)
            {
                positions[i] = bottom + line.Before;
            }
        }

        // Lines on top of each other can begin before the first one.
        if (start < 0)
        {
            foreach (ref float position in positions)
                position -= start;
        }

        return end - start;
    }
}
