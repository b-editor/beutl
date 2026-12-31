using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.SubjectFraming;

// The button that has a video or an image follow the people in it. It is only there while the frame leaves out a part of the picture, or would
// if the picture filled it.
internal sealed class FitSubjectViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly Drawable _drawable;
    private readonly Scene _scene;
    private readonly SubjectFramingSession _session;
    private readonly IEditorSelection? _selection;
    private readonly IEditorClock? _clock;

    private FitSubjectViewModel(Drawable drawable, Scene scene, SubjectFramingSession session, IEditorSelection? selection, IEditorClock? clock)
    {
        (_drawable, _scene, _session, _selection, _clock) = (drawable, scene, session, selection, clock);
        IsShown.DisposeWith(_disposables);
        drawable.Edited += OnEdited;
        session.SizesChanged += Update;
        Disposable.Create(() =>
        {
            drawable.Edited -= OnEdited;
            session.SizesChanged -= Update;
        }).DisposeWith(_disposables);
        scene.FrameSize.GetObservable().Subscribe(_ => Update()).DisposeWith(_disposables);
    }

    public ReactivePropertySlim<bool> IsShown { get; } = new();

    // Null where nothing can follow anybody, as in the window of a template.
    public static FitSubjectViewModel? Create(Drawable drawable, IServiceProvider services)
        => services.GetService<SubjectFramingSession>() is { } session && services.GetService<Scene>() is { } scene
            ? new FitSubjectViewModel(drawable, scene, session, services.GetService<IEditorSelection>(), services.GetService<IEditorClock>())
            : null;

    public void Start(FramingWay way) => _session.Start([.. FindElements().Where(element => ElementEditability.IsEditable(element, _scene) && _session.CanFit(element))], way);

    // Whether there is anybody else at the present time, whom the picture could follow in place of the one that it does.
    public bool CanPickPerson
        => _clock is { } clock && FindElements() is [Element element] && _session.FindPeople(element, clock.CurrentTime.Value).Count > 0;

    public void PickPerson()
    {
        if (FindElements() is [Element element]) _session.StartPicking(element);
    }

    public void Dispose() => _disposables.Dispose();

    private void OnEdited(object? sender, EventArgs e) => Update();

    private void Update() => IsShown.Value = FindElements().Any(_session.CanFit);

    // Several that are selected are edited through a copy, which is in no scene.
    private Element[] FindElements()
        => _drawable.FindHierarchicalParent<Element>() is not { } element ? []
            // In an element with several pictures it is the first one that is moved.
            : _scene.Children.Contains(element) ? FramedMedia.Find(_scene, element)?.Drawable == _drawable ? [element] : []
            : [.. _selection?.SelectedElements.AsEnumerable() ?? []];
}
