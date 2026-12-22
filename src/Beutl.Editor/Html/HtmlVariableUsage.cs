using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Beutl.Editor.Html;

/// <summary>
/// The clips of a composition that each variable of its page is tied to, as the text of the page gives it. A page declares its
/// variables for the whole composition, so this is what tells the ones that a clip uses from the ones of other clips.
/// </summary>
/// <remarks>
/// <para>
/// A variable is tied to a clip when the clip's element, or what is inside it, names it: an attribute there has the id as its
/// whole value, <c>var(--id)</c> is in an attribute there or in a style rule that matches an element there, or a script there
/// names the id as a string or as a member. A tie to an element that holds clips counts for the page and for every clip, which
/// inherit from it, and one to an element outside every clip counts for the page's own element, whose clip id is empty.
/// </para>
/// <para>
/// Where the text does not say which elements are meant (a style rule that this does not read, or one that matches no element,
/// which may be for what a script makes), the variable is tied to all of them: a variable that is folded away though the clip
/// uses it is worse than one that is shown where it is not used. Scripts outside the clips tie nothing, and the files that the
/// page only links to are not read.
/// </para>
/// </remarks>
internal sealed partial class HtmlVariableUsage
{
    // The clip id of what is outside every clip, which the page's own element draws.
    private const string Page = "";

    // Rules nested deeper than this are not followed into, and a rule of more selectors, or of a longer one, is not read.
    private const int MaxNesting = 16;
    private const int MaxSelectors = 256;
    private const int MaxSelectorLength = 4096;

    // The work that the style rules of a page may take: the characters of the selectors that nesting makes, the steps that matching
    // them takes, and the ties that come of it. Past it, what the other rules name is tied to everything.
    private const long MaxRuleWork = 20_000_000;

