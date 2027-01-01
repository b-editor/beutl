using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services.Captions;
using Beutl.Serialization;
using Reactive.Bindings;

namespace Beutl.Editor.Components.CaptionTemplates;

// Feeds the library item picker with the templates that captions are made from. first comes before the others and is what
// Enter takes.
internal sealed class CaptionTemplatePickerViewModel : SearchablePickerViewModel<string>, ILibraryItemPickerViewModel, IDisposable
{
    internal const string PinnedItemsKey = "CaptionTemplates.PinnedItems";

    private readonly CaptionTemplate _first;
    private readonly CaptionTemplateThumbnail[] _thumbnails;
    private readonly CancellationTokenSource _closed = new();

    public CaptionTemplatePickerViewModel(
        IReadOnlyList<CaptionTemplate> templates, CaptionTemplate first, SceneRenderServices renderServices)
        : base(PinnedItemsKey, TimeSpan.Zero)
    {
        _first = first;
        ShowTiles.Value = Preferences.Default.Get(SelectLibraryItemDialogViewModel.ShowTilesKey, true);
        ShowTiles.Skip(1).Subscribe(value => Preferences.Default.Set(SelectLibraryItemDialogViewModel.ShowTilesKey, value));
        _thumbnails = [.. templates.Select(template => new CaptionTemplateThumbnail(template, renderServices, _closed.Token))];
        SetEntries(templates.Zip(_thumbnails, static (template, thumbnail) => new SearchablePickerEntry<string>(
            template, template.Descriptor.Name, template.Descriptor.Id.Value, template.Descriptor.Name)
        {
            Thumbnail = thumbnail,
        }));
        SelectedItem.Value = Items[0];
    }

    public bool HasSections => false;

    public ReactiveProperty<bool> ShowAll { get; } = new();

    public bool CanShowAll => false;

    public bool HasReferencesTab => false;

    public bool ShowsOnlyReferences => false;

    public ReactiveCollection<PinnableLibraryItem> ReferenceItems { get; } = [];

    public bool HasPictures => true;

    public bool HasThumbnails => true;

    public ReactiveProperty<bool> ShowTiles { get; } = new();

    public ReactiveProperty<bool> IsBusy { get; } = new();

    protected override object? FirstValue => _first;

    public void Dispose()
    {
        _closed.Cancel();
        foreach (CaptionTemplateThumbnail thumbnail in _thumbnails)
            thumbnail.Dispose();
    }

    protected override Func<string, int?>? Search(string searchText)
    {
        SearchWords words = SearchWords.Parse(searchText);
        return words.IsEmpty ? null : name => words.Match(name) ? 0 : null;
    }
}
