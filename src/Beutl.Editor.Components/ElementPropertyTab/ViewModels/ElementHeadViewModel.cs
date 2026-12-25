using Beutl.Animation;
using Beutl.Controls;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// The first line of the element panel: what the element is, whether it is shown and locked, and when its values move.
internal sealed class ElementHeadViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly IServiceProvider _services;

    // groupCount says how much is in the element while it is a group.
    public ElementHeadViewModel(Element element, IServiceProvider services, IObservable<string?>? groupCount = null)
    {
        Element = element;
        _services = services;
        IObservable<EngineObject?> mainObject = ElementKind.ObserveMainObject(element);
        IObservable<string> kind = mainObject.Select(ElementKind.GetName);
        Name = element.Name.GetObservable()
            .CombineLatest(kind, ElementKind.GetLabel)
            .ToReadOnlyReactivePropertySlim("")
            .AddTo(_disposables);
        IsLocked = element.IsLocked.GetObservable()
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        IObservable<bool> canEdit = ElementEditability.Observe(element, services.GetService<Scene>());
        Description = Name
            .CombineLatest(kind, element.Length.GetObservable(), IsLocked, groupCount ?? Observable.ReturnThenNever<string?>(null),
                (name, what, length, locked, count) => string.Join(" ・ ", new[]
                {
                    name == what ? null : what,
                    count,
                    locked ? Strings.PropertyPanel_Locked : ElementKind.FormatLength(length),
                }.OfType<string>()))
            .ToReadOnlyReactivePropertySlim("")
            .AddTo(_disposables);
        Icon = mainObject.Select(ElementKind.GetIcon)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        Color = element.AccentColor.GetObservable()
            .Select(color => color.ToAvaColor())
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        IsEnabled = ElementVisibility.Observe(element)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        CanEdit = canEdit
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        // Locking an element that recovery protects would not be saved; unlocking one stays possible.
        CanToggleLock = IsLocked
            .CombineLatest(
                Observable.FromEventPattern(h => element.RecoveryProtectionChanged += h, h => element.RecoveryProtectionChanged -= h)
                    .Select(_ => element.IsRecoveryProtected)
                    .StartWith(element.IsRecoveryProtected),
                (locked, isProtected) => locked || !isProtected)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        TimeLine = new ElementTimeLineViewModel(element, services).AddTo(_disposables);
    }

    public Element Element { get; }

    public ReadOnlyReactivePropertySlim<string> Name { get; }

    // What the element is and how long it lasts.
    public ReadOnlyReactivePropertySlim<string> Description { get; }

    public ReadOnlyReactivePropertySlim<Icon> Icon { get; }

    // The color of the element on the timeline.
    public ReadOnlyReactivePropertySlim<Avalonia.Media.Color> Color { get; }

    public ReadOnlyReactivePropertySlim<bool> IsEnabled { get; }

    public ReadOnlyReactivePropertySlim<bool> IsLocked { get; }

    public ReadOnlyReactivePropertySlim<bool> CanEdit { get; }

    public ReadOnlyReactivePropertySlim<bool> CanToggleLock { get; }

    public ElementTimeLineViewModel TimeLine { get; }

    private IElementAttributeService? Attributes => _services.GetService<IElementAttributeService>();

    public void ToggleEnabled() => ElementVisibility.Set(Element, !IsEnabled.Value, _services);

    public void ToggleLocked() => Attributes?.SetLocked(Element, !IsLocked.Value);

    // An empty name leaves the element unnamed.
    public void Rename(string name)
    {
        name = name.Trim();
        if (CanEdit.Value && name != Element.Name.Value)
            Attributes?.SetName(Element, name);
    }

    public void Dispose() => _disposables.Dispose();
}

// When an element's values move: the times of its keyframes, or of one field's, and the playhead between its two ends.
internal sealed class ElementTimeLineViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly Element _element;
    private readonly Scene? _scene;
    private readonly IEditorClock? _clock;
    private readonly ElementKeyTimes _keyTimes;
    private readonly SerialDisposable _pointedKeys = new();
    private PropertyEditorViewModel? _pointed;

    public ElementTimeLineViewModel(Element element, IServiceProvider services)
    {
        _element = element;
        _scene = services.GetService<Scene>();
        _clock = services.GetService<IEditorClock>();
        _keyTimes = new ElementKeyTimes(element).AddTo(_disposables);
        Length = element.Length.GetObservable()
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        Position = (_clock is null
                ? Observable.Return<MediaTime?>(null)
                : _clock.CurrentTime.CombineLatest(element.Start.GetObservable(), MediaTime? (time, start) => time - start))
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        _pointedKeys.AddTo(_disposables);
        PointedTimes.AddTo(_disposables);
    }

    public IReadOnlyReactiveProperty<IReadOnlyList<MediaTime>> Times => _keyTimes.Times;

    // The keyframes of the field the pointer is on, while its value moves; null otherwise.
    public ReactivePropertySlim<IReadOnlyList<MediaTime>?> PointedTimes { get; } = new();

    public ReadOnlyReactivePropertySlim<MediaTime> Length { get; }

    // Where the playhead is from the element's start, which can be outside the element.
    public ReadOnlyReactivePropertySlim<MediaTime?> Position { get; }

    // The keyframes are read only while the line is on screen.
    public bool IsShown
    {
        get => _keyTimes.IsShown;
        set => _keyTimes.IsShown = value;
    }

    // Moves the playhead to a time counted from the element's start: to a keyframe that is there, or else to a frame that shows
    // the element, which its end does not.
    public void Seek(MediaTime position)
    {
        MediaTime start = _element.Start.Value;
        if (!Times.Value.Contains(position))
        {
            Rational rate = _scene.GetFrameRate();
            long first = start.ToFrame(rate, MidpointRounding.ToPositiveInfinity);
            long last = Math.Max((start + Length.Value).ToFrame(rate, MidpointRounding.ToPositiveInfinity) - 1, first);
            long frame = (start + position).ToFrame(rate, MidpointRounding.AwayFromZero);
            position = MediaTime.FromFrames(Math.Clamp(frame, first, last), rate) - start;
        }

        _clock?.Seek(start + position);
    }

    public void Point(PropertyEditorViewModel field, bool isPointed)
    {
        if (!isPointed && !ReferenceEquals(_pointed, field)) return;

        _pointed = isPointed ? field : null;
        // The field the pointer stays on can get and lose keyframes, as with its button.
        _pointedKeys.Disposable = isPointed && !field.IsDisposed && field.PropertyAdapter.GetEngineProperty() is { } property
            ? AnimationOperations.ObserveChanges(property).Subscribe(_ => ReadPointed())
            : null;
        ReadPointed();
    }

    public void Dispose() => _disposables.Dispose();

    private void ReadPointed()
        => PointedTimes.Value = _pointed is { IsDisposed: false } field && field.GetAnimation() is { KeyFrames.Count: > 0 } animation
            ? ReadTimes(animation)
            : null;

    private MediaTime[] ReadTimes(IKeyFrameAnimation animation)
    {
        MediaTime origin = AnimationOperations.GetTimeOrigin(animation) - _element.Start.Value;
        return [.. animation.KeyFrames.Select(key => origin + key.KeyTime.Value)];
    }
}
