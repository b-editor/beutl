using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Operations;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Captions;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Speech;
using Beutl.Speech.Editing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.TranscriptTab.ViewModels;

internal enum TranscriptTabState
{
    // It is not known yet whether there is a text.
    Loading,
    // This computer cannot listen.
    Unavailable,
    // The scene has no element with sound from a file.
    NoSound,
    // Nobody has listened yet.
    Empty,
    Downloading,
    Failed,
    // There is text, or there will be: the words come in while it listens.
    Text,
}

internal enum TranscriptGroup
{
    Fillers,
    Silences,
}

// What is said in the scene, as text that can be selected and cut.
public sealed class TranscriptTabViewModel : IToolContext
{
    internal const string LanguageKey = "Transcript.Language";
    private static readonly ILogger s_logger = Log.CreateLogger<TranscriptTabViewModel>();
    private readonly IEditorContext _editor;
    private readonly Scene _scene;
    private readonly HistoryManager _history;
    private readonly IToolDockHost? _dock;
    private readonly TranscriptionService _service;
    private readonly TranscriptEditor _editing;
    private readonly EditorConfig _configuration;
    private readonly CompositeDisposable _disposables = [];
    private readonly HashSet<TranscriptItem> _selection = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<TranscriptItem> _found = new(ReferenceEqualityComparer.Instance);
    private List<TranscriptItem> _shown = [];
    private List<SubtitleLine> _lines = [];
    // Where a selection with Shift began, and the end that moves.
    private TranscriptItem? _anchor;
    private TranscriptItem? _active;
    private TranscriptItem? _playing;
    private CancellationTokenSource? _running;
    private bool _isRefreshPending;
    private bool _isLoading;
    private bool _isListeningAgain;
    private bool _listensOnceLoaded;
    // Whether the last download failed, and what was to follow it: only what is missing, or everything again.
    private bool? _failedAgain;
    private bool _disposed;

    public TranscriptTabViewModel(IEditorContext editor)
        : this(editor, editor.GetRequiredService<TranscriptionService>())
    {
    }

    internal TranscriptTabViewModel(IEditorContext editor, TranscriptionService service)
    {
        _editor = editor;
        _scene = editor.GetRequiredService<Scene>();
        _history = editor.GetRequiredService<HistoryManager>();
        _dock = editor.GetService<IToolDockHost>();
        _service = service;
        _configuration = editor.GetRequiredService<GlobalConfiguration>().EditorConfig;
        _editing = new TranscriptEditor(
            _scene, _history, _service, editor.GetRequiredService<ObjectTemplateService>(), _configuration,
            ExtensionGuard.RequireService<Beutl.Media.Decoding.DecoderRegistry>(editor));
        Language = Preferences.Default.Get(LanguageKey, "") is var last && SpeechLanguages.All.Contains(last) ? last : SpeechLanguages.Default;
        _history.StateChanged.Subscribe(_ => RefreshLater()).AddTo(_disposables);
        _configuration.SilencePaddingMilliseconds.GetObservable().Skip(1).Subscribe(_ => RefreshLater()).AddTo(_disposables);
        _service.Changed += OnTranscriptChanged;
        _service.ModelStatusChanged += RefreshLater;
        if (editor.GetService<IEditorClock>() is { } clock)
            clock.CurrentTime.Subscribe(OnTimeChanged).AddTo(_disposables);
        Refresh();
    }

    // The text itself is something else.
    internal event Action? TextChanged;

    // Which words are selected, found or being said.
    internal event Action? MarksChanged;

    internal event Action? StateChanged;

    public ToolTabExtension Extension => TranscriptTabExtension.Instance;

    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();

    public IReadOnlyReactiveProperty<string> Header { get; } = new ReactivePropertySlim<string>(Strings.Transcript);

    internal TranscriptTabState State { get; private set; }

    internal SpeechTimeline Timeline { get; private set; } = SpeechTimeline.Empty;

    // Without the words that were cut, where they are not to be seen.
    internal IReadOnlyList<TranscriptParagraph> Paragraphs { get; private set; } = [];

