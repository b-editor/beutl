using System.Collections.Specialized;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.VolumeLevelsTab.ViewModels;

internal enum VolumeBasis
{
    Element,
    Average,
    Value,
}

// The list of what is brought to one loudness: how loud each recording is, and by how much its volume changes.
internal sealed class VolumeLevelsTabViewModel : IToolContext
{
    private const float UsualLufs = -16;
    // While one drags a volume, it would be measured over and over.
    private static readonly TimeSpan s_rest = TimeSpan.FromMilliseconds(300);

    private readonly ILogger _logger = Log.CreateLogger<VolumeLevelsTabViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly IEditorContext _editor;
    private readonly Scene _scene;
    private readonly DispatcherTimer _restTimer;
    private VolumeLevels? _levels;
    private Element? _reference;
    private CancellationTokenSource? _running;

    public VolumeLevelsTabViewModel(IEditorContext editor)
    {
        _editor = editor;
        _scene = editor.GetRequiredService<Scene>();
        _restTimer = new DispatcherTimer(s_rest, DispatcherPriority.Background, (_, _) => OnRested());
        _restTimer.Stop();
        Basis.Skip(1).Subscribe(_ => Update()).AddTo(_disposables);
        TargetLufs.Skip(1).Subscribe(_ => Update()).AddTo(_disposables);
        _scene.Children.CollectionChanged += OnElementsChanged;
    }

    public ToolTabExtension Extension => VolumeLevelsTabExtension.Instance;

    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();

    public IReadOnlyReactiveProperty<string> Header { get; } = new ReactivePropertySlim<string>(Strings.LevelVolume);

    public ReactivePropertySlim<IReadOnlyList<VolumeLevelRowViewModel>> Rows { get; } = new([]);

    public ReactivePropertySlim<bool> HasRows { get; } = new();

    public ReactivePropertySlim<int> Basis { get; } = new();

    // Of the element that was clicked.
    public ReactivePropertySlim<string> ReferenceName { get; } = new("");

    public ReactivePropertySlim<float> TargetLufs { get; } = new(UsualLufs);

    // What the rows are.
    public ReactivePropertySlim<string> RowsTitle { get; } = new("");

    public ReactivePropertySlim<bool> AddsLimiter { get; } = new();

    public ReactivePropertySlim<bool> CanApply { get; } = new();

    public ReactivePropertySlim<bool> IsRunning { get; } = new();

    public ReactivePropertySlim<double> Progress { get; } = new();

    // How far the measuring is, or what came of the last change.
    public ReactivePropertySlim<string> Status { get; } = new("");

    // What was started last, for tests. It does not fail.
    internal Task Running { get; private set; } = Task.CompletedTask;

    public static void Open(IEditorContext editor, IReadOnlyList<Element> elements, Element reference, bool toValue)
    {
        VolumeLevelsTabViewModel tab = editor.FindToolTab<VolumeLevelsTabViewModel>() ?? new VolumeLevelsTabViewModel(editor);
        tab.Show(elements, reference, toValue);
        if (!editor.OpenToolTab(tab)) tab.Dispose();
    }

    public void Show(IReadOnlyList<Element> elements, Element reference, bool toValue)
    {
        Stop();
        if (_levels is not null) _levels.Edited -= OnEdited;
        _levels?.Dispose();
        _levels = new VolumeLevels(
            _scene, elements, _editor.GetRequiredService<FontManager>(), ExtensionGuard.FindService<DecoderRegistry>(_editor));
        _levels.Edited += OnEdited;
        _reference = reference;
        ReferenceName.Value = ElementKind.GetLabel(reference);
        Basis.Value = (int)(toValue ? VolumeBasis.Value : VolumeBasis.Element);
        Status.Value = "";
        CreateRows();
        Measure();
    }

    public void Toggle(VolumeLevelRowViewModel row)
    {
        row.IsIncluded.Value = !row.IsIncluded.Value;
        Update();
    }

    public void Apply()
    {
        if (!CanApply.Value || _levels is not { } levels) return;

        VolumeGroup[] groups = [.. Included.Select(row => row.Group)];
        Running = RunAsync(async (progress, cancellationToken) =>
        {
            VolumeResult? result = await levels.LevelAsync(
                groups, CreateTarget(), _editor.GetRequiredService<HistoryManager>(), progress, cancellationToken);
            string text = result is null or { Changes.Count: 0, Skipped: > 0 } ? Strings.LevelVolume_Failed
                : result.Changes.Count == 0 ? Strings.LevelVolume_Even
                : VolumeLevelText.Describe(result);
            // Shows what has come of it. One can do without that, as the volumes have changed already.
            try { await levels.MeasureAsync(progress, cancellationToken); }
            catch (OperationCanceledException) { }
            return text;
        });
    }

    public void Stop() => _running?.Cancel();

    public object? GetService(Type serviceType) => _editor.GetService(serviceType);

    public void WriteToJson(JsonObject json)
    {
        json[nameof(TargetLufs)] = TargetLufs.Value;
        json[nameof(Basis)] = Basis.Value;
    }

