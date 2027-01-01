using System.Reactive;
using Avalonia.Threading;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Operations;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.AutoSplitTab.ViewModels;

// The elements that are analyzed for one kind with the same settings, one after the other, and applied together.
public sealed class AutoSplitBatch : IDisposable
{
    private readonly IEditorContext _editor;
    private readonly CompositeDisposable _disposables = [];
    // The one that tells how far applying is, and what came of it until the settings change.
    private AutoSplitItemViewModel? _lead;
    private bool _disposed;

    internal AutoSplitBatch(IEditorContext editor, AutoSplitKind kind, IReadOnlyList<AutoSplitItemViewModel> items)
    {
        _editor = editor;
        Kind = kind;
        Items = items;
        Title = items.Count == 1 ? items[0].Name
            : new ReactivePropertySlim<string>(string.Format(Strings.LevelVolume_ElementCount, items.Count));
        foreach (AutoSplitItemViewModel item in items)
        {
            IAutoSplitAnalysis analysis = item.Analysis;
            analysis.PreviewChanged += OnPreviewChanged;
            Observable.Merge(
                    item.IsWaiting.Select(_ => Unit.Default), analysis.Status.Select(_ => Unit.Default), analysis.IsBusy.Select(_ => Unit.Default),
                    analysis.Progress.Select(_ => Unit.Default), analysis.IsProgressIndeterminate.Select(_ => Unit.Default),
                    analysis.CanApply.Select(_ => Unit.Default))
                .Subscribe(_ => Update()).AddTo(_disposables);
        }

        IsApplying.Subscribe(_ => Update()).AddTo(_disposables);
    }

    public AutoSplitKind Kind { get; }

    public IReadOnlyList<AutoSplitItemViewModel> Items { get; }

    public bool HasSeveral => Items.Count > 1;

    // The element, or how many there are.
    public IReadOnlyReactiveProperty<string> Title { get; }

    public bool HasLinkedElements => Items.Any(static item => item.Analysis.HasLinkedElements);

    public bool IsStale => Items.Any(static item => item.Analysis.IsStale);

    public ReactivePropertySlim<string> Status { get; } = new("");

    // What keeps some of the elements from being split while the others can be.
    public ReactivePropertySlim<string> Problem { get; } = new("");

    // Whether the foot shows how far it is. Several elements that are being analyzed each show that themselves.
    public ReactivePropertySlim<bool> ShowsProgress { get; } = new();

    public ReactivePropertySlim<int> Progress { get; } = new();

    public ReactivePropertySlim<bool> IsProgressIndeterminate { get; } = new();

    public ReactivePropertySlim<bool> CanApply { get; } = new();

    public ReactivePropertySlim<bool> IsApplying { get; } = new();

    public async Task AnalyzeAsync()
    {
        // An edit cancels those that wait for their turn as well.
        (AutoSplitItemViewModel Item, CancellationToken Token)[] turns = [.. Items.Select(static item => (item, item.Analysis.LifetimeToken))];
        foreach (AutoSplitItemViewModel item in Items) item.IsWaiting.Value = true;
        using IDisposable? activity = IToolActivityHost.Begin(_editor);
        foreach ((AutoSplitItemViewModel item, CancellationToken token) in turns)
        {
            if (_disposed) return;
            item.IsWaiting.Value = false;
            if (!token.IsCancellationRequested) await item.Analysis.AnalyzeAsync();
        }
    }

    // Shows one of several large, or none when it was.
    public void Toggle(AutoSplitItemViewModel item)
    {
        bool opens = !item.IsOpen.Value && item.Analysis.HasResult;
        foreach (AutoSplitItemViewModel other in Items)
        {
            if (!other.IsOpen.Value) continue;
            other.IsOpen.Value = false;
            other.Analysis.ResetPreview();
        }

        item.IsOpen.Value = opens;
    }

