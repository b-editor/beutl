using Avalonia.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.Components.SubjectFraming;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using PixelSize = Beutl.Media.PixelSize;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;
using Vector = Avalonia.Vector;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// A shape that the frame can take, with the size that is usual for it.
internal sealed record SceneFrameShape(string Ratio, PixelSize Size)
{
    public string SizeText { get; } = $"{Size.Width} \u00d7 {Size.Height}";

    public static IReadOnlyList<SceneFrameShape> All { get; } =
    [
        new("16:9", new PixelSize(1920, 1080)),
        new("9:16", new PixelSize(1080, 1920)),
        new("1:1", new PixelSize(1080, 1080)),
        new("4:5", new PixelSize(1080, 1350)),
        new("21:9", new PixelSize(2560, 1080)),
    ];
}

// The settings of the scene, which the property tab shows while no element is selected. A change applies at once. Those that
// return whether they changed something leave the scene as it is when they are given what it cannot be.
internal sealed class ScenePanelViewModel : IDisposable
{
    private static readonly MediaTime s_defaultElementLength = MediaTime.FromSeconds(5);
    private readonly CompositeDisposable _disposables = [];
    private readonly CancellationTokenSource _closed = new();
    private readonly IEditorContext _editorContext;
    private readonly Scene _scene;
    private readonly IEditorClock? _clock;
    private readonly HistoryManager? _history;
    private readonly ITimelineOptionsProvider? _timeline;

