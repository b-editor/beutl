using System.Net;

namespace Beutl.Editor.Html;

/// <summary>One attribute of a start tag, with the places in the text that a patch has to know.</summary>
internal sealed class HtmlAttribute
{
    /// <summary>The name as it is written.</summary>
    public required string Name { get; init; }

    public required int NameStart { get; init; }

    public required int NameEnd { get; init; }

    /// <summary>
    /// Where the text of the value starts, inside its quotes when it has them; -1 when the attribute has no <c>=</c>.
    /// </summary>
    public int ValueStart { get; init; } = -1;

    /// <summary>Where the text of the value ends, before its closing quote.</summary>
    public int ValueEnd { get; init; } = -1;

    /// <summary>The quote around the value, or <c>\0</c> when it has none.</summary>
    public char Quote { get; init; }

    /// <summary>The end of the attribute, after its closing quote.</summary>
    public required int End { get; init; }

    public bool HasValue => ValueStart >= 0;
}

/// <summary>An element, with the places of its tags in the text it was read from.</summary>
internal sealed class HtmlElement
{
    internal HtmlElement(HtmlDocument document)
    {
        Document = document;
    }

    public HtmlDocument Document { get; }

    /// <summary>The tag name in lower case.</summary>
    public required string Name { get; init; }

    /// <summary>The place of the <c>&lt;</c> of the start tag.</summary>
    public required int Start { get; init; }

    /// <summary>The place just after the name in the start tag, where a new attribute goes in front of the others.</summary>
    public required int NameEnd { get; init; }

    /// <summary>The place just after the <c>&gt;</c> of the start tag.</summary>
    public int StartTagEnd { get; internal set; }

    /// <summary>The place of the <c>&lt;</c> of the end tag, or -1 when the element has none.</summary>
    public int EndTagStart { get; internal set; } = -1;

    /// <summary>The place just after the element, with its end tag.</summary>
    public int End { get; internal set; }

    public HtmlElement? Parent { get; init; }

    public required int Order { get; init; }

    public List<HtmlElement> Children { get; } = [];

    public List<HtmlAttribute> Attributes { get; } = [];