    public async Task ApplyAsync()
    {
        if (_disposed || IsApplying.Value || !CanApply.Value) return;
        AutoSplitItemViewModel[] items = [.. Items.Where(static item => item.Analysis.CanApply.Value)];
        _lead = items[0];
        IAutoSplitAnalysis model = _lead.Analysis;
        IsApplying.Value = true;
        CancellationToken cancellationToken = model.LifetimeToken;
        // Fixed at the start: save progress is observed on other contexts, whose UI culture may
        // differ from the one the apply started on.
        string savingStatus = Strings.SilenceSplit_Saving;
        bool saving = false;
        int? savedPercent = null;
        Exception? saveError = null;
        var history = _editor.GetRequiredService<HistoryManager>();
        long? previousTransaction = history.Entries[history.CurrentIndex].TransactionId;
        ChangeOperation? appliedOperation = null;
        AutoSaveProgress? pendingProgress = null;
        using var progress = _editor.GetService<AutoSaveService>()?.SaveProgress.Subscribe(value =>
        {
            if (appliedOperation == null) pendingProgress = value;
            else ObserveSave(value);
        });
        try
        {
            if (!await model.ApplyAsync([.. items.Select(static item => item.Analysis)]) || _disposed) return;
            // What the apply reported, shown again once the save is done.
            string applied = model.Status.Value;
            long? transaction = history.Entries[history.CurrentIndex].TransactionId;
            if (transaction != previousTransaction)
                appliedOperation = history.GetLatestCommittedOperations(transaction).FirstOrDefault();
            if (pendingProgress is { } pending) ObserveSave(pending);
            if (_editor.GetService<IProjectFileWriteAdmission>() is { } files)
            {
                saving = true;
                model.IsBusy.Value = true;
                ShowSaveProgress();
                // Let the history-triggered save enter the existing write queue before waiting
                // behind it. This observes the save; it does not write the document a second time.
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                using (await files.BeginProjectFileWriteAsync(cancellationToken)) { }
                if (_disposed) return;
                model.Progress.Value = 100;
                // They were split; it is the file that could not be written.
                model.Status.Value = saveError == null ? applied : $"{MessageStrings.UnableToSaveFile} {saveError.Message}";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_disposed)
                model.Status.Value = string.Format(Kind == AutoSplitKind.Cuts ? Strings.CutDetection_Failed : Strings.SilenceSplit_Failed, ex.Message);
        }
        finally
        {
            if (!_disposed)
            {
                model.IsBusy.Value = false;
                model.IsProgressIndeterminate.Value = false;
                IsApplying.Value = false;
            }
        }

        void ObserveSave(AutoSaveProgress value)
        {
            // The observer's save batch contains the committed operation instances. Ignore
            // earlier or later saves, including failures while split preparation was running.
            if (appliedOperation == null || !value.Operations.Contains(appliedOperation)) return;
            savedPercent = value.Percentage;
            saveError = value.Error;
            if (saving && !_disposed) ShowSaveProgress();
        }

        void ShowSaveProgress()
        {
            model.Progress.Value = savedPercent ?? 0;
            model.IsProgressIndeterminate.Value = !savedPercent.HasValue;
            model.Status.Value = savedPercent.HasValue ? $"{savingStatus} {savedPercent}%" : savingStatus;
        }
    }

    private void OnPreviewChanged(object? sender, EventArgs e)
    {
        // What could not be applied is found anew with other settings.
        if (!IsApplying.Value && _lead is { Analysis.IsStale: false }) _lead = null;
        Update();
    }

    private void Update()
    {
        if (_disposed) return;
        AutoSplitItemViewModel? shown = _lead ?? (HasSeveral ? null : Items[0]);
        bool isReading = Items.Any(static item => item.IsReading.Value);
        ShowsProgress.Value = shown?.Analysis.IsBusy.Value == true;
        Progress.Value = shown?.Analysis.Progress.Value ?? 0;
        IsProgressIndeterminate.Value = shown?.Analysis.IsProgressIndeterminate.Value == true;
        CanApply.Value = !IsApplying.Value && !isReading && !IsStale && Items.Any(static item => item.Analysis.CanApply.Value);
        int failed = HasSeveral && !isReading && !IsStale ? Items.Count(static item => item.Analysis.HasFailed) : 0;
        Problem.Value = failed > 0 && shown == null ? string.Format(Strings.AutoSplit_UnreadableCount, failed) : "";
        Status.Value = shown?.Analysis.Status.Value ?? Describe(isReading);
    }

    private string Describe(bool isReading)
    {
        if (isReading)
            return string.Format(Strings.AutoSplit_AnalyzingSeveral, Items.Count(static item => !item.IsReading.Value), Items.Count);
        if (Items.FirstOrDefault(static item => item.Analysis.IsStale) is { } stale)
            return stale.Analysis.Status.Value;

        AutoSplitItemViewModel[] read = [.. Items.Where(static item => item.Analysis.HasResult)];
        if (read.Length == 0)
            return Items.Any(static item => item.Analysis.HasFailed) ? "" : Strings.SilenceSplit_RefreshToAnalyze;

        int count = read.Sum(static item => item.Analysis.FoundCount);
        if (count == 0)
            return Kind == AutoSplitKind.Cuts ? Strings.CutDetection_None : Strings.SilenceSplit_None;

        string found = Kind == AutoSplitKind.Cuts ? string.Format(Strings.CutDetection_Summary, count)
            : string.Format(Strings.SilenceSplit_Summary, count, read.Sum(static item => item.Analysis.FoundSeconds));
        return string.Format(Strings.AutoSplit_Several, read.Length, found);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (AutoSplitItemViewModel item in Items)
        {
            item.Analysis.PreviewChanged -= OnPreviewChanged;
            item.Dispose();
        }

        _disposables.Dispose();
    }
}
