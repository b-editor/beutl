using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.AutoSplitTab.ViewModels;

// Splits elements at their silences or at the cuts of their video.
public sealed class AutoSplitTabViewModel : IToolContext
{
    private readonly IEditorContext _editor;
    private readonly Scene _scene;
    private readonly CompositeDisposable _disposables = [];
    private readonly ReactivePropertySlim<AutoSplitKind> _kind = new();
    private readonly ReactivePropertySlim<AutoSplitBatch?> _current = new();
    // What was found for each kind, so that one can go back to it.
    private readonly Dictionary<AutoSplitKind, AutoSplitBatch> _batches = [];
    // What was chosen in the timeline, with the element that was clicked first.
    private Element[] _chosen = [];
    private bool _disposed;

    public AutoSplitTabViewModel(IEditorContext editor)
    {
        _editor = editor;
        _scene = editor.GetRequiredService<Scene>();
        Silence = new SilenceSplitSettings(editor.GetRequiredService<GlobalConfiguration>().EditorConfig);
        Title = _current.Select(static batch => batch?.Title ?? Observable.ReturnThenNever(string.Empty)).Switch()
            .ToReadOnlyReactivePropertySlim(string.Empty).AddTo(_disposables)!;
        Header = Title.Select(static title => ToolTabHeaderHelper.Compose(Strings.AutoSplit, title))
            .ToReadOnlyReactivePropertySlim(Strings.AutoSplit).AddTo(_disposables)!;
        Silence.IncludeLinked.Skip(1).Subscribe(_ => UpdateTargets(AutoSplitKind.Silence)).AddTo(_disposables);
        Cuts.IncludeLinked.Skip(1).Subscribe(_ => UpdateTargets(AutoSplitKind.Cuts)).AddTo(_disposables);
        IsSilence = _kind.Select(static kind => kind == AutoSplitKind.Silence).ToReadOnlyReactivePropertySlim().AddTo(_disposables);
    }

    public ToolTabExtension Extension => AutoSplitTabExtension.Instance;

    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();

    public IReadOnlyReactiveProperty<string> Header { get; }

    public IReadOnlyReactiveProperty<string> Title { get; }

    public SilenceSplitSettings Silence { get; }

    public CutDetectionSettings Cuts { get; } = new();

    public IReadOnlyReactiveProperty<AutoSplitKind> Kind => _kind;

    public IReadOnlyReactiveProperty<bool> IsSilence { get; }

    // Whether what was chosen has both sound and video.
    public ReactivePropertySlim<bool> HasBothKinds { get; } = new();

    public IReadOnlyReactiveProperty<AutoSplitBatch?> Current => _current;

    // The one element that is analyzed.
    public Element? Target => _current.Value is { HasSeveral: false } batch ? batch.Items[0].Element : null;

    public static bool CanOpen(Scene scene, IReadOnlyList<Element> elements)
        => Enum.GetValues<AutoSplitKind>().Any(kind => AutoSplitTargets.Find(scene, elements, kind).Length > 0);

    public static void Open(IEditorContext editor, IReadOnlyList<Element> elements, Element clicked)
    {
        if (!CanOpen(editor.GetRequiredService<Scene>(), elements)) return;
        AutoSplitTabViewModel tab = editor.FindToolTab<AutoSplitTabViewModel>() ?? new AutoSplitTabViewModel(editor);
        tab.Show(elements, clicked);
        if (!editor.OpenToolTab(tab)) tab.Dispose();
    }

    public void Show(Element element) => Show([element], element);

    // Begins with what the clicked element is: cuts for a video, silence for a sound.
    public void Show(IReadOnlyList<Element> elements, Element clicked)
    {
        if (_disposed) return;
        _chosen = [clicked, .. elements.Where(element => element != clicked)];
        AutoSplitKind first = AutoSplitTargets.CanAnalyze(_scene, clicked, AutoSplitKind.Cuts) ? AutoSplitKind.Cuts : AutoSplitKind.Silence;
        Show(first, startAnalysis: true);
    }

    public void SwitchTo(AutoSplitKind kind)
    {
        if (_disposed || Kind.Value == kind || !HasBothKinds.Value || _current.Value?.IsApplying.Value == true) return;
        if (_batches.TryGetValue(kind, out AutoSplitBatch? known) && !known.IsStale)
        {
            _kind.Value = kind;
            _current.Value = known;
            return;
        }

        Start(kind, startAnalysis: true);
    }

    public void Refresh() => Show(Kind.Value, startAnalysis: true);

    public Task ApplyAsync() => _current.Value?.ApplyAsync() ?? Task.CompletedTask;