    internal bool ShowsCutWords { get; private set; } = true;

    // The language that is spoken in what is written down from now on, which is the last one that was chosen anywhere.
    internal string Language { get; private set; }

    // Those that were chosen for the text that is there.
    internal IReadOnlyCollection<string> UsedLanguages { get; private set; } = [];

    // Of the models for the language.
    internal SpeechModelStatus ModelStatus { get; private set; }

    // The layers with sound from a file, and those whose words are wanted, or null for all of them. None are wanted only for a moment, while
    // they are chosen for the first transcription.
    internal IReadOnlyList<int> SoundLayers { get; private set; } = [];

    internal ImmutableHashSet<int>? Layers { get; private set; }

    internal bool HasSubtitles => _lines.Count > 0;

    // Whether there are words that no subtitle has yet.
    internal bool CanAddSubtitles { get; private set; }

    internal string? SubtitleTemplate => _lines.Select(static line => line.Subtitle.Template).FirstOrDefault();

    // Whether some of the sound has no text yet that could be made now.
    internal bool HasMissing => !_isLoading && _running == null && Timeline.MissingSeconds > 0.5;

    internal bool IsListening => _running != null && State == TranscriptTabState.Text && !IsDownloading;

    // Before it listens. The text that is there stays meanwhile. Not a download that something else has started, such as the page of the
    // components.
    internal bool IsDownloading => _running != null && ModelStatus.State != SpeechModelState.Ready;

    // Where there is a text, which then has the place of the failure.
    internal bool HasFailedDownload
        => _failedAgain != null && _running == null && State == TranscriptTabState.Text && ModelStatus.State == SpeechModelState.Failed;

    internal double Progress { get; private set; }

    internal IReadOnlyCollection<TranscriptItem> Selection => _selection;

    internal TranscriptGroup? SelectedGroup { get; private set; }

    internal string SearchText { get; private set; } = "";

    internal TranscriptItem? Playing => _playing;

    internal IEnumerable<TranscriptItem> Fillers => _shown.Where(static item => item is { IsFiller: true, IsCut: false });

    internal IEnumerable<TranscriptItem> Silences => _shown.Where(static item => item is { IsSilence: true, IsCut: false });

    // What stays of a silence on each side when it is deleted, in seconds.
    internal double Breath => _configuration.SilencePaddingMilliseconds.Value / 1000d;

    internal bool CanCut => GetSelection().CanCut;

    internal bool CanRestore => GetSelection().CanRestore;

    // Not a word that is about to be heard anew.
    internal bool CanCorrect => !_isListeningAgain && GetSelection().CanCorrect;

    public object? GetService(Type serviceType) => _editor.GetService(serviceType);

    public void ReadFromJson(JsonObject json)
    {
        if (json.TryGetPropertyValueAsJsonValue("showsCutWords", out bool shows))
            SetShowsCutWords(shows);
        if (json.TryGetPropertyValueAsJsonValue("language", out string? language) && language != null && SpeechLanguages.All.Contains(language) && language != Language)
        {
            Language = language;
            Refresh();
        }

        if (json["layers"] is JsonArray layers)
            SetLayers([.. layers.OfType<JsonValue>().Select(static value => value.TryGetValue(out int layer) ? layer : -1).Where(static layer => layer >= 0)]);
    }

    public void WriteToJson(JsonObject json)
    {
        json["showsCutWords"] = ShowsCutWords;
        json["language"] = Language;
        if (Layers is { IsEmpty: false })
            json["layers"] = new JsonArray([.. Layers.Order().Select(static layer => (JsonNode)layer)]);
        else
            json.Remove("layers");
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _running?.Cancel();
        _service.Changed -= OnTranscriptChanged;
        _service.ModelStatusChanged -= RefreshLater;
        _disposables.Dispose();
    }