    // Attributes whose values do not name variables: what names and times an element, and the fixed words of HTML.
    private static readonly HashSet<string> s_ignoredAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "class", "data-composition-id", "data-composition-src", "data-composition-variables", "data-start", "data-duration",
        "data-end", "data-track-index", "data-width", "data-height", "data-media-start", "data-playback-start",
        "data-playback-rate", "data-volume", "data-has-audio", "type", "rel", "lang", "dir", "charset", "role",
    };

    private static readonly IReadOnlySet<string> s_nowhere = new HashSet<string>();

    private readonly HashSet<string> _clipIds;
    private readonly Dictionary<string, HashSet<string>> _ties;

    private HtmlVariableUsage(HashSet<string> clipIds, Dictionary<string, HashSet<string>> ties)
    {
        _clipIds = clipIds;
        _ties = ties;
    }

    /// <summary>A page that nothing is known of, whose variables are all shown.</summary>
    public static HtmlVariableUsage None { get; } = new([Page], []);

    /// <summary>Reads which clips of <paramref name="html"/> each of <paramref name="variableIds"/> is tied to.</summary>
    public static HtmlVariableUsage Read(string html, IEnumerable<string> variableIds)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(variableIds);
        var ids = new HashSet<string>(variableIds.Where(id => !string.IsNullOrEmpty(id)), StringComparer.Ordinal);
        if (ids.Count == 0)
        {
            return None;
        }

        try
        {
            var reader = new Reader(HtmlDocument.Parse(html), ids);
            reader.Read();
            return new HtmlVariableUsage(reader.ClipIds, reader.Ties);
        }
        catch (RegexMatchTimeoutException)
        {
            // Nothing is folded away for a page that odd.
            return None;
        }
    }

    /// <summary>The clip ids that the variable is tied to, the empty one for the page's own element; none when nothing ties it.</summary>
    public IReadOnlySet<string> ClipsOf(string variableId) => _ties.TryGetValue(variableId, out HashSet<string>? clips) ? clips : s_nowhere;

    /// <summary>
    /// Whether the variable is tied to something and not to the clip, so that only other clips use it. A clip that the page does not
    /// have keeps every variable.
    /// </summary>
    public bool IsOnlyForOtherClips(string variableId, string clipId)
        => _clipIds.Contains(clipId) && _ties.TryGetValue(variableId, out HashSet<string>? clips) && !clips.Contains(clipId);

    [GeneratedRegex(@"var\(\s*--(?<id>[^\s,()]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex ReferencePattern();

    [GeneratedRegex(@"(?<!\.)\.\s*(?<name>[\p{L}_$][\p{L}\p{Nd}_$]*)", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex MemberPattern();

    // The pattern of const { title } = variables, which names members too.
    [GeneratedRegex(@"\{(?<body>[^{}]*)\}\s*=(?![=>])", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex DestructuringPattern();

    [GeneratedRegex(@"[\p{L}_$][\p{L}\p{Nd}_$]*", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex WordPattern();

    // The at-rules whose blocks hold rules and declarations that apply as those around them do.
    [GeneratedRegex(@"^@(media|supports|container|layer|scope|starting-style|-moz-document)(?![A-Za-z-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex GroupingAtRulePattern();

    // The attribute selectors that the selector matcher does not read: the operators other than =, and the flags.
    [GeneratedRegex("""\[\s*(?<name>[^\]\s~|^$*=]+)\s*(?:[~|^$*]=[^\]]*|=\s*(?:"[^"]*"|'[^']*'|[^\]\s"']+)\s+[is]\s*)\]""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex AttributeConditionPattern();

    [GeneratedRegex(@"\[[^\]]*\]", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex AttributePartPattern();

    // The parts of a compound selector, as the selector matcher reads them.
    [GeneratedRegex(@"#[A-Za-z0-9_\u0080-\uFFFF-]+", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex IdPartPattern();

    [GeneratedRegex(@"\.[A-Za-z0-9_\u0080-\uFFFF-]+", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex ClassPartPattern();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]*", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex NamePartPattern();

    // Splits a script into its code, where members are named, and its strings, each of which names a variable when it is the id.
    // Comments are neither, and the ${} of a template literal is code, so that a selector such as '.title' in a string is not read
    // as a member. read is given each string, and each piece of text of a template literal, with whether it is the whole of one.
    private sealed class ScriptReader(string script, StringBuilder code, Action<string, bool> read)
    {
        // A regular expression is not longer than this.
        private const int MaxRegexLength = 1000;

        // Up to where no " or ' closes a string, so that a long line of unclosed quotes is looked through once.
        private int _unclosedDouble;
        private int _unclosedSingle;

        // Reads from start to the end of the script, or in a ${} to the brace that closes it, and returns where it stopped.
        public int ReadCode(int start, bool inExpression, int templates)
        {
            int braces = 0;
            // The last character of the code that is not space, which tells a regular expression from a division.
            char last = '\0';
            for (int i = start; i < script.Length; i++)
            {
                char c = script[i];
                if (c == '/' && i + 1 < script.Length && script[i + 1] is '/' or '*')
                {
                    i = SkipComment(i);
                    code.Append(' ');
                }
                else if (c == '/' && MayStartRegex(last) && FindRegexEnd(i) is var slash && slash > i)
                {
                    // A quote in a regular expression opens no string.
                    i = slash;
                    code.Append(' ');
                    last = ')';
                }
                else if (c is '"' or '\'' && FindClosingQuote(i) is var close && close > i)
                {
                    read(script[(i + 1)..close], true);
                    i = close;
                    code.Append(' ');
                    last = ')';
                }
                else if (c == '`' && templates < MaxNesting)
                {
                    i = ReadTemplate(i + 1, templates + 1);
                    code.Append(' ');
                    last = ')';
                }
                else if (c == '}' && inExpression && braces == 0)
                {
                    return i;
                }
                else
                {
                    braces += c == '{' ? 1 : c == '}' ? -1 : 0;
                    code.Append(c);
                    last = char.IsWhiteSpace(c) ? last : c;
                }
            }

            return script.Length;
        }

        // At the start, after an operator or an opening bracket, and after a keyword that takes an expression, a / is not a division.
        private bool MayStartRegex(char last)
        {
            if (last == '\0' || "([{};,=:!&|?+-*%<>~^".Contains(last))
            {
                return true;
            }

            if (!char.IsAsciiLetter(last))
            {
                return false;
            }

            int end = code.Length;
            while (end > 0 && char.IsWhiteSpace(code[end - 1]))
            {
                end--;
            }

            int begin = end;
            while (begin > 0 && (char.IsAsciiLetterOrDigit(code[begin - 1]) || code[begin - 1] is '_' or '$' or '.'))
            {
                begin--;
            }

            return code.ToString(begin, end - begin) is "return" or "typeof" or "case" or "delete" or "void" or "throw" or "new"
                or "in" or "of" or "instanceof" or "do" or "else" or "yield" or "await";
        }

        // The / that closes the regular expression that starts at start, or -1 when what follows is none.
        private int FindRegexEnd(int start)
        {
            bool inClass = false;
            for (int i = start + 1; i < script.Length && i - start <= MaxRegexLength && script[i] is not ('\n' or '\r'); i++)
            {
                char c = script[i];
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '/' && !inClass)
                {
                    return i;
                }
                else
                {
                    inClass = c == '[' || (inClass && c != ']');
                }
            }

            return -1;
        }

        // Reads a template literal from after its opening quote and returns where its closing one is.
        private int ReadTemplate(int start, int templates)
        {
            int text = start;
            bool whole = true;
            for (int i = start; i < script.Length; i++)
            {
                char c = script[i];
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '`')
                {
                    read(script[text..i], whole);
                    return i;
                }
                else if (c == '$' && i + 1 < script.Length && script[i + 1] == '{')
                {
                    read(script[text..i], false);
                    whole = false;
                    code.Append(' ');
                    i = ReadCode(i + 2, inExpression: true, templates);
                    text = i + 1;
                }
            }

            return script.Length;
        }

        // The last character of the comment that starts at start.
        private int SkipComment(int start)
        {
            if (script[start + 1] == '/')
            {
                int newLine = script.AsSpan(start).IndexOfAny('\n', '\r');
                return newLine < 0 ? script.Length - 1 : start + newLine;
            }

            int close = script.IndexOf("*/", start + 2, StringComparison.Ordinal);
            return close < 0 ? script.Length - 1 : close + 1;
        }

        // Where the string that starts at start is closed, or -1 when it is not on its line.
        private int FindClosingQuote(int start)
        {
            char quote = script[start];
            ref int unclosed = ref quote == '"' ? ref _unclosedDouble : ref _unclosedSingle;
            if (start < unclosed)
            {
                return -1;
            }

            int i = start + 1;
            for (; i < script.Length && script[i] is not ('\n' or '\r'); i++)
            {
                if (script[i] == '\\')
                {
                    i++;
                }
                else if (script[i] == quote)
                {
                    return i;
                }
            }

            unclosed = i;
            return -1;
        }
    }

    private sealed class Reader(HtmlDocument document, HashSet<string> ids)
    {
        // The clip id of each element, Page for one outside every clip, and null for what every clip inherits from or may be given.
        private readonly Dictionary<HtmlElement, string?> _clipOf = new(ReferenceEqualityComparer.Instance);

        // The clips of the elements that each selector matched, and the elements by the id, class and name that a selector can ask.
        private readonly Dictionary<string, HashSet<string?>> _matched = new(StringComparer.Ordinal);
        private Dictionary<string, List<HtmlElement>>? _elementsByPart;
        private readonly HtmlStyles.MatchBudget _ruleWork = new(MaxRuleWork);

        public HashSet<string> ClipIds { get; } = new(StringComparer.Ordinal) { Page };

        public Dictionary<string, HashSet<string>> Ties { get; } = new(StringComparer.Ordinal);

        public void Read()
        {
            FindClips();
            foreach (HtmlElement element in document.Elements)
            {
                string? clip = _clipOf[element];
                ReadAttributes(element, clip);
                if (element.Name == "script" && clip is { Length: > 0 })
                {
                    ReadScript(element.InnerText, clip);
                }
                else if (element.Name == "style" && !element.IsInert)
                {
                    ReadBlock(StripComments(element.InnerText), selectors: null, depth: 0);
                }
            }
        }

        // The clips are those of HtmlCompositionReader.
        private void FindClips()
        {
            HtmlElement? root = HtmlCompositionReader.FindRoot(document);
            var clips = new Dictionary<HtmlElement, string>(ReferenceEqualityComparer.Instance);
            var holders = new HashSet<HtmlElement>(ReferenceEqualityComparer.Instance);
            foreach (HtmlElement element in document.Elements)
            {
                if (clips.Count < HtmlCompositionReader.MaxClips
                    && HtmlCompositionReader.IsClipCandidate(element, root)
                    && element.GetValue("id") is { } id
                    && ClipIds.Add(id))
                {
                    clips.Add(element, id);
                    HtmlElement? holder = element.Parent;
                    while (holder != null && holders.Add(holder))
                    {
                        holder = holder.Parent;
                    }
                }
            }

            // An element comes after the one that holds it, so its clip follows from its parent's.
            foreach (HtmlElement element in document.Elements)
            {
                if (clips.TryGetValue(element, out string? clip))
                {
                    _clipOf[element] = clip;
                }
                else if (element.Parent is { } parent && _clipOf[parent] is { Length: > 0 } holding)
                {
                    _clipOf[element] = holding;
                }
                else
                {
                    // What holds clips is inherited by all of them, and a script can put the content of a template into any.
                    _clipOf[element] = holders.Contains(element) || element.Name is "html" or "body" || element.IsInert ? null : Page;
                }
            }
        }

        private void ReadAttributes(HtmlElement element, string? clip)
        {
            foreach (HtmlAttribute attribute in element.Attributes)
            {
                if (!attribute.HasValue || s_ignoredAttributes.Contains(attribute.Name))
                {
                    continue;
                }

                string value = WebUtility.HtmlDecode(document.Text[attribute.ValueStart..attribute.ValueEnd]);
                if (ids.Contains(value) && !attribute.Name.Equals("style", StringComparison.OrdinalIgnoreCase))
                {
                    Tie(value, clip);
                }

                foreach (string id in ReferencedIds(value))
                {
                    Tie(id, clip);
                }
            }
        }

        // A var() is looked for in the strings alone: a script has none elsewhere, but for what is commented out.
        private void ReadScript(string script, string clip)
        {
            var code = new StringBuilder(script.Length);
            new ScriptReader(script, code, (text, whole) =>
                {
                    foreach (string id in ReferencedIds(text))
                    {
                        Tie(id, clip);
                    }

                    if (whole)
                    {
                        TieNamed(text.StartsWith("--", StringComparison.Ordinal) ? text[2..] : text, clip);
                    }
                })
                .ReadCode(0, inExpression: false, templates: 0);
            string rest = code.ToString();

            foreach (Match member in MemberPattern().Matches(rest))
            {
                TieNamed(member.Groups["name"].Value, clip);
            }

            foreach (Match destructured in DestructuringPattern().Matches(rest))
            {
                foreach (Match word in WordPattern().Matches(destructured.Groups["body"].Value))
                {
                    TieNamed(word.Value, clip);
                }
            }
        }

        // The statements of a style sheet or of the body of a rule. What a declaration refers to is for the elements of the selectors
        // around it, and a block is a rule, a rule nested in this one, or an at-rule.
        private void ReadBlock(string css, IReadOnlyList<string>? selectors, int depth)
        {
            var referenced = new HashSet<string>(StringComparer.Ordinal);
            int start = 0;
            while (start < css.Length)
            {
                int end = FindStatementEnd(css, start);
                if (end < css.Length && css[end] == '{')
                {
                    int close = HtmlStyles.FindBlockEnd(css, end);
                    string body = css[(end + 1)..(close > end && css[close] == '}' ? close : css.Length)];
                    ReadRule(css[start..end].Trim(), body, selectors, depth);
                    start = close + 1;
                }
                else
                {
                    referenced.UnionWith(ReferencedIds(css[start..end]));
                    start = end + 1;
                }
            }

            if (selectors != null && referenced.Count > 0)
            {
                string[] named = [.. referenced];
                foreach (string selector in selectors)
                {
                    TieMatches(selector, named);
                }
            }
        }

        private void ReadRule(string prelude, string body, IReadOnlyList<string>? parents, int depth)
        {
            bool atRule = prelude.StartsWith('@');
            bool followed = depth < MaxNesting && (!atRule || GroupingAtRulePattern().IsMatch(prelude));
            IReadOnlyList<string>? selectors = !followed ? null
                : atRule ? parents
                : Nest(parents, [.. HtmlStyles.SplitSelectorList(prelude)]);
            if (!followed || (!atRule && selectors is null))
            {
                // Which elements a keyframe or the like is for is not said here.
                foreach (string id in ReferencedIds(body))
                {
                    Tie(id, clip: null);
                }

                return;
            }

            ReadBlock(body, selectors, depth + 1);
        }

        private void TieMatches(string selectorText, string[] named)
        {
            // Reading the selector and tying what it names are work as well, and are done again for each block of the same rule.
            _ruleWork.Spent += 1 + (selectorText.Length >> 4);
            HashSet<string?>? clips = !_ruleWork.IsSpent && Loosen(selectorText) is { } loose
                ? ClipsMatching(loose.Selector, loose.Subject)
                : null;
            _ruleWork.Spent += (long)named.Length * (clips?.Count ?? 0);
            // A rule that matches nothing in the file may be for what a script makes, as one that is not read may be for anything.
            if (clips is not { Count: > 0 } || _ruleWork.IsSpent)
            {
                clips = [null];
            }

            foreach (string id in named)
            {
                foreach (string? clip in clips)
                {
                    Tie(id, clip);
                }
            }
        }

        // The clips of the elements that the selector matches, or null for a selector with a part that is not read.
        private HashSet<string?>? ClipsMatching(string selector, string subject)
        {
            if (_matched.TryGetValue(selector, out HashSet<string?>? clips))
            {
                return clips;
            }

            if (HtmlStyles.ReadSelector(selector) is not { } matches)
            {
                return null;
            }

            clips = [];
            foreach (HtmlElement element in Candidates(subject))
            {
                _ruleWork.Spent++;
                string? clip = _clipOf[element];
                bool matched = !clips.Contains(clip) && matches(element, _ruleWork);
                // What is found once the budget is spent is not all there is.
                if (_ruleWork.IsSpent)
                {
                    return null;
                }

                if (!matched)
                {
                    continue;
                }

                clips.Add(clip);
                // Null is every clip, and there is nothing to add once each has matched.
                if (clip is null || clips.Count == ClipIds.Count)
                {
                    break;
                }
            }

            _matched.Add(selector, clips);
            return clips;
        }

        // The elements that have what the last part of a selector asks of them: its id, or else its class, or else its name.
        private IReadOnlyList<HtmlElement> Candidates(string subject)
        {
            string bare = AttributePartPattern().Replace(subject, string.Empty);
            Match id = IdPartPattern().Match(bare);
            Match @class = ClassPartPattern().Match(bare);
            Match name = NamePartPattern().Match(bare);
            string? part = id.Success ? id.Value : @class.Success ? @class.Value : name.Success ? name.Value.ToLowerInvariant() : null;
            if (part is null)
            {
                return document.Elements;
            }

            _elementsByPart ??= IndexElements();
            return _elementsByPart.TryGetValue(part, out List<HtmlElement>? elements) ? elements : [];
        }

        // By "#id", ".class" and name, as a selector writes them.
        private Dictionary<string, List<HtmlElement>> IndexElements()
        {
            var index = new Dictionary<string, List<HtmlElement>>(StringComparer.Ordinal);
            foreach (HtmlElement element in document.Elements)
            {
                Add(element.Name, element);
                if (element.GetValue("id") is { Length: > 0 } id)
                {
                    Add($"#{id}", element);
                }

                if (element.GetValue("class") is { } classes)
                {
                    foreach (string name in classes.Split([' ', '\t', '\r', '\n', '\f'], StringSplitOptions.RemoveEmptyEntries).Distinct())
                    {
                        Add($".{name}", element);
                    }
                }
            }

            return index;

            void Add(string part, HtmlElement element)
            {
                if (!index.TryGetValue(part, out List<HtmlElement>? elements))
                {
                    index.Add(part, elements = []);
                }

                elements.Add(element);
            }
        }

        private IEnumerable<string> ReferencedIds(string text)
        {
            if (!text.Contains("var(", StringComparison.OrdinalIgnoreCase))
            {
                yield break;
            }

            foreach (Match match in ReferencePattern().Matches(text))
            {
                string id = match.Groups["id"].Value;
                if (ids.Contains(id))
                {
                    yield return id;
                }
            }
        }

        private void TieNamed(string name, string clip)
        {
            if (ids.Contains(name))
            {
                Tie(name, clip);
            }
        }

        // A null clip is every clip and the page.
        private void Tie(string id, string? clip)
        {
            if (!Ties.TryGetValue(id, out HashSet<string>? clips))
            {
                Ties[id] = clips = new HashSet<string>(StringComparer.Ordinal);
            }

            if (clip is null)
            {
                if (clips.Count < ClipIds.Count)
                {
                    clips.UnionWith(ClipIds);
                }
            }
            else
            {
                clips.Add(clip);
            }
        }

        // The selectors of a rule in rules of the parents, or null when they are more or longer than are read.
        private List<string>? Nest(IReadOnlyList<string>? parents, List<string> selectors)
        {
            if (parents is null)
            {
                return selectors.Count <= MaxSelectors && selectors.TrueForAll(selector => selector.Length <= MaxSelectorLength)
                    ? selectors
                    : null;
            }

            var nested = new List<string>();
            foreach (string parent in parents)
            {
                foreach (string selector in selectors)
                {
                    // The length is worked out before the text is made: each & takes the whole parent, so nesting multiplies it.
                    int ampersands = selector.AsSpan().Count('&');
                    long length = ampersands == 0
                        ? parent.Length + 1L + selector.Length
                        : selector.Length + (ampersands * (parent.Length - 1L));
                    _ruleWork.Spent += length;
                    if (nested.Count == MaxSelectors || length > MaxSelectorLength || _ruleWork.IsSpent)
                    {
                        return null;
                    }

                    nested.Add(ampersands == 0 ? $"{parent} {selector}" : selector.Replace("&", parent));
                }
            }

            return nested;
        }

        // The style sheet without its comments. A /* in a string, as in content: "/*", opens none.
        private static string StripComments(string css)
        {
            var stripped = new StringBuilder(css.Length);
            char quote = '\0';
            for (int i = 0; i < css.Length; i++)
            {
                char c = css[i];
                if (c == '\\' && i + 1 < css.Length)
                {
                    stripped.Append(c).Append(css[++i]);
                    continue;
                }

                if (quote != '\0')
                {
                    // A string that is not closed on its line ends there.
                    quote = c == quote || c is '\n' or '\r' ? '\0' : quote;
                }
                else if (c is '"' or '\'')
                {
                    quote = c;
                }
                else if (c == '/' && i + 1 < css.Length && css[i + 1] == '*')
                {
                    int end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? css.Length : end + 1;
                    stripped.Append(' ');
                    continue;
                }

                stripped.Append(c);
            }

            return stripped.ToString();
        }

        // The ';' or '{' that ends what starts at from, outside quotes and parentheses; the length of the text when there is none.
        private static int FindStatementEnd(string css, int from)
        {
            int parentheses = 0;
            char quote = '\0';
            for (int i = from; i < css.Length; i++)
            {
                char c = css[i];
                if (c == '\\')
                {
                    i++;
                }
                else if (quote != '\0')
                {
                    quote = c == quote ? '\0' : quote;
                }
                else if (c is '"' or '\'')
                {
                    quote = c;
                }
                else if (c == '(')
                {
                    parentheses++;
                }
                else if (c == ')' && parentheses > 0)
                {
                    parentheses--;
                }
                else if (parentheses == 0 && c is ';' or '{')
                {
                    return i;
                }
            }

            return css.Length;
        }

        // The selector without what the selector matcher does not read, which can only widen what it matches: pseudo-classes and
        // pseudo-elements, the siblings in front of it, the operators of attribute selectors, and what it asks of html and body,
        // which hold everything. Its last part comes with it. Null when it is for html or body itself, which every clip inherits
        // from, or is not read at all.
        private static (string Selector, string Subject)? Loosen(string selector)
        {
            if (selector.Contains('\\'))
            {
                return null;
            }

            string text = AttributeConditionPattern().Replace(selector, "[${name}]");
            var compounds = new List<(char Combinator, string Compound, bool HoldsAll)>();
            var compound = new StringBuilder();
            char combinator = ' ';
            char quote = '\0';
            int depth = 0;
            bool present = false;
            bool root = false;
            for (int i = 0; i <= text.Length; i++)
            {
                char c = i < text.Length ? text[i] : ' ';
                if (quote != '\0' && i < text.Length)
                {
                    compound.Append(c);
                    quote = c == quote ? '\0' : quote;
                    continue;
                }

                if (depth == 0 && c == ':')
                {
                    // A pseudo-class or a pseudo-element, with its argument.
                    int name = i;
                    while (name < text.Length && text[name] == ':')
                    {
                        name++;
                    }

                    int end = name;
                    while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] == '-'))
                    {
                        end++;
                    }

                    root |= text[name..end].Equals("root", StringComparison.OrdinalIgnoreCase);
                    i = SkipArgument(text, end) - 1;
                    present = true;
                    continue;
                }

                if (depth == 0 && (char.IsWhiteSpace(c) || c is '>' or '+' or '~'))
                {
                    if (present)
                    {
                        string read = compound.Length == 0 ? "*" : compound.ToString();
                        compounds.Add((combinator, read, root || IsHtmlOrBody(read)));
                        compound.Clear();
                        combinator = ' ';
                        present = false;
                        root = false;
                    }

                    if (c is '>' or '+' or '~')
                    {
                        combinator = c;
                    }

                    continue;
                }

                quote = c is '"' or '\'' ? c : quote;
                depth += c is '[' or '(' ? 1 : c is ']' or ')' ? -1 : 0;
                compound.Append(c);
                present = true;
            }

            if (compounds.Count == 0 || compounds[^1].HoldsAll)
            {
                return null;
            }

            // What is in front of a sibling combinator is not asked for.
            int from = Math.Max(0, compounds.FindLastIndex(c => c.Combinator is '+' or '~'));
            var loose = new StringBuilder();
            foreach ((char joinedBy, string read, bool holdsAll) in compounds.Skip(from))
            {
                if (holdsAll)
                {
                    continue;
                }

                if (loose.Length > 0)
                {
                    loose.Append(joinedBy == '>' ? " > " : " ");
                }

                loose.Append(read);
            }

            return (loose.ToString(), compounds[^1].Compound);
        }

        private static bool IsHtmlOrBody(string compound)
        {
            int end = 0;
            while (end < compound.Length && (char.IsAsciiLetterOrDigit(compound[end]) || compound[end] is '-' or '_'))
            {
                end++;
            }

            ReadOnlySpan<char> type = compound.AsSpan(0, end);
            return type.Equals("html", StringComparison.OrdinalIgnoreCase) || type.Equals("body", StringComparison.OrdinalIgnoreCase);
        }

        // The end of the parenthesized argument that starts at from, or from itself when there is none.
        private static int SkipArgument(string text, int from)
        {
            if (from >= text.Length || text[from] != '(')
            {
                return from;
            }

            int depth = 0;
            for (int i = from; i < text.Length; i++)
            {
                if (text[i] == '(')
                {
                    depth++;
                }
                else if (text[i] == ')' && --depth == 0)
                {
                    return i + 1;
                }
            }

            return text.Length;
        }
    }
}
