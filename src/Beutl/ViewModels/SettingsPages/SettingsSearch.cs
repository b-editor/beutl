using System.ComponentModel.DataAnnotations;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels.SettingsPages;

// A page of the settings dialog that can be searched, with its title in the language of the thread.
internal sealed record SettingsSearchTarget(Type Context, Func<string> ReadTitle, Func<object?> GetContext);

// A page on which the search found something, and the rows it found there, the best match first.
internal sealed class SettingsSearchResult(
    object key, string title, Func<object?> getContext, IReadOnlyList<SettingsSearchRow> rows, int score, bool isPageFirst)
{
    // What tells the page from the others: the type of its view model, or the extension whose settings it shows.
    public object Key { get; } = key;

    public string Title { get; } = title;

    public IReadOnlyList<SettingsSearchRow> Rows { get; } = rows;

    public int Score { get; } = score;

    // What Enter opens: null for the page itself, which matches no worse than its rows.
    public SettingsSearchRow? BestRow => isPageFirst ? null : Rows[0];

    // Makes the page ready to show what was found.
    public Action? Prepare { get; init; }

    // The view model to open the page with: the one that is shown, if that is the page.
    public object? GetContext(object? shown) => IsPageOf(shown) ? shown : getContext();

    public bool IsPageOf(object? context) => Key is Extension extension
        ? context is AnExtensionSettingsPageViewModel page && page.Extension == extension
        : context?.GetType() == (Type)Key;
}

// The search of the settings dialog: over the rows in SettingsSearchIndex, and over what is not the same on every PC,
// which is the settings of the extensions, the software in the components page, and the commands of the key map. Each
// is found by its name, its description, its choices, and the title above it, in the language of the app and in English.
// Everything is read anew for each search: software and extensions come and go while the dialog is open, and one that is
// kept here could not be unloaded.
internal sealed class SettingsSearch(SettingsDialogViewModel settings, IReadOnlyList<SettingsSearchTarget> targets)
{
    private static readonly ILogger s_logger = Log.CreateLogger<SettingsSearch>();

    public SettingsSearchResult[] Find(string? text)
    {
        var query = new Query(SearchWords.Fold(text), SearchWords.Parse(text).Words);
        if (query.Words.Length == 0)
            return [];

        // The sort is stable, so pages that match alike stay in the order of the pane.
        return
        [
            .. ReadPages().Concat(ReadExtensions())
                .Select(page => Find(page, query, text))
                .OfType<SettingsSearchResult>()
                .OrderByDescending(result => result.Score),
        ];
    }

    private SettingsSearchResult? Find(IndexedPage page, Query query, string? text)
    {
        int pageScore = page.Texts.Score(query);
        Action? prepare = null;
        if (page.Key is Type type && type == typeof(KeyMapSettingsPageViewModel))
        {
            // The key map has a search of its own, which takes over what is typed here.
            bool hasCommands = settings.KeyMap.HasMatch(text);
            if (hasCommands)
                pageScore = Math.Max(pageScore, IndexedTexts.OtherMatch);
            prepare = () => settings.KeyMap.SearchText.Value = hasCommands ? text?.Trim() : null;
        }

        (SettingsSearchRow Row, int Score)[] rows =
        [
            .. page.Rows
                .Select(row => (row.Row, Score: row.Texts.Score(query, page.Texts)))
                .Where(row => row.Score != IndexedTexts.NoMatch && IsShown(row.Row))
                .OrderByDescending(row => row.Score),
        ];
        int best = rows.Length > 0 ? rows[0].Score : IndexedTexts.NoMatch;
        if (pageScore == IndexedTexts.NoMatch && best == IndexedTexts.NoMatch)
            return null;

        return new SettingsSearchResult(
            page.Key, page.Title, page.GetContext, [.. rows.Select(row => row.Row)], Math.Max(pageScore, best), pageScore >= best)
        {
            Prepare = prepare,
        };
    }

    private bool IsShown(SettingsSearchRow row)
        => !(row.ThisEnvironmentOnly && settings.SettingsSync.IsEditingOtherEnvironment)
           && row.IsShown?.Invoke(settings) != false;

    private IEnumerable<IndexedPage> ReadPages()
    {
        (string Title, SettingsSearchPage Page)[] own = Read();
        (string Title, SettingsSearchPage Page)[] english = CommandPaletteService.ReadEnglish(Read);
        return targets.Zip(own, english).Select(item => new IndexedPage(
            item.First.Context, item.First.GetContext, item.Second.Title, item.Third.Title, item.Second.Page, item.Third.Page));

        (string, SettingsSearchPage)[] Read()
        {
            SettingsSearchPage[] pages = [.. SettingsSearchIndex.Read(), ReadComponents()];
            return
            [
                .. targets.Select(target => (
                    target.ReadTitle(),
                    pages.FirstOrDefault(page => page.Context == target.Context) ?? new SettingsSearchPage(target.Context, []))),
            ];
        }
    }

