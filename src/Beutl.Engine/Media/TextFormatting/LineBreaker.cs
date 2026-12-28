using System.Globalization;
using System.Text;
using static Beutl.Media.TextFormatting.LineBreakClass;

namespace Beutl.Media.TextFormatting;

// Where a line of text can end: the rules of UAX #14 (Unicode 17), with small kana kept off the start of a line. Thai and its
// neighbors, which need a dictionary, end a line at a space or a zero-width space only.
internal static class LineBreaker
{
    // A character with the marks and joiners after it, which the rules take as one (LB9).
    private readonly record struct Unit(LineBreakClass Class, int Start, Rune Rune, bool EndsWithJoiner)
    {
        public bool IsEastAsian => IsWide(Rune.Value);

        public bool IsInitialQuote => Class == QU && Rune.GetUnicodeCategory(Rune) == UnicodeCategory.InitialQuotePunctuation;

        public bool IsFinalQuote => Class == QU && Rune.GetUnicodeCategory(Rune) == UnicodeCategory.FinalQuotePunctuation;

        public bool IsAksara => Class is AK or AS || Rune.Value == 0x25CC;
    }

    // For each character of text, whether a line can end before it. The start of the text is no such place.
    public static bool[] FindBreaks(ReadOnlySpan<char> text)
    {
        var breaks = new bool[text.Length];
        List<Unit> units = Read(text);
        for (int i = 1; i < units.Count; i++)
            breaks[units[i].Start] = CanBreakBefore(units, i);
        return breaks;
    }

    // Whether a word that is too long for a line can be split at index, where the rules have no break: not before what must not
    // start a line, nor after what must not end one.
    public static bool CanSplit(string text, int index)
    {
        // The characters may be marks, which stand for themselves here.
        int before = char.IsLowSurrogate(text[index - 1]) && index > 1 ? index - 2 : index - 1;
        return ReadAt(before) is { Class: not (OP or GL or WJ), IsInitialQuote: false }
            && ReadAt(index) is { Class: not (CL or CP or EX or IS or IN or NS or GL or WJ), IsFinalQuote: false };

        Unit ReadAt(int at)
        {
            Rune rune = Rune.TryGetRuneAt(text, at, out Rune found) ? found : Rune.ReplacementChar;
            return new Unit(LineBreakClasses.Get(rune), at, rune, false);
        }
    }

    private static List<Unit> Read(ReadOnlySpan<char> text)
    {
        var units = new List<Unit>(text.Length);
        int index = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            LineBreakClass found = LineBreakClasses.Get(rune);
            if (found is CM or ZWJ)
            {
                if (units.Count > 0 && units[^1] is { Class: not (BK or CR or LF or NL or SP or ZW) } marked)
                    units[^1] = marked with { EndsWithJoiner = found == ZWJ };
                else
                    units.Add(new Unit(AL, index, rune, found == ZWJ));
            }
            else
            {
                units.Add(new Unit(found, index, rune, false));
            }

            // An unpaired surrogate is read as U+FFFD, which is one character as well.
            index += rune.Utf16SequenceLength;
        }

