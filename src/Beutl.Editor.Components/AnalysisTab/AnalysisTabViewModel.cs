using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Operations;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.AnalysisTab;

// The tab shared by the two clip analyses. Derived tabs supply their extension, header, analysis
// factory and persisted settings; everything else lives here.
public abstract class AnalysisTabViewModel : IToolContext
{
    private readonly IEditorContext _editor;
    private readonly Scene _scene;
    private readonly CompositeDisposable _disposables = [];
    private readonly ReactivePropertySlim<Element?> _target = new();
    private readonly ReactivePropertySlim<IAnalysisPreview?> _preview = new();
    private bool _disposed;

    protected AnalysisTabViewModel(IEditorContext editor, ToolTabExtension extension, string headerText)
    {
        _editor = editor;
        _scene = editor.GetRequiredService<Scene>();
        Extension = extension;
        TargetName = _target
            .Select(ToolTabHeaderHelper.ObserveElementLabel)
            .Switch()
            .ToReadOnlyReactivePropertySlim(string.Empty)
            .AddTo(_disposables)!;
        Header = TargetName
            .Select(name => ToolTabHeaderHelper.Compose(headerText, name))
            .ToReadOnlyReactivePropertySlim(headerText)
            .AddTo(_disposables)!;
        HasAnalysis = _preview.Select(model => model != null).ToReadOnlyReactivePropertySlim().AddTo(_disposables);
        _disposables.Add(_target);
        _disposables.Add(_preview);
        _disposables.Add(IsApplying);
        _disposables.Add(IsSelected);
    }

    public ToolTabExtension Extension { get; }
    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();
    public IReadOnlyReactiveProperty<string> Header { get; }
    public IReadOnlyReactiveProperty<string> TargetName { get; }
    public ReadOnlyReactivePropertySlim<bool> HasAnalysis { get; }
    public IReadOnlyReactiveProperty<IAnalysisPreview?> AnalysisPreview => _preview;
    public ReactivePropertySlim<bool> IsApplying { get; } = new();
    public Element? Target => _target.Value;
    public IReadOnlyReactiveProperty<MediaTime>? CurrentTime => _editor.GetService<IEditorClock>()?.CurrentTime;
    protected IEditorContext Editor => _editor;
    protected CompositeDisposable Disposables => _disposables;

    // Whether applying waits for the history-triggered save and reports its progress.
    protected virtual bool TracksSaveProgress => false;
    protected virtual string SavingStatus => Strings.SilenceSplit_Saving;

    protected virtual string FormatFailure(Exception error) =>
        string.Format(Strings.SilenceSplit_Failed, error.Message);

    protected virtual string FormatSaveFailure(Exception error) => FormatFailure(error);

    protected static void Open<T>(
        IEditorContext editor,
        Element element,
        Func<IEditorContext, T> create,
        Func<Scene, Element, bool> canAnalyze
    )
        where T : AnalysisTabViewModel
    {
        if (!canAnalyze(editor.GetRequiredService<Scene>(), element))
            return;
        var tab = editor.FindToolTab<T>() ?? create(editor);
        tab.Show(element);
        if (!editor.OpenToolTab(tab))
            tab.Dispose();
    }

    protected abstract bool CanAnalyze(Scene scene, Element element);
    protected abstract IAnalysisPreview CreateAnalysis(Element element, HistoryManager history);
    protected abstract void CopySettings(IAnalysisPreview previous, IAnalysisPreview next);
    protected abstract void ReadSettings(JsonObject json, IAnalysisPreview analysis);
    protected abstract void WriteSettings(JsonObject json, IAnalysisPreview analysis);
    protected abstract void OnAnalysisChanged(IAnalysisPreview? analysis);

    public void Show(Element element)
    {
        if (_disposed)
            return;
        _target.Value = element;
        Refresh();
    }

    public void Refresh() => Refresh(startAnalysis: true);

    private void Refresh(bool startAnalysis)
    {
        if (_disposed)
            return;
        IAnalysisPreview? previous = _preview.Value;
        previous?.Dispose();
        SetPreview(null);
        if (Target is not { } element || !CanAnalyze(_scene, element))
            return;

        var history = _editor.GetRequiredService<HistoryManager>();
        if (startAnalysis)
            history.FlushPendingMutations();
        IAnalysisPreview model = CreateAnalysis(element, history);
        if (previous != null)
            CopySettings(previous, model);

        SetPreview(model);
        if (startAnalysis)
            _ = AnalyzeAsync(model);
    }