    private SettingsSearchPage ReadComponents() => new(
        typeof(ComponentsSettingsPageViewModel),
        [
            .. settings.Components.Sections.Value.SelectMany(section => section.Rows
                .Select(row => new SettingsSearchRow(row.Installation.Name) { Section = section.Title })),
        ]);

    // The settings of the extensions are this PC's, and are not shown for another environment.
    private IEnumerable<IndexedPage> ReadExtensions()
        => settings.SettingsSync.IsEditingOtherEnvironment
            ? []
            : settings.ExtensionsPage.Extensions
                .Select(TryReadExtension)
                .OfType<IndexedPage>();

    // An extension whose settings cannot be read is left out. ExtensionGuard would turn it off everywhere else too, which
    // a search must not do.
    private IndexedPage? TryReadExtension(Extension extension)
    {
        try
        {
            return ReadExtension(extension);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogDebug(ex, "The settings of {Extension} could not be searched.", extension.GetType().FullName);
            return null;
        }
    }

    private IndexedPage ReadExtension(Extension extension)
    {
        (string Title, SettingsSearchPage Page) own = Read();
        (string Title, SettingsSearchPage Page) english = CommandPaletteService.ReadEnglish(Read);
        return new IndexedPage(
            extension, () => settings.CreateExtensionSettingsPage(extension), own.Title, english.Title, own.Page, english.Page);

        (string, SettingsSearchPage) Read() => (extension.DisplayName, new SettingsSearchPage(
            typeof(AnExtensionSettingsPageViewModel),
            [
                .. CoreObjectPropertyEditorBuilder.CreateSettingsAdapters(extension.Settings!)
                    .Select(property => new SettingsSearchRow(property.DisplayName, property.Description)
                    {
                        Section = property.GetAttributes().OfType<DisplayAttribute>().FirstOrDefault()?.GetGroupName(),
                    }),
            ]));
    }

    private readonly record struct Query(string Phrase, string[] Words);

    private sealed class IndexedPage(
        object key, Func<object?> getContext, string title, string englishTitle, SettingsSearchPage own, SettingsSearchPage english)
    {
        public object Key { get; } = key;

        public Func<object?> GetContext { get; } = getContext;

        public string Title { get; } = title;

        public IndexedTexts Texts { get; } = new([title, englishTitle], [], [own.Description, english.Description]);

        public (SettingsSearchRow Row, IndexedTexts Texts)[] Rows { get; } =
        [
            .. own.Rows.Zip(english.Rows, (row, englishRow) => (row, new IndexedTexts(
                [row.Title, englishRow.Title],
                [row.Section, englishRow.Section],
                [row.Description, .. row.Choices, englishRow.Description, .. englishRow.Choices]))),
        ];
    }

    // The texts of a page or a row, as the words of a search are compared with them.
    private sealed class IndexedTexts(IEnumerable<string?> titles, IEnumerable<string?> sections, IEnumerable<string?> others)
    {
        public const int NoMatch = -1;
        public const int OtherMatch = 0;
        private const int SectionMatch = 1;
        private const int TitleMatch = 2;
        private const int TitleStartMatch = 3;
        private const int TitleExactMatch = 4;

        private readonly string[] _titles = Fold(titles);
        private readonly string[] _sections = Fold(sections);
        private readonly string[] _others = Fold(others);

        // How well the texts match, higher first. A word can be in the title of the page around a row instead, as in
        // "terminal font", but not every word: that page is a result itself.
        public int Score(Query query, IndexedTexts? around = null)
        {
            if (_titles.Contains(query.Phrase))
                return TitleExactMatch;
            if (Array.Exists(_titles, title => title.StartsWith(query.Phrase, StringComparison.Ordinal)))
                return TitleStartMatch;
            if (Array.TrueForAll(query.Words, word => Has(_titles, word)))
                return TitleMatch;
            if (Array.TrueForAll(query.Words, word => Has(_titles, word) || Has(_sections, word)))
                return SectionMatch;

            bool isOwn = false;
            foreach (string word in query.Words)
            {
                if (Has(_titles, word) || Has(_sections, word) || Has(_others, word))
                    isOwn = true;
                else if (around is null || !Has(around._titles, word))
                    return NoMatch;
            }

            return isOwn ? OtherMatch : NoMatch;
        }

        private static bool Has(string[] texts, string word)
            => Array.Exists(texts, text => text.Contains(word, StringComparison.Ordinal));

        private static string[] Fold(IEnumerable<string?> texts)
            => [.. texts.Select(SearchWords.Fold).Where(text => text.Length > 0).Distinct()];
    }
}