    public ScenePanelViewModel(IEditorContext editorContext, Scene scene, IObservable<bool> isShown)
    {
        _editorContext = editorContext;
        _scene = scene;
        _clock = editorContext.GetService<IEditorClock>();
        _history = editorContext.GetService<HistoryManager>();
        _timeline = editorContext.GetService<ITimelineOptionsProvider>();

        Name = scene.Name.GetObservable()
            .Select(name => string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(scene.Uri?.LocalPath) ?? "" : name)
            .ToReadOnlyReactivePropertySlim("")
            .DisposeWith(_disposables);
        FrameSize = Follow(scene.FrameSize);
        AspectRatio = scene.FrameSize.GetObservable()
            .Select(size => AspectRatioText.Format(size.Width, size.Height))
            .ToReadOnlyReactivePropertySlim("")
            .DisposeWith(_disposables);
        FrameRate = scene.FrameRate.GetObservable()
            .Select(FrameRateText.Format)
            .ToReadOnlyReactivePropertySlim("")
            .DisposeWith(_disposables);
        Start = Follow(scene.Start);
        Duration = Follow(scene.Duration);
        MasterVolume = Follow(scene.MasterVolume);
        ChannelLayout = Follow(scene.ChannelLayout);
        SampleRate = Follow(scene.SampleRate);
        LayerCount = (_timeline?.Options.Select(options => options.MaxLayerCount) ?? Observable.Return(0))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        Position = (_clock is null
                ? Observable.Return<MediaTime?>(null)
                : _clock.CurrentTime.CombineLatest(scene.Start.GetObservable(), MediaTime? (time, start) => time - start))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        IObservable<int> elements = scene.Children.CollectionChangedAsObservable().Select(_ => 0).StartWith(0);
        IsEmpty = elements.Select(_ => scene.Children.Count == 0)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        // An element says nothing to the scene when it moves, so this looks again after each edit, while someone sees it.
        IObservable<int> edits = _history?.StateChanged.ObserveOnUIDispatcher().Select(_ => 0) ?? Observable.Empty<int>();
        CanFitDuration = isShown
            .Select(shown => shown
                ? elements.Merge(edits).CombineLatest(Start, Duration, (_, _, duration) => FindFittingDuration() is { } fitting && fitting != duration)
                : Observable.Empty<bool>())
            .Switch()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        CanCopy = IsEmpty.Select(isEmpty => !isEmpty && editorContext.GetService<ISceneShapeCopier>() is not null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        Inputs = new SceneInputListViewModel(editorContext, scene).DisposeWith(_disposables);

        ReadOnlyReactivePropertySlim<T> Follow<T>(IProperty<T> property)
            => property.GetObservable().ToReadOnlyReactivePropertySlim(property.Value).DisposeWith(_disposables);
    }

    public ReadOnlyReactivePropertySlim<string> Name { get; }

    public ReadOnlyReactivePropertySlim<PixelSize> FrameSize { get; }

    // The shape of the frame, also of one that is not among SceneFrameShape.All.
    public ReadOnlyReactivePropertySlim<string> AspectRatio { get; }

    public ReadOnlyReactivePropertySlim<string> FrameRate { get; }

    public IReadOnlyList<string> FrameRates => FrameRateText.Presets;

    public ReadOnlyReactivePropertySlim<MediaTime> Start { get; }

    public ReadOnlyReactivePropertySlim<MediaTime> Duration { get; }

    // Where the playhead is from the start of the scene, which can be outside the scene.
    public ReadOnlyReactivePropertySlim<MediaTime?> Position { get; }

    public ReadOnlyReactivePropertySlim<float> MasterVolume { get; }

    public ReadOnlyReactivePropertySlim<SpeakerLayout> ChannelLayout { get; }

    public ReadOnlyReactivePropertySlim<int> SampleRate { get; }

    public ReadOnlyReactivePropertySlim<int> LayerCount { get; }

    // Whether the scene has no element yet.
    public ReadOnlyReactivePropertySlim<bool> IsEmpty { get; }

    // Whether the scene ends before or after its last element does.
    public ReadOnlyReactivePropertySlim<bool> CanFitDuration { get; }

    // Whether a copy of the scene can be made in a frame of another shape, for which there has to be something in it.
    public ReadOnlyReactivePropertySlim<bool> CanCopy { get; }

    public SceneInputListViewModel Inputs { get; }

    // How far the panel was scrolled when it was seen last. The inputs lie below the settings, so a person who comes back to
    // them finds them there.
    public Vector ScrollOffset { get; set; }

    public Task<bool> SetFrameSizeAsync(PixelSize size)
        => ApplyAsync(size is { Width: > 0, Height: > 0 }, settings => settings with { FrameSize = size });

    public Task<bool> SetFrameRateAsync(string? text)
    {
        Rational? rate = FrameRateText.Parse(text);
        return ApplyAsync(rate is { Numerator: > 0, Denominator: > 0 }, settings => settings with { FrameRate = rate!.Value });
    }

    public Task<bool> SetStartAsync(string? text)
        => ApplyAsync(
            TimeText.TryParseStart(text, _scene.Start.Value, _scene.GetFrameRate(), out MediaTime start) && start >= MediaTime.Zero,
            settings => settings with { Start = start });

    // A time under two ticks snaps to frame zero, which is no duration.
    public Task<bool> SetDurationAsync(string? text)
        => ApplyAsync(
            TimeText.TryParse(text, _scene.Duration.Value, _scene.GetFrameRate(), out MediaTime duration) && duration > MediaTime.Zero,
            settings => settings with { Duration = duration });

    public Task<bool> FitDurationAsync()
    {
        MediaTime? fitting = FindFittingDuration();
        return ApplyAsync(fitting is not null, settings => settings with { Duration = fitting!.Value });
    }

    public Task<bool> SetChannelLayoutAsync(SpeakerLayout layout)
        => ApplyAsync(true, settings => settings with { ChannelLayout = layout });

    public Task<bool> SetSampleRateAsync(int rate)
        => ApplyAsync(rate > 0, settings => settings with { SampleRate = rate });

    // Heard while the field is still dragged, as the player reads the volume with each buffer. Returns the volume there is now.
    public float PreviewMasterVolume(float volume)
    {
        if (volume >= 0) _scene.MasterVolume.Value = volume;
        return _scene.MasterVolume.Value;
    }

    public void ConfirmMasterVolume() => _history?.Commit(CommandNames.ChangeSceneSettings);

    // How the timeline looks is no part of the scene, so this cannot be undone.
    public bool SetLayerCount(int count)
    {
        if (count <= 0 || _timeline is not { Options: { } options } || options.Value.MaxLayerCount == count) return false;

        options.Value = options.Value with { MaxLayerCount = count };
        return true;
    }

    // Moves the playhead to the frame of the scene that shows position, which is counted from the start of the scene.
    public void Seek(MediaTime position)
        => _clock?.Seek(ElementTimeLineViewModel.FindFrame(_scene.GetFrameRate(), _scene.Start.Value, _scene.Duration.Value, position));

    // The new text is selected, so that the tab shows its properties next, and edited in the preview.
    public Task AddTextAsync()
    {
        (MediaTime start, int layer) = PlayheadPlacement.Find(_editorContext, _scene);
        return ElementAdding.AddAndSelectAsync(_editorContext, PlayheadPlacement.SkipLockedLayers(LibraryElementDescription.Create(
            _editorContext.GetService<LibraryService>(), libraryItemId: null, typeof(TextBlock), start, s_defaultElementLength, layer)), editsText: true);
    }

    public Task ImportMediaAsync(Control target, CaptionTemplateChooser captionChooser)
        => MediaImport.PickAndAddAsync(_editorContext, _scene, target, captionChooser);

    public IEnumerable<FAMenuFlyoutItem> CreateCopyItems()
        => _editorContext.GetService<ISceneShapeCopier>() is { } copier ? SceneShapeMenu.CreateItems(copier, _scene, "ScenePanel.DuplicateInOtherShape") : [];

    public void Dispose()
    {
        _closed.Cancel();
        _closed.Dispose();
        _disposables.Dispose();
    }

    private MediaTime? FindFittingDuration()
        => _scene.Children.Count > 0 && _scene.Children.Max(element => element.Range.End) - _scene.Start.Value is var duration
            && duration > MediaTime.Zero
                ? duration
                : null;

    private async Task<bool> ApplyAsync(bool isPossible, Func<SceneSettings, SceneSettings> change)
        => isPossible && !_disposables.IsDisposed
            && await SceneSettingsEdits.ApplyAsync(_editorContext, _scene, change, _closed.Token);
}