    // The elements are those of the last menu that was opened, which a restart does not bring back.
    public void ReadFromJson(JsonObject json)
    {
        if (json.TryGetPropertyValueAsJsonValue(nameof(TargetLufs), out float lufs))
            TargetLufs.Value = Math.Clamp(lufs, (float)VolumeTarget.LeastLufs, (float)VolumeTarget.MostLufs);
        if (json.TryGetPropertyValueAsJsonValue(nameof(Basis), out int basis) && Enum.IsDefined((VolumeBasis)basis))
            Basis.Value = basis;
    }

    public void Dispose()
    {
        Stop();
        _restTimer.Stop();
        _scene.Children.CollectionChanged -= OnElementsChanged;
        if (_levels is not null) _levels.Edited -= OnEdited;
        _levels?.Dispose();
        _levels = null;
        _disposables.Dispose();
    }

    private IEnumerable<VolumeLevelRowViewModel> Included => Rows.Value.Where(row => row.IsIncluded.Value);

    private void CreateRows()
    {
        VolumeGroup[] groups = _levels is null ? [] : VolumeLevels.Group(_levels.Elements);
        // What was left out stays out.
        HashSet<Element> excluded = [.. Rows.Value.Where(row => !row.IsIncluded.Value).SelectMany(row => row.Group.Elements)];
        Rows.Value = [.. groups.Select(group => new VolumeLevelRowViewModel(group) { IsIncluded = { Value = !group.Elements.All(excluded.Contains) } })];
        HasRows.Value = groups.Length > 0;
        RowsTitle.Value = groups.Any(group => group.Elements.Count > 1) ? Strings.LevelVolume_Media : Strings.LevelVolume_Elements;
        Update();
    }

    // An edit can give an element another file, which puts it into another row.
    private void Refresh()
    {
        if (HasCurrentRows()) Update();
        else CreateRows();
    }

    private bool HasCurrentRows()
    {
        if (_levels is not { } levels) return true;

        VolumeGroup[] groups = VolumeLevels.Group(levels.Elements);
        return groups.Length == Rows.Value.Count
            && groups.Zip(Rows.Value, (group, row) => group.Source == row.Group.Source && group.Elements.SequenceEqual(row.Group.Elements)).All(same => same);
    }

    private void OnElementsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!HasCurrentRows()) CreateRows();
    }

    private void OnEdited(object? sender, EventArgs e)
    {
        if (IsRunning.Value) return;

        if (_levels is { IsMeasured: false }) Refresh();
        _restTimer.Stop();
        _restTimer.Start();
    }

    private void OnRested()
    {
        _restTimer.Stop();
        Refresh();
        Measure();
    }

    private VolumeTarget CreateTarget() => (VolumeBasis)Basis.Value switch
    {
        VolumeBasis.Value => new VolumeTarget(Lufs: TargetLufs.Value),
        VolumeBasis.Average => VolumeTarget.Average,
        _ => new VolumeTarget(Rows.Value.FirstOrDefault(row => row.Group.Elements.Contains(_reference))?.Group ?? new VolumeGroup(null, [])),
    };

    private void Update()
    {
        if (_levels is not { } levels) return;

        VolumeGroup[] groups = [.. Included.Select(row => row.Group)];
        (IReadOnlyList<VolumeChange> changes, _) = levels.Plan(groups, CreateTarget());
        foreach (VolumeLevelRowViewModel row in Rows.Value)
            row.Show(levels.GetLoudness(row.Group.Elements), changes.FirstOrDefault(change => change.Group == row.Group));
        AddsLimiter.Value = changes.Any(change => change is { IsNeeded: true, Lufs: not null } && levels.GetPeakDb(change) > 0);
        // What is not measured, as after a cancel, is measured first.
        CanApply.Value = !IsRunning.Value
            && (levels.IsMeasured ? changes.Any(change => change is { IsNeeded: true, Lufs: not null }) : groups.Length > 0);
    }

    private void Measure()
    {
        if (_levels is not { IsMeasured: false } levels) return;

        Running = RunAsync(async (progress, cancellationToken) =>
        {
            await levels.MeasureAsync(progress, cancellationToken);
            return "";
        });
    }

    // Runs one thing at a time, which gives what is said of it.
    private async Task RunAsync(Func<IProgress<double>, CancellationToken, Task<string>> run)
    {
        Stop();
        _restTimer.Stop();
        using var cancellation = new CancellationTokenSource();
        _running = cancellation;
        using IDisposable? activity = IToolActivityHost.Begin(_editor);
        IsRunning.Value = true;
        ShowProgress(0);
        string status = "";
        try
        {
            status = await run(new Progress<double>(ShowProgress), cancellation.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The volume of the elements could not be leveled.");
            status = Strings.LevelVolume_Failed;
        }

        // Another one has begun.
        if (_running != cancellation) return;

        _running = null;
        IsRunning.Value = false;
        Status.Value = status;
        Refresh();

        void ShowProgress(double ratio)
        {
            if (_running != cancellation) return;

            Progress.Value = ratio * 100;
            Status.Value = string.Format(CultureInfo.CurrentCulture, Strings.LevelVolume_Measuring, $"{Math.Floor(ratio * 100):0}%");
        }
    }
}