    /// <summary>Whether the element is inside a <c>template</c>, whose content is not part of the page.</summary>
    public bool IsInert
    {
        get
        {
            for (HtmlElement? current = Parent; current != null; current = current.Parent)
            {
                if (current.Name == "template")
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>The first attribute with that name, as a browser reads a tag that repeats one.</summary>
    public HtmlAttribute? Find(string name)
    {
        foreach (HtmlAttribute attribute in Attributes)
        {
            if (string.Equals(attribute.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return attribute;
            }
        }

        return null;
    }

    public bool Has(string name) => Find(name) is not null;

    /// <summary>The decoded value of an attribute; empty for one that has none, and null when there is no such attribute.</summary>
    public string? GetValue(string name) =>
        Find(name) is { } attribute
            ? attribute.HasValue
                ? WebUtility.HtmlDecode(
                    Document.Text.Substring(attribute.ValueStart, attribute.ValueEnd - attribute.ValueStart)
                )
                : string.Empty
            : null;

    /// <summary>The text between the start tag and the end tag.</summary>
    public string InnerText =>
        EndTagStart >= StartTagEnd ? Document.Text.Substring(StartTagEnd, EndTagStart - StartTagEnd) : string.Empty;
}

/// <summary>
/// The tags of an HTML text, read for where they are and not for what a browser makes of them: an agent's edit changes
/// some attribute and leaves every other byte of the file as it is, so what is read has to say which bytes those are.
/// </summary>
/// <remarks>
/// Comments, raw-text elements (<c>script</c>, <c>style</c>, <c>textarea</c>, <c>title</c> and the like), doctypes and
/// CDATA are stepped over, void elements and the self-closing tags of SVG and MathML end where they start, and an end
/// tag closes the nearest open element of its name. That is all that the readers of a composition ask of it.
/// </remarks>
internal sealed class HtmlDocument
{
    private static readonly HashSet<string> s_voidElements = new(StringComparer.Ordinal)
    {
        "area",
        "base",
        "br",
        "col",
        "embed",
        "hr",
        "img",
        "input",
        "link",
        "meta",
        "param",
        "source",
        "track",
        "wbr",
    };

    private static readonly HashSet<string> s_rawTextElements = new(StringComparer.Ordinal)
    {
        "script",
        "style",
        "textarea",
        "title",
        "xmp",
        "noembed",
        "noframes",
        "iframe",
        "noscript",
    };

    // The deepest nesting that is followed.
    private const int MaxOpenElements = 1024;

    private readonly List<HtmlElement> _elements = [];

    private HtmlDocument(string text)
    {
        Text = text;
    }

    public string Text { get; }

    /// <summary>Every element in the order its start tag appears.</summary>
    public IReadOnlyList<HtmlElement> Elements => _elements;

    /// <summary>The elements that no other element holds.</summary>
    public List<HtmlElement> Roots { get; } = [];

    public static HtmlDocument Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var document = new HtmlDocument(text);
        document.Read();
        return document;
    }

    public HtmlElement? FindFirst(Func<HtmlElement, bool> predicate)
    {
        foreach (HtmlElement element in _elements)
        {
            if (predicate(element))
            {
                return element;
            }
        }

        return null;
    }

    private void Read()
    {
        string text = Text;
        int n = text.Length;
        var open = new List<HtmlElement>();
        int i = 0;
        while (i < n)
        {
            int lt = text.IndexOf('<', i);
            if (lt < 0)
            {
                break;
            }

            i = lt;
            if (StartsWith(text, i, "<!--"))
            {
                int end = text.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = end < 0 ? n : end + 3;
                continue;
            }

            if (StartsWith(text, i, "<![CDATA["))
            {
                int end = text.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                i = end < 0 ? n : end + 3;
                continue;
            }

            if (i + 1 < n && (text[i + 1] == '!' || text[i + 1] == '?'))
            {
                int end = text.IndexOf('>', i + 2);
                i = end < 0 ? n : end + 1;
                continue;
            }

            if (i + 1 < n && text[i + 1] == '/')
            {
                i = ReadEndTag(text, i, open);
                continue;
            }

            if (i + 1 < n && IsNameStart(text[i + 1]))
            {
                i = ReadStartTag(text, i, open);
                continue;
            }

            i++;
        }

        // What is still open at the end of the text ends there.
        foreach (HtmlElement element in open)
        {
            element.End = n;
        }
    }

    private int ReadEndTag(string text, int start, List<HtmlElement> open)
    {
        int n = text.Length;
        int nameStart = start + 2;
        int p = nameStart;
        while (p < n && IsNameChar(text[p]))
        {
            p++;
        }

        if (p == nameStart)
        {
            return start + 1;
        }

        string name = text.Substring(nameStart, p - nameStart).ToLowerInvariant();
        int gt = text.IndexOf('>', p);
        int tagEnd = gt < 0 ? n : gt + 1;
        for (int s = open.Count - 1; s >= 0; s--)
        {
            if (open[s].Name != name)
            {
                continue;
            }

            // What was left open inside it ends where this tag starts.
            for (int k = open.Count - 1; k > s; k--)
            {
                open[k].End = start;
            }

            open[s].EndTagStart = start;
            open[s].End = tagEnd;
            open.RemoveRange(s, open.Count - s);
            break;
        }

        return tagEnd;
    }

    private int ReadStartTag(string text, int start, List<HtmlElement> open)
    {
        int n = text.Length;
        int nameStart = start + 1;
        int p = nameStart;
        while (p < n && IsNameChar(text[p]))
        {
            p++;
        }

        string name = text.Substring(nameStart, p - nameStart).ToLowerInvariant();
        HtmlElement? parent = open.Count > 0 ? open[^1] : null;
        var element = new HtmlElement(this)
        {
            Name = name,
            Start = start,
            NameEnd = p,
            Parent = parent,
            Order = _elements.Count,
        };

        bool selfClosed = false;
        while (true)
        {
            while (p < n && (char.IsWhiteSpace(text[p]) || text[p] == '/'))
            {
                if (text[p] == '/' && p + 1 < n && text[p + 1] == '>')
                {
                    selfClosed = true;
                    p++;
                    break;
                }

                p++;
            }

            if (p >= n)
            {
                break;
            }

            if (text[p] == '>')
            {
                p++;
                break;
            }

            if (text[p] == '/')
            {
                // The '/' of "/>" was seen above; a stray one is skipped.
                p++;
                continue;
            }

            p = ReadAttribute(text, p, element);
        }

        element.StartTagEnd = p;
        element.End = p;
        _elements.Add(element);
        if (parent is null)
        {
            Roots.Add(element);
        }
        else
        {
            parent.Children.Add(element);
        }

        bool foreign = name is "svg" or "math" || IsInForeignContent(parent);
        if (s_voidElements.Contains(name) || (selfClosed && foreign))
        {
            return p;
        }

        if (s_rawTextElements.Contains(name))
        {
            int close = FindEndTag(text, p, name);
            if (close < 0)
            {
                element.End = n;
                return n;
            }

            int gt = text.IndexOf('>', close);
            element.EndTagStart = close;
            element.End = gt < 0 ? n : gt + 1;
            return element.End;
        }

        // Past a depth that no page has, an element is not left open: an end tag looks through what is open for its own, and a file of
        // a hundred thousand tags that never close would make that a hundred thousand times as long for each of them.
        if (open.Count < MaxOpenElements)
        {
            open.Add(element);
        }

        return p;
    }

    private static bool IsInForeignContent(HtmlElement? element)
    {
        for (HtmlElement? current = element; current != null; current = current.Parent)
        {
            if (current.Name is "svg" or "math")
            {
                return true;
            }
        }

        return false;
    }

    private static int FindEndTag(string text, int from, string name)
    {
        int index = from;
        while (true)
        {
            index = text.IndexOf("</", index, StringComparison.Ordinal);
            if (index < 0)
            {
                return -1;
            }

            if (
                string.Compare(text, index + 2, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0
                && (index + 2 + name.Length >= text.Length || !IsNameChar(text[index + 2 + name.Length]))
            )
            {
                return index;
            }

            index += 2;
        }
    }

    private static int ReadAttribute(string text, int start, HtmlElement element)
    {
        int n = text.Length;
        int p = start;
        while (
            p < n
            && !char.IsWhiteSpace(text[p])
            && text[p] != '='
            && text[p] != '>'
            && !(text[p] == '/' && p + 1 < n && text[p + 1] == '>')
        )
        {
            p++;
        }

        if (p == start)
        {
            // A '=' with no name in front of it: skip it so the loop moves on.
            return start + 1;
        }

        string name = text.Substring(start, p - start);
        int nameEnd = p;
        int afterName = p;
        while (afterName < n && char.IsWhiteSpace(text[afterName]))
        {
            afterName++;
        }

        if (afterName >= n || text[afterName] != '=')
        {
            element.Attributes.Add(
                new HtmlAttribute
                {
                    Name = name,
                    NameStart = start,
                    NameEnd = nameEnd,
                    End = nameEnd,
                }
            );
            return nameEnd;
        }

        p = afterName + 1;
        while (p < n && char.IsWhiteSpace(text[p]))
        {
            p++;
        }

        if (p >= n)
        {
            element.Attributes.Add(
                new HtmlAttribute
                {
                    Name = name,
                    NameStart = start,
                    NameEnd = nameEnd,
                    ValueStart = n,
                    ValueEnd = n,
                    End = n,
                }
            );
            return n;
        }

        char quote = text[p];
        if (quote is '"' or '\'')
        {
            int valueStart = p + 1;
            int close = text.IndexOf(quote, valueStart);
            int valueEnd = close < 0 ? n : close;
            int end = close < 0 ? n : close + 1;
            element.Attributes.Add(
                new HtmlAttribute
                {
                    Name = name,
                    NameStart = start,
                    NameEnd = nameEnd,
                    ValueStart = valueStart,
                    ValueEnd = valueEnd,
                    Quote = quote,
                    End = end,
                }
            );
            return end;
        }

        int unquotedStart = p;
        while (p < n && !char.IsWhiteSpace(text[p]) && text[p] != '>')
        {
            p++;
        }

        element.Attributes.Add(
            new HtmlAttribute
            {
                Name = name,
                NameStart = start,
                NameEnd = nameEnd,
                ValueStart = unquotedStart,
                ValueEnd = p,
                End = p,
            }
        );
        return p;
    }

    private static bool StartsWith(string text, int index, string prefix) =>
        string.CompareOrdinal(text, index, prefix, 0, prefix.Length) == 0;

    private static bool IsNameStart(char c) => char.IsAsciiLetter(c);

    private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.';
}
