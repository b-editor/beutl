using System.Reactive;
using Beutl.Editor.Components.Helpers;
using Beutl.Media;
using Beutl.ProjectSystem;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.AutoSplitTab.ViewModels;

// One of the elements that are analyzed together.
public sealed class AutoSplitItemViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];

    internal AutoSplitItemViewModel(
        Element element, AutoSplitKind kind, IAutoSplitAnalysis analysis, IReadOnlyReactiveProperty<MediaTime>? currentTime)
    {
        Element = element;
        Kind = kind;
        Analysis = analysis;
        CurrentTime = currentTime;
        Name = ToolTabHeaderHelper.ObserveElementLabel(element).ToReadOnlyReactivePropertySlim(string.Empty).AddTo(_disposables)!;
        IsReading = IsWaiting.CombineLatest(analysis.IsBusy, (waits, isBusy) => waits || (isBusy && !analysis.HasResult))
            .ToReadOnlyReactivePropertySlim().AddTo(_disposables);
        Observable.Merge(
                IsWaiting.Select(_ => Unit.Default), analysis.IsBusy.Select(_ => Unit.Default), analysis.Progress.Select(_ => Unit.Default),
                analysis.Status.Select(_ => Unit.Default))
            .Subscribe(_ => Update()).AddTo(_disposables);
    }

    public Element Element { get; }

    public AutoSplitKind Kind { get; }

    public IAutoSplitAnalysis Analysis { get; }

    public IReadOnlyReactiveProperty<MediaTime>? CurrentTime { get; }

    public IReadOnlyReactiveProperty<string> Name { get; }

    // Whether its turn to be analyzed is still to come.
    public ReactivePropertySlim<bool> IsWaiting { get; } = new();

    // From the time it waits until it has a result.
    public IReadOnlyReactiveProperty<bool> IsReading { get; }

    // Whether it is the one of several that is shown large.
    public ReactivePropertySlim<bool> IsOpen { get; } = new();

    public ReactivePropertySlim<bool> HasFailed { get; } = new();

    // What was found in it, or how far it is.
    public ReactivePropertySlim<string> Note { get; } = new("");

    // Why it could not be read.
    public ReactivePropertySlim<string?> NoteTip { get; } = new();

    private void Update()
    {
        HasFailed.Value = Analysis.HasFailed;
        NoteTip.Value = Analysis.HasFailed ? Analysis.Status.Value : null;
        Note.Value = IsWaiting.Value ? Strings.AutoSplit_Waiting
            : Analysis.HasFailed ? Strings.AutoSplit_Unreadable
            : IsReading.Value ? string.Format(Strings.AutoSplit_Analyzing, Analysis.Progress.Value)
            : !Analysis.HasResult ? ""
            : Kind == AutoSplitKind.Cuts ? Analysis.FoundCount == 0 ? Strings.AutoSplit_NoCuts : string.Format(Strings.CutDetection_Summary, Analysis.FoundCount)
            : Analysis.FoundCount == 0 ? Strings.AutoSplit_NoSilence
            : string.Format(Strings.AutoSplit_Silences, Analysis.FoundCount, Analysis.FoundSeconds);
    }

    public void Dispose()
    {
        _disposables.Dispose();
        Analysis.Dispose();
    }
}
