using Beutl.Media.Mattes;

namespace Beutl.Editor.Services;

// What a click on a picture makes of the clicks that pick its subjects. The points are fractions of the picture, and a mask is a
// matte over the whole picture whose values say how sure the model is, as ISubjectPicker gives them.
internal static class SubjectPickMath
{
    // A point of a mask with more than half the values is the subject's.
    private const byte Half = 127;

    // How far apart, in values of a mask of 256 x 256, two masks can be and still touch. On pictures of a cup and of a cat, what
    // is picked by a part of one thing overlaps what the whole gives, so this only covers the seam between two soft edges. A wider
    // gap would reach into the background: a handle is 2 away from the table behind it.
    public const int TouchGap = 2;

    // As fractions of the picture, how near to a click that takes away an earlier click is that it cannot stay an adding one.
    private const float TooNear = 0.05f;

    // The subject whose mask is at a point, the surest one where several are.
    public static int? SubjectAt(IReadOnlyList<(int Subject, BackgroundMatte Mask)> picked, float x, float y)
    {
        int? found = null;
        byte sure = Half;
        foreach ((int subject, BackgroundMatte mask) in picked)
        {
            byte value = mask.Values[(Index(y, mask.Height) * mask.Width) + Index(x, mask.Width)];
            if (value > sure)
                (found, sure) = (subject, value);
        }

        return found;

        static int Index(float at, int length) => Math.Clamp((int)(at * length), 0, length - 1);
    }

    // The picked subject that a mask touches, the one that it shares the most with where it touches several, or null.
    public static int? FindTouched(
        IReadOnlyList<(int Subject, BackgroundMatte Mask)> picked, BackgroundMatte mask, int gap = TouchGap)
    {
        int? found = null;
        int most = 0;
        foreach ((int subject, BackgroundMatte other) in picked)
        {
            int count = CountTouching(mask, other, gap);
            if (count > most)
                (found, most) = (subject, count);
        }

        return found;
    }

    // How many points of one mask have a point of the other within the gap, in rows and in columns.
    public static int CountTouching(BackgroundMatte mask, BackgroundMatte other, int gap)
    {
        if (mask.Width != other.Width || mask.Height != other.Height)
            throw new ArgumentException("The masks differ in size.", nameof(other));

        int width = mask.Width, height = mask.Height;
        // The number of points of the other above and left of each point, so that any box of it is counted at once.
        var sums = new int[(width + 1) * (height + 1)];
        ReadOnlySpan<byte> there = other.Values;
        for (int y = 0; y < height; y++)
        {
            int row = 0;
            for (int x = 0; x < width; x++)
            {
                row += there[(y * width) + x] > Half ? 1 : 0;
                sums[((y + 1) * (width + 1)) + x + 1] = sums[(y * (width + 1)) + x + 1] + row;
            }
        }

        int count = 0;
        ReadOnlySpan<byte> here = mask.Values;
        for (int y = 0; y < height; y++)
        {
            int top = Math.Max(0, y - gap), bottom = Math.Min(height, y + gap + 1);
            for (int x = 0; x < width; x++)
            {
                if (here[(y * width) + x] <= Half)
                    continue;

                int left = Math.Max(0, x - gap), right = Math.Min(width, x + gap + 1);
                int within = sums[(bottom * (width + 1)) + right] - sums[(top * (width + 1)) + right]
                    - sums[(bottom * (width + 1)) + left] + sums[(top * (width + 1)) + left];
                count += within > 0 ? 1 : 0;
            }
        }

        return count;
    }

