using System.Globalization;
using System.Text;

namespace Beutl.Editor.Html;

/// <summary>
/// The <c>z-index</c> of an element as the text of a page gives it: its own <c>style</c> attribute and the rules of the
/// page's <c>style</c> elements, by the cascade of specificity and order. Computed styles need a browser; a rule that
/// this does not read (a pseudo-class, a sibling combinator, a media query, a variable) counts as no rule, and the
/// element then stands where its place in the document puts it.
/// </summary>
internal sealed class HtmlStyles
{
    // More rules than this are not read; a page that has them is not drawn by their z-index, so the document order decides.
    private const int MaxRules = 4096;

    private readonly List<Rule> _rules = [];

    public HtmlStyles(HtmlDocument document)
    {
        int order = 0;
        foreach (HtmlElement style in document.Elements)
        {
            if (style.Name != "style" || style.IsInert)
            {
                continue;
            }

            foreach (Rule rule in ReadRules(style.InnerText, ref order))
            {
                _rules.Add(rule);
            }
        }
    }

    /// <summary>The integer <c>z-index</c> the cascade gives the element, or null for <c>auto</c> and for none.</summary>
    public int? GetZIndex(HtmlElement element)
    {
        Candidate? best = null;
        foreach (Rule rule in _rules)
        {
            if (!rule.Matches(element))
            {
                continue;
            }

            var candidate = new Candidate(rule.Value, rule.Important, false, rule.Specificity, rule.Order);
            if (best is null || candidate.Beats(best.Value))
            {
                best = candidate;
            }
        }

        if (element.GetValue("style") is { } inline && TryReadZIndex(inline, out Declaration found))
        {
            var candidate = new Candidate(found.Value, found.Important, true, default, int.MaxValue);
            if (best is null || candidate.Beats(best.Value))
            {
                best = candidate;
            }
        }

        return best?.Value;
    }

    /// <summary>Whether the <c>z-index</c> of the element comes from a rule that says <c>!important</c>, which a style attribute does not outweigh.</summary>
    public bool IsZIndexImportantFromRule(HtmlElement element)
    {
        Candidate? best = null;
        foreach (Rule rule in _rules)
        {
            if (!rule.Matches(element))
            {
                continue;
            }

            var candidate = new Candidate(rule.Value, rule.Important, false, rule.Specificity, rule.Order);
            if (best is null || candidate.Beats(best.Value))
            {
                best = candidate;
            }
        }

        return best is { Important: true };
    }

    /// <summary>What tells whether an element matches the selector, or null for a selector with a part that is not read.</summary>
    internal static Func<HtmlElement, MatchBudget, bool>? ReadSelector(string text)
        => Selector.TryParse(text, out Selector? selector) && selector is not null ? selector.Matches : null;

    /// <summary>
    /// The work that matching selectors may take, counted as it is done: a step is a part of a selector compared with an element,
    /// or an ancestor looked at. Once it is spent, nothing matches.
    /// </summary>
    internal sealed class MatchBudget(long limit)
    {
        public long Spent { get; set; }

        public bool IsSpent => Spent > limit;
    }

    /// <summary>Reads the last <c>z-index</c> of a list of declarations; <c>auto</c> is a declaration with no value.</summary>
    internal static bool TryReadZIndex(string declarations, out Declaration declaration)
    {
        declaration = default;
        bool seen = false;
        foreach ((string name, string value) in SplitDeclarations(declarations))
        {
            if (!name.Equals("z-index", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string text = value.Trim();
            bool important = false;
            int bang = text.IndexOf('!');
            if (bang >= 0)
            {
                important = text[(bang + 1)..].Trim().Equals("important", StringComparison.OrdinalIgnoreCase);
                text = text[..bang].Trim();
            }

            // A declaration that is not an integer is dropped by a browser, so the one before it stays.
            if (text.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                declaration = new Declaration(null, important);
                seen = true;
            }
            else if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number))
            {
                declaration = new Declaration(number, important);
                seen = true;
            }
        }

        return seen;
    }