    // From the menu of an element, whose layer is then the one that is wanted: another one may have music with words. Where the models are
    // there already, it listens at once.
    public static void Open(IEditorContext editor, Element element)
    {
        var tab = editor.FindToolTab<TranscriptTabViewModel>() ?? new TranscriptTabViewModel(editor);
        if (!editor.OpenToolTab(tab))
        {
            tab.Dispose();
            return;
        }

        tab.SetLayers([element.ZIndex.Value]);
        tab._listensOnceLoaded = true;
        tab.ListenOnceLoaded();
    }

    public static bool CanOpen(IEditorContext editor, Element element)
        => editor.GetService<TranscriptionService>() is { IsAvailable: true } && SpeechTimeline.FindClip(element, isLocked: false) != null;

    // For tests, which have no models: stands in for the download and the transcription.
    internal Func<CancellationToken, Task>? TranscribeForTesting { get; set; }

    // Downloads the models where they are missing, and then writes down what is not written down yet, or everything again.
    internal async Task ListenAsync(bool again = false)
    {
        if (_running != null || _isLoading || !_service.IsAvailable || Layers is { IsEmpty: true } || _editing.FindProjectFolder() is not { } project)
            return;
        using var running = new CancellationTokenSource();
        _running = running;
        _failedAgain = null;
        Progress = 0;
        string language = Language;
        (string Media, Transcript? Transcript)[] before = [];
        try
        {
            if (TranscribeForTesting == null && _service.GetModelStatus(language).State != SpeechModelState.Ready)
            {
                Refresh();
                if (!await _service.InstallModelAsync(language, running.Token))
                {
                    _failedAgain = again;
                    return;
                }
            }

            _isListeningAgain = again;
            ModelStatus = _service.GetModelStatus(language);
            State = TranscriptTabState.Text;
            StateChanged?.Invoke();
            var progress = new Progress<double>(value =>
            {
                Progress = value;
                StateChanged?.Invoke();
            });
            IReadOnlyList<TranscriptionRequest> requests = again ? Timeline.GetAll() : Timeline.Missing;
            if (again)
                before = _editing.Remember(project, requests);
            await (TranscribeForTesting?.Invoke(running.Token)
                ?? _service.TranscribeAsync(project, requests, language, progress, running.Token));
        }
        catch (OperationCanceledException) when (running.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "The transcription failed");
            _editor.GetService<INotificationService>()?.ShowError(Strings.Transcript, Strings.Transcript_Error);
        }
        finally
        {
            _running = null;
            _isListeningAgain = false;
            // What was heard stays also when the tab was closed meanwhile, so it can be undone as long as the editor is open.
            if (!_disposed || _dock is { IsEditorOpen: true })
                _editing.RecordAgain(project, before);
            if (!_disposed)
                Refresh();
        }
    }

    private void ListenOnceLoaded()
    {
        if (!_listensOnceLoaded || _isLoading)
            return;
        _listensOnceLoaded = false;
        if (State == TranscriptTabState.Empty && ModelStatus.State == SpeechModelState.Ready)
            _ = ListenAsync();
    }

    internal void StopListening() => _running?.Cancel();

    // For what is written down from now on, here and in the next project.
    internal void ChooseLanguage(string language)
    {
        if (_running != null || language == Language)
            return;
        Language = language;
        _failedAgain = null;
        Preferences.Default.Set(LanguageKey, language);
        Refresh();
    }

    internal Task ListenAgainAsync(string language)
    {
        ChooseLanguage(language);
        return ListenAsync(again: true);
    }

    internal Task RetryAsync() => ListenAsync(_failedAgain == true);

    // One of the layers is always wanted. All of them are the same as none in particular, so that a new one is among them.
    internal void SetLayers(ImmutableHashSet<int> layers)
    {
        ImmutableHashSet<int>? wanted = layers.IsEmpty || layers.IsSupersetOf(SoundLayers) ? null : layers;
        if (wanted == null ? Layers == null : Layers?.SetEquals(wanted) == true)
            return;
        Layers = wanted;
        Refresh();
    }

    internal void ToggleLayer(int layer)
    {
        ImmutableHashSet<int> now = Layers ?? [.. SoundLayers];
        ImmutableHashSet<int> next = now.Contains(layer) ? now.Remove(layer) : now.Add(layer);
        if (!next.IsEmpty)
            SetLayers(next);
    }

    // As above, but for the first transcription, where they can all be left out to pick a few. All of them at once without a layer.
    internal void ChooseLayer(int? layer)
    {
        ImmutableHashSet<int> now = Layers ?? [.. SoundLayers];
        ImmutableHashSet<int> next = layer is { } one
            ? now.Contains(one) ? now.Remove(one) : now.Add(one)
            : Layers == null ? [] : [.. SoundLayers];
        Layers = next.IsSupersetOf(SoundLayers) ? null : next;
        Refresh();
    }

    internal bool IsWanted(int layer) => Layers?.Contains(layer) != false;

    // Its number does not say what one hears there, so with its name, or that of the first element with sound.
    internal string GetLayerLabel(int layer)
    {
        string? name = _scene.Layers.FirstOrDefault(known => known.ZIndex.Value == layer)?.Name.Value;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = _scene.Children.Where(element => element.ZIndex.Value == layer && element.IsEnabled.Value && SpeechTimeline.FindClip(element, isLocked: false) != null)
                .MinBy(static element => element.Start.Value)?.Name.Value;
        }

        return string.IsNullOrWhiteSpace(name) ? string.Format(Strings.VersionChange_LayerFormat, layer) : $"{layer} · {name.Trim()}";
    }

    internal void SetShowsCutWords(bool shows)
    {
        if (ShowsCutWords == shows)
            return;
        ShowsCutWords = shows;
        Refresh();
    }

    internal void Search(string text)
    {
        SearchText = text;
        FindText();
        MarksChanged?.Invoke();
    }

    internal bool IsFound(TranscriptItem item) => _found.Contains(item);

    // Also what goes over several words.
    private void FindText()
    {
        _found.Clear();
        if (SearchText.Length == 0)
            return;
        foreach (TranscriptParagraph paragraph in Paragraphs)
        {
            TranscriptItem[] words = [.. paragraph.Items.Where(static item => !item.IsSilence)];
            string text = string.Concat(words.Select(static item => item.Text));
            for (int at = 0; at < text.Length && (at = text.IndexOf(SearchText, at, StringComparison.CurrentCultureIgnoreCase)) >= 0; at += SearchText.Length)
            {
                int start = 0;
                foreach (TranscriptItem item in words)
                {
                    if (start < at + SearchText.Length && start + item.Text.TrimEnd().Length > at)
                        _found.Add(item);
                    start += item.Text.Length;
                }
            }
        }
    }

    // A press on a word selects it and goes there; one on a word of a selected group takes it out of the group.
    internal void Press(TranscriptItem item, bool extends)
    {
        if (SelectedGroup != null && _selection.Remove(item))
        {
            if (_selection.Count == 0)
                SelectedGroup = null;
            MarksChanged?.Invoke();
            return;
        }

        if (extends && _anchor != null)
        {
            ExtendTo(item);
            return;
        }

        SelectedGroup = null;
        _anchor = _active = item;
        _selection.Clear();
        _selection.Add(item);
        MarksChanged?.Invoke();
        if (_editor.GetService<IPreviewPlayer>()?.IsPlaying.Value != true)
            _editor.GetService<IEditorClock>()?.Seek(MediaTime.FromSeconds(item.SceneStart));
    }

    internal void ExtendTo(TranscriptItem item)
    {
        int from = _anchor == null ? -1 : _shown.IndexOf(_anchor);
        int to = _shown.IndexOf(item);
        if (from < 0 || to < 0)
            return;
        SelectedGroup = null;
        _selection.Clear();
        for (int i = Math.Min(from, to); i <= Math.Max(from, to); i++)
            _selection.Add(_shown[i]);
        _active = item;
        MarksChanged?.Invoke();
    }

    internal void Select(IEnumerable<TranscriptItem> items)
    {
        SelectedGroup = null;
        _selection.Clear();
        _selection.UnionWith(items);
        _anchor = _shown.FirstOrDefault(_selection.Contains);
        _active = _shown.LastOrDefault(_selection.Contains);
        MarksChanged?.Invoke();
    }

    internal void ClearSelection() => Select([]);

    internal void ToggleGroup(TranscriptGroup group)
    {
        bool isOn = SelectedGroup == group;
        Select(isOn ? [] : group == TranscriptGroup.Fillers ? Fillers.ToArray() : Silences.ToArray());
        SelectedGroup = isOn || _selection.Count == 0 ? null : group;
        MarksChanged?.Invoke();
    }

    // To the next word, as the arrow keys do in a text.
    internal TranscriptItem? Move(int direction, bool extends)
    {
        if (_shown.Count == 0)
            return null;
        int at = extends && _active != null ? _shown.IndexOf(_active)
            : direction > 0 ? _shown.FindLastIndex(_selection.Contains) : _shown.FindIndex(_selection.Contains);
        TranscriptItem next = _shown[Math.Clamp(at < 0 ? 0 : at + direction, 0, _shown.Count - 1)];
        SelectedGroup = null;
        Press(next, extends);
        return next;
    }

    internal double SelectedSeconds => GetSelection().Seconds;

    internal int SelectedPlaces => GetSelection().Runs.Count;

    private TranscriptSelection GetSelection() => new(Timeline, _shown, _selection, Breath);

    internal void CutSelection()
    {
        TranscriptSelection selection = GetSelection();
        if (selection.CanCut && _editing.FindProjectFolder() is { } project)
            Apply(() => _editing.Cut(project, selection));
    }

    internal void RestoreSelection()
    {
        TranscriptSelection selection = GetSelection();
        if (selection.CanRestore && _editing.FindProjectFolder() is { } project)
            Apply(() => _editing.Restore(project, selection));
    }

    internal IReadOnlyList<CaptionTemplate> GetTemplates() => _editing.GetTemplates();

    // For the words that have none yet, or another look for those that are there.
    internal void SetSubtitles(CaptionTemplate template)
    {
        if (_editing.FindProjectFolder() is { } project)
            Apply(() => _editing.SetSubtitles(project, template, Layers));
    }

    // Other letters for the selected words. Picture and sound stay as they are.
    internal void CorrectSelection(string text)
    {
        if (!CanCorrect || _editing.FindProjectFolder() is not { } project)
            return;
        TranscriptItem[] run = GetSelection().Runs[0];
        if (TranscriptEditor.IsCorrection(run, text))
            Apply(() => _editing.Correct(project, run, text));
    }

    internal string GetText()
        => string.Join(Environment.NewLine, Timeline.Paragraphs
            .Select(static paragraph => string.Concat(paragraph.Items.Where(static item => item is { IsCut: false, IsSilence: false })
                .Select(static item => item.Text)).TrimEnd())
            .Where(static text => text.Length > 0));

    internal string SelectedText
        => string.Concat(_shown.Where(_selection.Contains).Where(static item => !item.IsSilence).Select(static item => item.Text)).TrimEnd();

    // One step of the history, or none when a part of it cannot be done.
    private void Apply(Action edit)
    {
        try
        {
            edit();
            ClearSelection();
        }
        catch (InvalidOperationException ex)
        {
            // Something that is linked is locked, or would be left with less than a frame.
            _editor.GetService<INotificationService>()?.ShowWarning(Strings.Transcript, ex.Message);
        }

        Refresh();
    }

    private void OnTranscriptChanged(string media) => RefreshLater();

    // Many things change at once in an edit.
    private void RefreshLater()
    {
        if (_isRefreshPending)
            return;
        _isRefreshPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isRefreshPending = false;
            if (!_disposed)
                Refresh();
        }, DispatcherPriority.Background);
    }

    private void Refresh()
    {
        string? project = _editing.FindProjectFolder();
        bool isLoading = false;
        SoundLayers = SpeechTimeline.FindLayers(_scene);
        ModelStatus = _service.GetModelStatus(Language);
        // The footage may have been moved to another layer. None are wanted only where one can choose them, or the button would do nothing.
        if (Layers is { IsEmpty: true }
            ? SoundLayers.Count < 2 || ModelStatus.State == SpeechModelState.Failed
            : SoundLayers.Count > 0 && Layers?.Overlaps(SoundLayers) == false)
        {
            Layers = null;
        }

        SpeechTimeline whole = project == null ? SpeechTimeline.Empty : SpeechTimeline.Create(_scene, FindLater);
        Timeline = Layers == null || project == null ? whole : SpeechTimeline.Create(_scene, FindLater, Layers);
        _isLoading = isLoading;
        _lines = project == null ? [] : _editing.ReadSubtitles(whole, FindLater);
        CanAddSubtitles = TranscriptSubtitles.HasWordsWithout(whole, _lines, Layers);
        Paragraphs = ShowsCutWords
            ? Timeline.Paragraphs
            :
            [
                .. Timeline.Paragraphs.Select(static paragraph => paragraph with { Items = [.. paragraph.Items.Where(static item => !item.IsCut)] })
                    .Where(static paragraph => paragraph.Items.Count > 0),
            ];
        _shown = [.. Paragraphs.SelectMany(static paragraph => paragraph.Items)];
        UsedLanguages = project == null
            ? []
            :
            [
                .. Timeline.Clips.Select(static clip => clip.Media).Distinct().Select(FindLater)
                    .Where(static transcript => transcript is { Ranges.Length: > 0 })
                    .Select(static transcript => transcript!.Language ?? SpeechLanguages.Japanese).Distinct(),
            ];
        FindText();

        State = GetState();

        // The items are new ones, so the same words are found again by where they are.
        ImmutableHashSet<(Guid, double, bool)> selected = [.. _selection.Select(GetKey)];
        (Guid, double, bool)? anchor = _anchor is { } known ? GetKey(known) : null;
        (Guid, double, bool)? active = _active is { } moved ? GetKey(moved) : null;
        _selection.Clear();
        _selection.UnionWith(_shown.Where(item => selected.Contains(GetKey(item))));
        _anchor = _shown.FirstOrDefault(item => anchor == GetKey(item));
        _active = _shown.FirstOrDefault(item => active == GetKey(item));
        if (_selection.Count == 0)
            SelectedGroup = null;
        _playing = null;
        TextChanged?.Invoke();
        StateChanged?.Invoke();
        if (_editor.GetService<IEditorClock>() is { } clock)
            OnTimeChanged(clock.CurrentTime.Value);
        ListenOnceLoaded();

        Transcript? FindLater(string media)
        {
            isLoading |= !_service.TryFind(project!, media, out Transcript? transcript);
            return transcript;
        }

        static (Guid, double, bool) GetKey(TranscriptItem item) => (item.Clip.Element.Id.Value, item.MediaStart, item.IsCut);
    }

    private TranscriptTabState GetState()
    {
        if (!_service.IsAvailable)
            return TranscriptTabState.Unavailable;
        if (IsDownloading && Timeline.Paragraphs.Count == 0)
            return TranscriptTabState.Downloading;
        if (_running != null || Timeline.Paragraphs.Count > 0)
            return TranscriptTabState.Text;
        if (Timeline.Clips.Count == 0 && Layers is not { IsEmpty: true })
            return TranscriptTabState.NoSound;
        if (_isLoading)
            return TranscriptTabState.Loading;
        return ModelStatus.State switch
        {
            SpeechModelState.Downloading => TranscriptTabState.Downloading,
            SpeechModelState.Failed => TranscriptTabState.Failed,
            _ => TranscriptTabState.Empty,
        };
    }

    private void OnTimeChanged(MediaTime time)
    {
        double at = time.ToSeconds() + 0.0005;
        TranscriptItem? playing = _playing is { } current && current.SceneStart <= at && at < current.SceneEnd
            ? current
            : _shown.FirstOrDefault(item => item is { IsCut: false, IsSilence: false } && item.SceneStart <= at && at < item.SceneEnd);
        if (playing == _playing)
            return;
        _playing = playing;
        MarksChanged?.Invoke();
    }
}
