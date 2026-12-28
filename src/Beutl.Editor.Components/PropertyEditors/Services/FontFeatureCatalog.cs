using System.Collections.Immutable;
using System.Globalization;
using Beutl.Media;

namespace Beutl.Editor.Components.PropertyEditors.Services;

// A choice that OpenType features make. The first of its tags names it, and Excludes are those that cannot be on beside it.
internal sealed record FontFeatureChoice(
    string Tag, string Name, string Description, bool IsOnByDefault = false, params string[] Excludes);

internal sealed record FontFeatureGroup(string Name, IReadOnlyList<FontFeatureChoice> Choices);

// The names of the OpenType features, in the groups that people look for them in.
internal static class FontFeatureCatalog
{
    private static readonly string[] s_kanjiForms = ["trad", "expt", "nlck", "jp78", "jp83", "jp90", "jp04"];
    private static readonly string[] s_widths = ["fwid", "hwid", "pwid", "halt", "palt"];

    // For a text whose font is not known: every feature that has a name here.
    public static ImmutableArray<FontFeatureInfo> Known
        => [.. CreateAll().SelectMany(group => group.Choices).Select(choice => new FontFeatureInfo(choice.Tag, null))];

    // The groups of what the font has, and of what is set although the font lacks it, so that it can be taken away.
    public static IReadOnlyList<FontFeatureGroup> CreateGroups(ImmutableArray<FontFeatureInfo> features, FontFeatures set)
    {
        // What a font has for a column comes with the one for a row.
        HashSet<string> tags = [.. features.Select(feature => feature.Tag)];
        foreach ((string column, string row) in (ReadOnlySpan<(string, string)>)[("vpal", "palt"), ("vhal", "halt"), ("vkrn", "kern"), ("vkna", "hkna")])
        {
            if (tags.Remove(column)) tags.Add(row);
        }
        tags.UnionWith(set.Items.Select(item => item.Tag));

        var groups = new List<FontFeatureGroup>();
        foreach (FontFeatureGroup group in CreateAll())
            Add(group.Name, group.Choices.Where(choice => tags.Remove(choice.Tag)));

        ILookup<string, string?> names = features.ToLookup(feature => feature.Tag, feature => feature.Name);
        Add(GraphicsStrings.FontFeatureGroup_StylisticSets, TakeNumbered("ss", GraphicsStrings.FontFeature_StylisticSetFormat));
        Add(GraphicsStrings.FontFeatureGroup_CharacterVariants, TakeNumbered("cv", GraphicsStrings.FontFeature_CharacterVariantFormat));
        // A feature that is a font's own says nothing to people, but one that is set is not kept from them.
        Add(GraphicsStrings.FontFeatureGroup_Other,
            tags.Where(tag => set.Find(tag) is not null).Order(StringComparer.Ordinal).Select(tag => new FontFeatureChoice(tag, tag, "")));
        return groups;

        void Add(string name, IEnumerable<FontFeatureChoice> choices)
        {
            FontFeatureChoice[] own = [.. choices];
            if (own.Length > 0) groups.Add(new FontFeatureGroup(name, own));
        }

        // The font can have a name for each, which says more than its number.
        IEnumerable<FontFeatureChoice> TakeNumbered(string prefix, string format)
        {
            foreach (string tag in tags.Where(tag => IsNumbered(tag, prefix)).Order(StringComparer.Ordinal).ToArray())
            {
                tags.Remove(tag);
                string numbered = string.Format(CultureInfo.CurrentCulture, format, int.Parse(tag.AsSpan(2), CultureInfo.InvariantCulture));
                string? own = names[tag].FirstOrDefault(name => name is not null);
                yield return new FontFeatureChoice(tag, own ?? numbered, own is null ? "" : numbered);
            }
        }
    }

    private static bool IsNumbered(string tag, string prefix)
        => tag.StartsWith(prefix, StringComparison.Ordinal) && char.IsAsciiDigit(tag[2]) && char.IsAsciiDigit(tag[3]);