        return units;
    }

    private static bool CanBreakBefore(List<Unit> units, int index)
    {
        Unit before = units[index - 1];
        Unit after = units[index];
        LineBreakClass a = before.Class;
        LineBreakClass b = after.Class;

        // LB4 to LB7
        if (a == CR && b == LF) return false;
        if (a is BK or CR or LF or NL) return true;
        if (b is BK or CR or LF or NL or SP or ZW) return false;

        // LB8 to LB12a
        int solid = index - 1;
        while (solid > 0 && units[solid].Class == SP) solid--;
        LineBreakClass s = units[solid].Class;
        if (s == ZW) return true;
        if (before.EndsWithJoiner || a is WJ or GL || b == WJ) return false;
        if (b == GL && a is not (SP or BA or HY or HH)) return false;

        // LB13 to LB18
        if (b is CL or CP or EX or SY || s == OP) return false;
        if (units[solid].IsInitialQuote && ClassAt(solid - 1) is null or BK or CR or LF or NL or OP or QU or GL or SP or ZW) return false;
        if (after.IsFinalQuote
            && ClassAt(index + 1) is null or SP or GL or WJ or CL or QU or CP or EX or IS or SY or BK or CR or LF or NL or ZW)
        {
            return false;
        }

        if (b == IS) return a == SP && ClassAt(index + 1) == NU;
        if ((s is CL or CP && b == NS) || (s == B2 && b == B2)) return false;
        if (a == SP) return true;

        // LB19 and LB19a
        if (b == QU && (!after.IsInitialQuote || !before.IsEastAsian || index + 1 == units.Count || !units[index + 1].IsEastAsian)) return false;
        if (a == QU && (!before.IsFinalQuote || !after.IsEastAsian || index == 1 || !units[index - 2].IsEastAsian)) return false;

        // LB20 to LB22
        if (a == CB || b == CB) return true;
        if (a is HY or HH && b is AL or HL && ClassAt(index - 2) is null or BK or CR or LF or NL or SP or ZW or CB or GL) return false;
        if (b is BA or HH or HY or NS or IN || a == BB) return false;
        if (a is HY or HH && ClassAt(index - 2) == HL && b != HL) return false;
        if (a == SY && b == HL) return false;

        // LB23 to LB25
        if ((a is AL or HL && b is NU or PR or PO) || (a is NU or PR or PO && b is AL or HL)) return false;
        if ((a == PR && b is ID or EB or EM) || (a is ID or EB or EM && b == PO)) return false;
        if (IsInNumber(units, index)) return false;

        // LB26 and LB27
        if ((a == JL && b is JL or JV or H2 or H3) || (a is JV or H2 && b is JV or JT) || (a is JT or H3 && b == JT)) return false;
        if ((IsKorean(a) && b == PO) || (a == PR && IsKorean(b))) return false;

        // LB28 to LB30b
        if (a is AL or HL or IS && b is AL or HL) return false;
        if (IsInAksara(units, index)) return false;
        if ((a is AL or HL or NU && b == OP && !after.IsEastAsian) || (a == CP && !before.IsEastAsian && b is AL or HL or NU)) return false;
        if (a == RI && b == RI)
        {
            int first = index - 1;
            while (first > 0 && units[first - 1].Class == RI) first--;
            if ((index - first) % 2 == 1) return false;
        }

        return b != EM || (a != EB && !IsReservedPictograph(before.Rune));

        LineBreakClass? ClassAt(int at) => at >= 0 && at < units.Count ? units[at].Class : null;
    }

    // LB25: a number with its signs, separators and units.
    private static bool IsInNumber(List<Unit> units, int index)
    {
        LineBreakClass a = units[index - 1].Class;
        LineBreakClass b = units[index].Class;
        if (b is PO or PR or NU)
        {
            int at = index - 1;
            bool closed = a is CL or CP;
            if (closed) at--;
            while (at >= 0 && units[at].Class is SY or IS) at--;
            if (at >= 0 && units[at].Class == NU && (b != NU || !closed)) return true;
        }

        if (a is PO or PR && b == OP && index + 1 < units.Count)
        {
            LineBreakClass next = units[index + 1].Class;
            if (next == NU || (next == IS && index + 2 < units.Count && units[index + 2].Class == NU)) return true;
        }

        return a is PO or PR or HY or IS && b == NU;
    }

    // LB28a: a syllable of a Brahmic script.
    private static bool IsInAksara(List<Unit> units, int index)
    {
        Unit before = units[index - 1];
        Unit after = units[index];
        if (before.Class == AP) return after.IsAksara;
        if (before.IsAksara && after.Class is VF or VI) return true;
        if (before.Class == VI && index > 1 && units[index - 2].IsAksara && after.IsAksara && after.Class != AS) return true;
        return before.IsAksara && after.IsAksara && index + 1 < units.Count && units[index + 1].Class == VF;
    }

    private static bool IsKorean(LineBreakClass value) => value is JL or JV or JT or H2 or H3;

    // The blocks of the East Asian widths F, H and W.
    private static bool IsWide(int value)
        => value is (>= 0x1100 and <= 0x115F) or 0x2329 or 0x232A or (>= 0x2E80 and <= 0x303E) or (>= 0x3041 and <= 0xA4CF) or (>= 0xA960 and <= 0xA97F)
            or (>= 0xAC00 and <= 0xD7A3) or (>= 0xF900 and <= 0xFAFF) or (>= 0xFE10 and <= 0xFE19) or (>= 0xFE30 and <= 0xFE6F)
            or (>= 0xFF01 and <= 0xFFEE) or (>= 0x16FE0 and <= 0x1B2FF) or (>= 0x1F200 and <= 0x1FAFF) or (>= 0x20000 and <= 0x3FFFD);

    // The code points that Unicode keeps for coming emoji.
    private static bool IsReservedPictograph(Rune rune)
        => rune.Value is >= 0x1F000 and <= 0x1FFFD && Rune.GetUnicodeCategory(rune) == UnicodeCategory.OtherNotAssigned;
}