    private void SetPreview(IAnalysisPreview? value)
    {
        _preview.Value = value;
        OnAnalysisChanged(value);
    }

    private async Task AnalyzeAsync(IAnalysisPreview model)
    {
        using IDisposable? activity = IToolActivityHost.Begin(_editor);
        await model.AnalyzeAsync();
    }

    public async Task ApplyAsync()
    {
        if (_disposed || IsApplying.Value || _preview.Value is not { } model)
            return;
        IsApplying.Value = true;
        bool tracksSave = TracksSaveProgress;
        CancellationToken cancellationToken = model.LifetimeToken;
        // Fixed at the start: save progress is observed on other contexts, whose UI culture may
        // differ from the one the apply started on.
        string savingStatus = SavingStatus;
        bool saving = false;
        int? savedPercent = null;
        Exception? saveError = null;
        var history = _editor.GetRequiredService<HistoryManager>();
        long? previousTransaction = tracksSave ? history.Entries[history.CurrentIndex].TransactionId : null;
        ChangeOperation? appliedOperation = null;
        AutoSaveProgress? pendingProgress = null;
        var autoSave = tracksSave ? _editor.GetService<AutoSaveService>() : null;
        using var progress = autoSave?.SaveProgress.Subscribe(value =>
        {
            if (appliedOperation == null)
                pendingProgress = value;
            else
                ObserveSave(value);
        });
        try
        {
            if (!await model.ApplyAsync() || !IsCurrent())
                return;
            if (!tracksSave)
                return;
            // What the apply reported, shown again once the save is done.
            string applied = model.Status.Value;
            long? transaction = history.Entries[history.CurrentIndex].TransactionId;
            if (transaction != previousTransaction)
                appliedOperation = history.GetLatestCommittedOperations(transaction).FirstOrDefault();
            if (pendingProgress is { } pending)
                ObserveSave(pending);
            if (_editor.GetService<IProjectFileWriteAdmission>() is { } files)
            {
                saving = true;
                model.IsBusy.Value = true;
                ShowSaveProgress();
                // Let the history-triggered save enter the existing write queue before waiting
                // behind it. This observes the save; it does not write the document a second time.
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                using (await files.BeginProjectFileWriteAsync(cancellationToken)) { }
                if (!IsCurrent())
                    return;
                model.Progress.Value = 100;
                model.Status.Value = saveError == null ? applied : FormatSaveFailure(saveError);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_disposed && IsCurrent())
                model.Status.Value = FormatFailure(ex);
        }
        finally
        {
            if (IsCurrent() && tracksSave)
            {
                model.IsBusy.Value = false;
                model.IsProgressIndeterminate.Value = false;
            }
            if (!_disposed)
                IsApplying.Value = false;
        }

        bool IsCurrent() => !_disposed && ReferenceEquals(_preview.Value, model);

        void ObserveSave(AutoSaveProgress value)
        {
            // The observer's save batch contains the committed operation instances. Ignore
            // earlier or later saves, including failures while split preparation was running.
            if (appliedOperation == null || !value.Operations.Contains(appliedOperation))
                return;
            savedPercent = value.Percentage;
            saveError = value.Error;
            if (saving && IsCurrent())
                ShowSaveProgress();
        }

        void ShowSaveProgress()
        {
            model.Progress.Value = savedPercent ?? 0;
            model.IsProgressIndeterminate.Value = !savedPercent.HasValue;
            model.Status.Value = savedPercent.HasValue ? $"{savingStatus} {savedPercent}%" : savingStatus;
        }
    }

    public object? GetService(Type serviceType) =>
        serviceType == typeof(Element) ? Target : _editor.GetService(serviceType);

    public void ReadFromJson(JsonObject json)
    {
        if (
            !json.TryGetPropertyValueAsJsonValue("elementId", out Guid id)
            || _scene.Children.FirstOrDefault(e => e.Id.Value == id) is not { } element
        )
            return;
        if (_disposed)
            return;
        _target.Value = element;
        Refresh(startAnalysis: false);
        if (_preview.Value is not { } model)
            return;
        ReadSettings(json, model);
    }

    public void WriteToJson(JsonObject json)
    {
        if (Target is not { } element || !_scene.Children.Contains(element) || _preview.Value is not { } model)
            return;
        json["elementId"] = element.Id.Value;
        WriteSettings(json, model);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _preview.Value?.Dispose();
        _disposables.Dispose();
    }
}