    private static IEnumerable<FontFeatureGroup> CreateAll() =>
    [
        new(GraphicsStrings.FontFeatureGroup_Spacing,
        [
            new("palt", GraphicsStrings.FontFeature_ProportionalMetrics, GraphicsStrings.FontFeature_ProportionalMetrics_Description,
                Excludes: ["halt", "fwid", "hwid", "pwid"]),
            new("halt", GraphicsStrings.FontFeature_HalfWidthPunctuation, GraphicsStrings.FontFeature_HalfWidthPunctuation_Description,
                Excludes: ["palt", "fwid", "hwid", "pwid"]),
            new("kern", GraphicsStrings.FontFeature_Kerning, GraphicsStrings.FontFeature_Kerning_Description, IsOnByDefault: true),
            new("cpsp", GraphicsStrings.FontFeature_CapitalSpacing, GraphicsStrings.FontFeature_CapitalSpacing_Description),
            new("pkna", GraphicsStrings.FontFeature_ProportionalKana, GraphicsStrings.FontFeature_ProportionalKana_Description),
        ]),
        new(GraphicsStrings.FontFeatureGroup_Numbers,
        [
            new("tnum", GraphicsStrings.FontFeature_TabularFigures, GraphicsStrings.FontFeature_TabularFigures_Description, Excludes: ["pnum"]),
            new("pnum", GraphicsStrings.FontFeature_ProportionalFigures, GraphicsStrings.FontFeature_ProportionalFigures_Description, Excludes: ["tnum"]),
            new("lnum", GraphicsStrings.FontFeature_LiningFigures, GraphicsStrings.FontFeature_LiningFigures_Description, Excludes: ["onum"]),
            new("onum", GraphicsStrings.FontFeature_OldStyleFigures, GraphicsStrings.FontFeature_OldStyleFigures_Description, Excludes: ["lnum"]),
            new("zero", GraphicsStrings.FontFeature_SlashedZero, GraphicsStrings.FontFeature_SlashedZero_Description),
            new("frac", GraphicsStrings.FontFeature_Fractions, GraphicsStrings.FontFeature_Fractions_Description),
            new("ordn", GraphicsStrings.FontFeature_Ordinals, GraphicsStrings.FontFeature_Ordinals_Description),
            new("sups", GraphicsStrings.FontFeature_Superscript, GraphicsStrings.FontFeature_Superscript_Description, Excludes: ["subs", "sinf"]),
            new("subs", GraphicsStrings.FontFeature_Subscript, GraphicsStrings.FontFeature_Subscript_Description, Excludes: ["sups", "sinf"]),
            new("sinf", GraphicsStrings.FontFeature_ScientificInferiors, GraphicsStrings.FontFeature_ScientificInferiors_Description,
                Excludes: ["sups", "subs"]),
        ]),
        new(GraphicsStrings.FontFeatureGroup_LetterCase,
        [
            new("smcp", GraphicsStrings.FontFeature_SmallCaps, GraphicsStrings.FontFeature_SmallCaps_Description),
            new("c2sc", GraphicsStrings.FontFeature_CapitalsToSmallCaps, GraphicsStrings.FontFeature_CapitalsToSmallCaps_Description),
            new("case", GraphicsStrings.FontFeature_CaseSensitiveForms, GraphicsStrings.FontFeature_CaseSensitiveForms_Description),
        ]),
        new(GraphicsStrings.FontFeatureGroup_Ligatures,
        [
            new("liga", GraphicsStrings.FontFeature_StandardLigatures, GraphicsStrings.FontFeature_StandardLigatures_Description, IsOnByDefault: true),
            new("dlig", GraphicsStrings.FontFeature_DiscretionaryLigatures, GraphicsStrings.FontFeature_DiscretionaryLigatures_Description),
            new("calt", GraphicsStrings.FontFeature_ContextualAlternates, GraphicsStrings.FontFeature_ContextualAlternates_Description, IsOnByDefault: true),
        ]),
        new(GraphicsStrings.FontFeatureGroup_Forms,
        [
            new("salt", GraphicsStrings.FontFeature_StylisticAlternates, GraphicsStrings.FontFeature_StylisticAlternates_Description),
            new("swsh", GraphicsStrings.FontFeature_Swash, GraphicsStrings.FontFeature_Swash_Description),
            new("titl", GraphicsStrings.FontFeature_Titling, GraphicsStrings.FontFeature_Titling_Description),
            new("hist", GraphicsStrings.FontFeature_HistoricalForms, GraphicsStrings.FontFeature_HistoricalForms_Description),
            new("ital", GraphicsStrings.FontFeature_Italics, GraphicsStrings.FontFeature_Italics_Description),
            new("hkna", GraphicsStrings.FontFeature_KanaForDirection, GraphicsStrings.FontFeature_KanaForDirection_Description),
            new("ruby", GraphicsStrings.FontFeature_RubyForms, GraphicsStrings.FontFeature_RubyForms_Description),
            Width("fwid", GraphicsStrings.FontFeature_FullWidthForms, GraphicsStrings.FontFeature_FullWidthForms_Description),
            Width("hwid", GraphicsStrings.FontFeature_HalfWidthForms, GraphicsStrings.FontFeature_HalfWidthForms_Description),
            Width("pwid", GraphicsStrings.FontFeature_ProportionalForms, GraphicsStrings.FontFeature_ProportionalForms_Description),
            Kanji("trad", GraphicsStrings.FontFeature_TraditionalForms, GraphicsStrings.FontFeature_TraditionalForms_Description),
            Kanji("expt", GraphicsStrings.FontFeature_ExpertForms, GraphicsStrings.FontFeature_ExpertForms_Description),
            Kanji("nlck", GraphicsStrings.FontFeature_NlcForms, GraphicsStrings.FontFeature_NlcForms_Description),
            Kanji("jp78", GraphicsStrings.FontFeature_Jis78Forms, GraphicsStrings.FontFeature_Jis78Forms_Description),
            Kanji("jp83", GraphicsStrings.FontFeature_Jis83Forms, GraphicsStrings.FontFeature_Jis83Forms_Description),
            Kanji("jp90", GraphicsStrings.FontFeature_Jis90Forms, GraphicsStrings.FontFeature_Jis90Forms_Description),
            Kanji("jp04", GraphicsStrings.FontFeature_Jis2004Forms, GraphicsStrings.FontFeature_Jis2004Forms_Description),
        ]),
    ];

    private static FontFeatureChoice Kanji(string tag, string name, string description)
        => new(tag, name, description, Excludes: [.. s_kanjiForms.Where(other => other != tag)]);

    private static FontFeatureChoice Width(string tag, string name, string description)
        => new(tag, name, description, Excludes: [.. s_widths.Where(other => other != tag)]);
}