    // A point well inside a mask and away from another point, or null where the mask has none.
    public static (float X, float Y)? InteriorPoint(BackgroundMatte mask, float awayX, float awayY)
    {
        int width = mask.Width, height = mask.Height;
        ReadOnlySpan<byte> values = mask.Values;
        // How many steps each point of the mask is from one that is not of it, by two sweeps.
        var depth = new int[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width) + x;
                depth[i] = values[i] <= Half ? 0 : 1 + Math.Min(x > 0 ? depth[i - 1] : 0, y > 0 ? depth[i - width] : 0);
            }
        }

        (float X, float Y)? found = null;
        float best = 0;
        for (int y = height - 1; y >= 0; y--)
        {
            for (int x = width - 1; x >= 0; x--)
            {
                int i = (y * width) + x;
                if (depth[i] == 0)
                    continue;

                depth[i] = Math.Min(depth[i], 1 + Math.Min(x < width - 1 ? depth[i + 1] : 0, y < height - 1 ? depth[i + width] : 0));
                float px = (x + 0.5f) / width, py = (y + 0.5f) / height;
                float away = MathF.Sqrt(((px - awayX) * (px - awayX)) + ((py - awayY) * (py - awayY))) * Math.Max(width, height);
                float score = Math.Min(depth[i], away / 2);
                if (score > best)
                    (found, best) = ((px, py), score);
            }
        }

        return found;
    }

    // The number for a subject that is new.
    public static int NextSubject(BackgroundRemovalPicks picks)
        => picks.Count == 0 ? 0 : picks.Max(static pick => pick.Subject) + 1;

    // Whether a click takes away: it is asked to, or it is on what is picked already.
    public static bool TakesAway(IReadOnlyList<(int Subject, BackgroundMatte Mask)> picked, float x, float y, bool asked)
        => asked || SubjectAt(picked, x, y) != null;

    // The clicks after one more on a frame, or null where it changes nothing. Picked are the subjects that the frame shows, and alone is
    // what the click would pick by itself, which only an adding click needs.
    public static BackgroundRemovalPicks? Click(
        BackgroundRemovalPicks picks, int frame, float x, float y, bool takesAway,
        IReadOnlyList<(int Subject, BackgroundMatte Mask)> picked, BackgroundMatte? alone)
    {
        int? under = SubjectAt(picked, x, y);
        if (takesAway || under != null)
        {
            if (under is not { } subject)
                return null;

            return AppendToSet(picks, picked, new BackgroundRemovalPick(frame, x, y, false, subject));
        }

        int number = (alone == null ? null : FindTouched(picked, alone)) ?? NextSubject(picks);
        return AppendToSet(picks, picked, new BackgroundRemovalPick(frame, x, y, true, number));
    }

    // The clicks of a frame define its subjects from there on, whatever the frames before it say. So the first one on a frame that shows
    // the subject already comes with adding clicks for what is shown, or a correction would keep only what it adds.
    private static BackgroundRemovalPicks? AppendToSet(
        BackgroundRemovalPicks picks, IReadOnlyList<(int Subject, BackgroundMatte Mask)> picked, BackgroundRemovalPick click)
    {
        bool hasSet = picks.Any(pick => pick.Adds && pick.Frame == click.Frame && pick.Subject == click.Subject);
        BackgroundMatte? shown = hasSet ? null : picked.FirstOrDefault(item => item.Subject == click.Subject).Mask;
        return Append(picks, shown == null ? [click] : [.. CarryOver(picks, shown, click), click]);
    }

    private static BackgroundRemovalPicks? Append(BackgroundRemovalPicks picks, BackgroundRemovalPick[] added)
        => picks.Count + added.Length > BackgroundRemovalPicks.MaxCount ? null : new BackgroundRemovalPicks(picks.Concat(added));

    // The adding clicks of the subject that rule the frame, as far as they are still on what it shows of it and away from the click that
    // comes after them: they are the ones that picked it, and one point made up in their place may pick a small part of it alone. Where none
    // is left, one point well inside what it shows.
    private static IEnumerable<BackgroundRemovalPick> CarryOver(
        BackgroundRemovalPicks picks, BackgroundMatte mask, BackgroundRemovalPick click)
    {
        BackgroundRemovalPick[] adds = [.. picks.Where(pick => pick.Adds && pick.Subject == click.Subject)];
        if (adds.Length > 0)
        {
            // The last frame before this one that has them, and else the first one after it.
            int ruling = adds.Any(pick => pick.Frame < click.Frame)
                ? adds.Where(pick => pick.Frame < click.Frame).Max(pick => pick.Frame)
                : adds.Min(pick => pick.Frame);
            BackgroundRemovalPick[] kept =
            [
                .. adds.Where(pick => pick.Frame == ruling
                        && SubjectAt([(click.Subject, mask)], pick.X, pick.Y) != null
                        && MathF.Sqrt(((pick.X - click.X) * (pick.X - click.X)) + ((pick.Y - click.Y) * (pick.Y - click.Y))) >= TooNear)
                    .Select(pick => pick with { Frame = click.Frame }),
            ];
            if (kept.Length > 0)
                return kept;
        }

        return InteriorPoint(mask, click.X, click.Y) is { } inside
            ? [click with { X = inside.X, Y = inside.Y, Adds = true }]
            : [];
    }
}