    private void Show(AutoSplitKind kind, bool startAnalysis)
    {
        if (_disposed) return;
        foreach (AutoSplitKind known in _batches.Keys.ToArray()) Remove(known);
        AutoSplitKind[] kinds = [.. Enum.GetValues<AutoSplitKind>().Where(each => AutoSplitTargets.Find(_scene, _chosen, each).Length > 0)];
        HasBothKinds.Value = kinds.Length > 1;
        if (kinds.Length > 0) Start(kinds.Contains(kind) ? kind : kinds[0], startAnalysis);
    }

    private void Start(AutoSplitKind kind, bool startAnalysis)
    {
        Remove(kind);
        _kind.Value = kind;
        // They may be gone since.
        Element[] targets = FindTargets(kind);
        if (targets.Length == 0)
        {
            _current.Value = null;
            return;
        }

        var history = _editor.GetRequiredService<HistoryManager>();
        if (startAnalysis) history.FlushPendingMutations();
        IReadOnlyReactiveProperty<MediaTime>? time = _editor.GetService<IEditorClock>()?.CurrentTime;
        var batch = new AutoSplitBatch(_editor, kind,
            [.. targets.Select(element => new AutoSplitItemViewModel(element, kind, CreateAnalysis(element, kind, history), time))]);
        _batches[kind] = batch;
        _current.Value = batch;
        if (startAnalysis) _ = batch.AnalyzeAsync();
    }

    private Element[] FindTargets(AutoSplitKind kind)
        => AutoSplitTargets.Find(_scene, _chosen, kind, (kind == AutoSplitKind.Cuts ? Cuts.IncludeLinked : Silence.IncludeLinked).Value);

    // Elements that are linked with each other are analyzed one by one once they are not cut together.
    private void UpdateTargets(AutoSplitKind kind)
    {
        if (_current.Value is { } batch && batch.Kind == kind && !batch.Items.Select(static item => item.Element).SequenceEqual(FindTargets(kind)))
            Start(kind, startAnalysis: true);
    }

    private void Remove(AutoSplitKind kind)
    {
        if (!_batches.Remove(kind, out AutoSplitBatch? batch)) return;
        if (_current.Value == batch) _current.Value = null;
        batch.Dispose();
    }

    private IAutoSplitAnalysis CreateAnalysis(Element element, AutoSplitKind kind, HistoryManager history)
    {
        EditorConfig configuration = _editor.GetRequiredService<GlobalConfiguration>().EditorConfig;
        DecoderRegistry decoders = ExtensionGuard.RequireService<DecoderRegistry>(_editor);
        IPreviewPlayer? player = _editor.GetService<IPreviewPlayer>();
        return kind == AutoSplitKind.Cuts
            ? new CutDetectionViewModel(_scene, element, history, configuration, decoders, player, Cuts)
            : new SilenceSplitViewModel(
                _editor.GetRequiredService<Beutl.Media.FontManager>(), _scene, element, history, configuration, decoders, player, Silence);
    }

    public object? GetService(Type serviceType) => serviceType == typeof(Element) ? Target : _editor.GetService(serviceType);

    public void ReadFromJson(JsonObject json)
    {
        // Silences and cuts had a tab each, for one element, and only that of the silences had a padding.
        bool isFormer = !json.ContainsKey("kind");
        AutoSplitKind kind = isFormer ? json.ContainsKey("padding") ? AutoSplitKind.Silence : AutoSplitKind.Cuts
            : json.TryGetPropertyValueAsJsonValue("kind", out string? name) && Enum.TryParse(name, out AutoSplitKind saved) ? saved
            : AutoSplitKind.Silence;
        if ((isFormer && kind == AutoSplitKind.Silence ? json : json["silence"] as JsonObject) is { } silence) Silence.Read(silence);
        if ((isFormer && kind == AutoSplitKind.Cuts ? json : json["cuts"] as JsonObject) is { } cuts) Cuts.Read(cuts);

        var ids = new List<Guid>();
        if (json.TryGetPropertyValueAsJsonValue("elementId", out Guid id)) ids.Add(id);
        foreach (JsonValue value in (json["elementIds"] as JsonArray ?? []).OfType<JsonValue>())
        {
            if (value.TryGetValue(out Guid each)) ids.Add(each);
        }

        _chosen = [.. ids.Select(each => _scene.Children.FirstOrDefault(element => element.Id.Value == each)).OfType<Element>()];
        Show(kind, startAnalysis: false);
    }

    public void WriteToJson(JsonObject json)
    {
        if (_current.Value is null) return;
        json["kind"] = Kind.Value.ToString();
        json["elementIds"] = new JsonArray([.. _chosen.Where(_scene.Children.Contains).Select(static element => JsonValue.Create(element.Id.Value))]);
        json["silence"] = Silence.Write();
        json["cuts"] = Cuts.Write();
    }

    public void Dispose()
    {
        if (_disposed) return;
        foreach (AutoSplitKind kind in _batches.Keys.ToArray()) Remove(kind);
        _disposed = true;
        _disposables.Dispose();
    }
}