    internal readonly record struct Declaration(int? Value, bool Important);

    private readonly record struct Specificity(int Ids, int Classes, int Types) : IComparable<Specificity>
    {
        public int CompareTo(Specificity other)
        {
            int result = Ids.CompareTo(other.Ids);
            if (result != 0)
            {
                return result;
            }

            result = Classes.CompareTo(other.Classes);
            return result != 0 ? result : Types.CompareTo(other.Types);
        }
    }

    private readonly record struct Candidate(int? Value, bool Important, bool Inline, Specificity Specificity, int Order)
    {
        public bool Beats(Candidate other)
        {
            if (Important != other.Important)
            {
                return Important;
            }

            // The style attribute is above every rule of the same weight.
            if (Inline != other.Inline)
            {
                return Inline;
            }

            int specificity = Specificity.CompareTo(other.Specificity);
            return specificity != 0 ? specificity > 0 : Order >= other.Order;
        }
    }

    private static IEnumerable<(string Name, string Value)> SplitDeclarations(string text)
    {
        int depth = 0;
        char quote = '\0';
        int start = 0;
        for (int i = 0; i <= text.Length; i++)
        {
            char c = i < text.Length ? text[i] : ';';
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && depth > 0)
            {
                depth--;
            }
            else if (c == ';' && depth == 0)
            {
                string part = text[start..i];
                start = i + 1;
                int colon = part.IndexOf(':');
                if (colon > 0)
                {
                    yield return (part[..colon].Trim(), part[(colon + 1)..]);
                }
            }
        }
    }

    private static List<Rule> ReadRules(string css, ref int order)
    {
        var rules = new List<Rule>();
        string text = StripComments(css);
        int i = 0;
        while (i < text.Length && rules.Count < MaxRules)
        {
            int open = text.IndexOf('{', i);
            if (open < 0)
            {
                break;
            }

            string prelude = text[i..open].Trim();
            int semicolon = prelude.StartsWith('@') ? text.IndexOf(';', i, open - i) : -1;
            if (semicolon >= 0)
            {
                // An at-rule without a block, such as @import.
                i = semicolon + 1;
                continue;
            }

            int close = FindBlockEnd(text, open);
            string body = close > open ? text[(open + 1)..close] : string.Empty;
            i = close + 1;
            if (prelude.StartsWith('@') || prelude.Length == 0)
            {
                // @media, @supports, @layer and the like: what is inside depends on conditions that are not read here.
                continue;
            }

            // Nested rules (CSS nesting) leave the block; only its own declarations count.
            string own = RemoveNested(body);
            if (!TryReadZIndex(own, out Declaration declaration))
            {
                order++;
                continue;
            }

            foreach (string selectorText in SplitSelectorList(prelude))
            {
                if (Selector.TryParse(selectorText, out Selector? selector) && selector is not null)
                {
                    rules.Add(new Rule(selector, declaration.Value, declaration.Important, order));
                }
            }

            order++;
        }

        return rules;
    }

    internal static string StripComments(string css)
    {
        var builder = new StringBuilder(css.Length);
        int i = 0;
        while (i < css.Length)
        {
            if (i + 1 < css.Length && css[i] == '/' && css[i + 1] == '*')
            {
                int end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? css.Length : end + 2;
                builder.Append(' ');
                continue;
            }

            builder.Append(css[i]);
            i++;
        }

        return builder.ToString();
    }

    internal static int FindBlockEnd(string text, int open)
    {
        int depth = 0;
        char quote = '\0';
        for (int i = open; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return text.Length - 1 < open ? open : text.Length - 1;
    }

    private static string RemoveNested(string body)
    {
        if (body.IndexOf('{') < 0)
        {
            return body;
        }

        var builder = new StringBuilder(body.Length);
        int depth = 0;
        foreach (char c in body)
        {
            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                if (depth > 0)
                {
                    depth--;
                }
            }
            else if (depth == 0)
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    internal static IEnumerable<string> SplitSelectorList(string prelude)
    {
        int depth = 0;
        int start = 0;
        for (int i = 0; i <= prelude.Length; i++)
        {
            char c = i < prelude.Length ? prelude[i] : ',';
            if (c is '(' or '[')
            {
                depth++;
            }
            else if (c is ')' or ']')
            {
                if (depth > 0)
                {
                    depth--;
                }
            }
            else if (c == ',' && depth == 0)
            {
                string part = prelude[start..i].Trim();
                start = i + 1;
                if (part.Length > 0)
                {
                    yield return part;
                }
            }
        }
    }

    private sealed class Rule(Selector selector, int? value, bool important, int order)
    {
        public int? Value { get; } = value;

        public bool Important { get; } = important;

        public int Order { get; } = order;

        public Specificity Specificity => selector.Specificity;

        public bool Matches(HtmlElement element) => selector.Matches(element, budget: null);
    }

    /// <summary>A selector of compounds (type, id, class, attribute) joined by descendant and child combinators.</summary>
    private sealed class Selector
    {
        // A selector of more parts than this is not one a page is written with.
        private const int MaxSelectorParts = 16;

        private readonly List<(Compound Compound, char Combinator)> _parts;

        private Selector(List<(Compound, char)> parts, Specificity specificity)
        {
            _parts = parts;
            Specificity = specificity;
        }

        public Specificity Specificity { get; }

        public static bool TryParse(string text, out Selector? selector)
        {
            selector = null;
            var parts = new List<(Compound, char)>();
            int ids = 0, classes = 0, types = 0;
            int i = 0;
            char combinator = ' ';
            text = text.Trim();
            while (i < text.Length)
            {
                while (i < text.Length && char.IsWhiteSpace(text[i]))
                {
                    i++;
                }

                if (i < text.Length && text[i] == '>')
                {
                    combinator = '>';
                    i++;
                    continue;
                }

                if (i >= text.Length)
                {
                    break;
                }

                if (parts.Count >= MaxSelectorParts
                    || !Compound.TryParse(text, ref i, out Compound? compound, ref ids, ref classes, ref types) || compound is null)
                {
                    return false;
                }

                parts.Add((compound, combinator));
                combinator = ' ';
            }

            if (parts.Count == 0)
            {
                return false;
            }

            selector = new Selector(parts, new Specificity(ids, classes, types));
            return true;
        }

        // The part for the element itself is looked at first: most elements fail it, and they need no record of the failures.
        public bool Matches(HtmlElement element, MatchBudget? budget)
            => _parts[^1].Compound.Matches(element, budget) && MatchFrom(_parts.Count - 1, element, [], budget);

        // A part that failed at an element fails there again however it is reached, so each pair is looked at once: a selector of
        // descendants over a deep tree is the number of parts times the depth, and not the depth to the power of the parts.
        private bool MatchFrom(int index, HtmlElement element, HashSet<(int, HtmlElement)> failed, MatchBudget? budget)
        {
            if (budget is { IsSpent: true } || failed.Contains((index, element)))
            {
                return false;
            }

            (Compound compound, char combinator) = _parts[index];
            bool matched = compound.Matches(element, budget) && (index == 0 || MatchAncestors(index, combinator, element, failed, budget));
            if (!matched)
            {
                failed.Add((index, element));
            }

            return matched;
        }

        // The combinator in front of a part joins it to the part before it.
        private bool MatchAncestors(
            int index, char combinator, HtmlElement element, HashSet<(int, HtmlElement)> failed, MatchBudget? budget)
        {
            if (combinator == '>')
            {
                return element.Parent is { } parent && MatchFrom(index - 1, parent, failed, budget);
            }

            for (HtmlElement? ancestor = element.Parent; ancestor != null && budget is not { IsSpent: true }; ancestor = ancestor.Parent)
            {
                if (budget != null)
                {
                    budget.Spent++;
                }

                if (MatchFrom(index - 1, ancestor, failed, budget))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private sealed class Compound
    {
        private string? _type;
        private string? _id;
        private readonly List<string> _classes = [];
        private readonly List<(string Name, string? Value)> _attributes = [];

        public static bool TryParse(
            string text, ref int index, out Compound? compound, ref int ids, ref int classes, ref int types)
        {
            compound = null;
            var result = new Compound();
            int start = index;
            while (index < text.Length && !char.IsWhiteSpace(text[index]) && text[index] != '>')
            {
                char c = text[index];
                if (c == '*')
                {
                    index++;
                }
                else if (c == '#')
                {
                    string id = ReadIdentifier(text, ref index, index + 1);
                    if (id.Length == 0)
                    {
                        return false;
                    }

                    result._id = id;
                    ids++;
                }
                else if (c == '.')
                {
                    string name = ReadIdentifier(text, ref index, index + 1);
                    if (name.Length == 0)
                    {
                        return false;
                    }

                    result._classes.Add(name);
                    classes++;
                }
                else if (c == '[')
                {
                    int close = text.IndexOf(']', index);
                    if (close < 0)
                    {
                        return false;
                    }

                    string inner = text[(index + 1)..close];
                    int equals = inner.IndexOf('=');
                    if (equals < 0)
                    {
                        result._attributes.Add((inner.Trim(), null));
                    }
                    else
                    {
                        // The operators other than = (~=, |=, ^=, $=, *=) are not read.
                        if (equals > 0 && "~|^$*".Contains(inner[equals - 1]))
                        {
                            return false;
                        }

                        string value = inner[(equals + 1)..].Trim();
                        if (value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0])
                        {
                            value = value[1..^1];
                        }

                        result._attributes.Add((inner[..equals].Trim(), value));
                    }

                    classes++;
                    index = close + 1;
                }
                else if (char.IsAsciiLetter(c) || c is '_' or '-')
                {
                    string type = ReadIdentifier(text, ref index, index);
                    result._type = type.ToLowerInvariant();
                    types++;
                }
                else
                {
                    // A pseudo-class, a sibling combinator or anything else this does not read.
                    return false;
                }
            }

            if (index == start)
            {
                return false;
            }

            compound = result;
            return true;
        }

        public bool Matches(HtmlElement element, MatchBudget? budget)
        {
            if (budget != null)
            {
                budget.Spent++;
            }

            if (_type is not null && element.Name != _type)
            {
                return false;
            }

            if (_id is not null && element.GetValue("id") != _id)
            {
                return false;
            }

            if (_classes.Count > 0)
            {
                string classes = element.GetValue("class") ?? string.Empty;
                string[] present = classes.Split([' ', '\t', '\r', '\n', '\f'], StringSplitOptions.RemoveEmptyEntries);
                // A long class attribute takes as long to split as many elements take to compare.
                if (budget != null)
                {
                    budget.Spent += classes.Length >> 4;
                }

                foreach (string required in _classes)
                {
                    if (Array.IndexOf(present, required) < 0)
                    {
                        return false;
                    }
                }
            }

            foreach ((string name, string? value) in _attributes)
            {
                string? actual = element.GetValue(name);
                if (budget != null)
                {
                    budget.Spent += (actual?.Length ?? 0) >> 4;
                }

                if (actual is null || (value is not null && !string.Equals(actual, value, StringComparison.Ordinal)))
                {
                    return false;
                }
            }

            return true;
        }

        private static string ReadIdentifier(string text, ref int index, int from)
        {
            int i = from;
            while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] is '_' or '-' || text[i] > 127))
            {
                i++;
            }

            string result = text[from..i];
            index = i;
            return result;
        }
    }
}
