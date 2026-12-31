using System.Collections.Specialized;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.ViewModels.Tools;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.ViewModels.Export;

// The markers of the scene as the chapters of the file. Whether there are any is remembered for every scene, and which markers they
// are with the entries of this one.
internal sealed partial class ExportPanelViewModel
{
    private const string ChaptersChoice = "Chapters";
    private const string ChaptersKey = "Export.Chapters";
    // What a video site wants of the list in a description: https://support.google.com/youtube/answer/9884579
    private const int LeastChapters = 3;
    private const double ShortestChapter = 10;

    private static readonly string[] s_typesWithChapters = [".mp4", ".m4v", ".mov", ".m4a"];

    // What the user chose for markers of the scene. The others are chapters when they have a name of the user's.
    private Dictionary<Guid, bool> _chapterMarkers = [];
    private readonly ExportChaptersViewModel _chapters = new();

    // Where the chapters begin, on the strip of the scene.
    public ReactivePropertySlim<IReadOnlyList<ExportRangeMark>> ChapterMarks { get; } = new([]);

    // The ending decides it, which can be typed.
    private bool TakesChapters => Draft.Value?.DestinationFile.Value is { } file
                                  && s_typesWithChapters.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)
                                  && ExportChapter.FindMarkers(Scene, SceneRange).Any();

    private bool HasChapters => Option(ChaptersChoice) == 1 && Choices.Any(choice => choice.Id == ChaptersChoice) && TakesChapters;

    private static int RememberedChapters => Preferences.Default.Get(ChaptersKey, false) ? 1 : 0;

    private void RememberChapters() => Preferences.Default.Set(ChaptersKey, Option(ChaptersChoice) == 1);

    // As they were chosen for the last export of the scene that had any.
    private void RestoreChapterMarkers()
    {
        OutputViewModel? last = _service.Items.Select(item => item.Context).OfType<OutputViewModel>().LastOrDefault(output => output.ChapterMarkers.Value is not null);
        if (last?.ChapterMarkers.Value is { } choices) _chapterMarkers = new Dictionary<Guid, bool>(choices);
    }

    // The scene does not tell of these, as they do not change its picture.
    private IObservable<Unit> FindMarkerChanges() => Observable.Create<Unit>(observer =>
    {
        var followed = new Dictionary<SceneMarker, IDisposable>();
        var collection = (INotifyCollectionChanged)Scene.Markers;
        collection.CollectionChanged += OnChanged;
        Follow();
        return () =>
        {
            collection.CollectionChanged -= OnChanged;
            foreach (IDisposable item in followed.Values) item.Dispose();
        };

        void OnChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            Follow();
            observer.OnNext(Unit.Default);
        }

        void Follow()
        {
            foreach (SceneMarker gone in followed.Keys.Except(Scene.Markers).ToArray())
            {
                followed.Remove(gone, out IDisposable? item);
                item?.Dispose();
            }

            foreach (SceneMarker marker in Scene.Markers.Where(marker => !followed.ContainsKey(marker)))
            {
                followed[marker] = Changes(marker.Time).Merge(Changes(marker.Name)).Merge(Changes(marker.Color))
                    .Subscribe(_ => observer.OnNext(Unit.Default));
            }
        }

        static IObservable<Unit> Changes<T>(IProperty<T> property) => property.GetObservable().Skip(1).Select(_ => Unit.Default);
    });

    private void ShowChapters()
    {
        if (Draft.Value is not { } draft) return;

        bool hasAny = HasChapters;
        draft.ChapterMarkers.Value = hasAny ? new Dictionary<Guid, bool>(_chapterMarkers) : null;
        if (Choices.FirstOrDefault(choice => choice.Id == ChaptersChoice) is { } row) row.IsUsed.Value = TakesChapters;
        _chapters.IsVisible.Value = hasAny;
        if (!hasAny)
        {
            ChapterMarks.Value = [];
            return;
        }

        TimeRange range = ExportedRange;
        SceneMarker[] markers = [.. ExportChapter.FindMarkers(Scene, range)];
        _chapters.Show(
        [
            .. markers.Select(marker => new ExportChapterRow(
                marker.Id.Value, ExportFormat.Length(marker.Time.Value - range.Start), marker.Name.Value.Trim(),
                ExportChapter.IsChosen(marker, _chapterMarkers), ChooseChapter)),
        ]);
        ChapterMarks.Value =
        [
            .. markers.Where((SceneMarker marker) => ExportChapter.IsChosen(marker, _chapterMarkers))
                .Select(marker => new ExportRangeMark(PartOf(marker.Time.Value), marker.Color.Value.ToAvaColor())),
        ];
        _chapters.Notice.Value = Purpose.Value == ExportPurpose.YouTube ? FindChapterNotice(range) : null;
    }

    private void ChooseChapter(Guid marker, bool isChosen)
    {
        _chapterMarkers[marker] = isChosen;
        ShowChapters();
    }

    // What keeps YouTube from reading the list, which it takes as a whole or not at all.
    private ExportNoticeViewModel? FindChapterNotice(TimeRange range)
    {
        ExportChapter[] chapters = ExportChapter.FromMarkers(Scene, range, _chapterMarkers);
        if (chapters.Length == 0) return null;
        // The list has whole seconds.
        if (chapters[0].Start >= 1) return new ExportNoticeViewModel(ExportStrings.Chapters_NoStart, ExportStrings.Chapters_AddStart, AddFirstChapter);
        if (chapters.Length < LeastChapters) return new ExportNoticeViewModel(string.Format(ExportStrings.Chapters_TooFew, LeastChapters));

        double end = range.Duration.ToSeconds();
        for (int i = 0; i < chapters.Length; i++)
        {
            if ((i + 1 < chapters.Length ? chapters[i + 1].Start : end) - chapters[i].Start < ShortestChapter)
                return new ExportNoticeViewModel(string.Format(ExportStrings.Chapters_TooShort, chapters[i].Name, ShortestChapter));
        }

        return null;
    }

    private void AddFirstChapter()
    {
        var marker = new SceneMarker(ExportedRange.Start, ExportStrings.Chapters_First);
        Scene.Markers.Add(marker);
        _editor.GetRequiredService<HistoryManager>().Commit(CommandNames.AddMarker);
        ShowChapters();
    }
}

