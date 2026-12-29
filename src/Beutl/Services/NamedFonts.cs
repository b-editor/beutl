using System.Buffers;
using Beutl.Graphics;
using Beutl.Media;

namespace Beutl.Services;

// The fonts that the texts of a project name, as far as this computer has them. The texts can be looked at on several threads.
internal sealed class NamedFonts
{
    private static readonly SearchValues<string> s_textCalls = SearchValues.Create(
        [nameof(CSharpScriptCanvas.FillText), nameof(CSharpScriptCanvas.StrokeText), nameof(CSharpScriptCanvas.MeasureText)], StringComparison.Ordinal);
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _files;
    private readonly SearchValues<string> _families;
    private readonly string _default;
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);

    public NamedFonts(FontManager fonts)
    {
        _files = fonts.GetFontFiles();
        _families = SearchValues.Create([.. _files.Keys.Where(name => name.Length > 0)], StringComparison.Ordinal);
        _default = fonts.DefaultTypeface.FontFamily.Name;
    }

    public IReadOnlySet<string> Names => _names;

    // The files of the fonts, each one once.
    public IEnumerable<string> Files => _names.SelectMany(name => _files[name]).Distinct(StringComparer.Ordinal);

    public IReadOnlyList<string> GetFamilies(string file)
        => [.. _files.Where(family => family.Value.Contains(file)).Select(family => family.Key).Order(StringComparer.Ordinal)];

    // Keeps the fonts that a text of the project names.
    public void Look(string text)
    {
        if (_files.ContainsKey(text)) Add([text]);
        // As in the tags of a text, or in a script.
        else if (text.AsSpan().ContainsAny(_families))
            Add(_files.Keys.Where(family => family.Length > 0 && text.Contains(family, StringComparison.Ordinal)));
        // A script need not name a font for its text.
        if (text.AsSpan().ContainsAny(s_textCalls) && _files.ContainsKey(_default)) Add([_default]);
    }

    private void Add(IEnumerable<string> names)
    {
        lock (_names) _names.UnionWith(names);
    }
}