// Where something begins on the strip of the scene. At is a part of the scene, from 0 to 1.
internal readonly record struct ExportRangeMark(double At, Avalonia.Media.Color Color);

internal sealed class ExportChapterRow(Guid marker, string time, string name, bool isChosen, Action<Guid, bool> choose)
{
    public Guid Marker => marker;

    public string Time => time;

    public string Name => name;

    public bool IsChosen
    {
        get => isChosen;
        set
        {
            if (isChosen == value) return;

            isChosen = value;
            choose(marker, value);
        }
    }

    public bool IsSame(ExportChapterRow other) => (Marker, Time, Name, IsChosen) == (other.Marker, other.Time, other.Name, other.IsChosen);
}

// What lies below the choice of the chapters: the markers to choose from.
internal sealed class ExportChaptersViewModel
{
    public ReactivePropertySlim<bool> IsVisible { get; } = new();

    public CoreList<ExportChapterRow> Rows { get; } = [];

    public ReactivePropertySlim<bool> IsEmpty { get; } = new();

    public ReactivePropertySlim<ExportNoticeViewModel?> Notice { get; } = new();

    // The rows that are as they were stay, so that the list keeps its place and its focus.
    public void Show(IReadOnlyList<ExportChapterRow> rows)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            if (i >= Rows.Count) Rows.Add(rows[i]);
            else if (!Rows[i].IsSame(rows[i])) Rows[i] = rows[i];
        }

        while (Rows.Count > rows.Count) Rows.RemoveAt(Rows.Count - 1);
        IsEmpty.Value = rows.Count == 0;
    }
}
