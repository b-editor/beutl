using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// The inputs of the scene that a placement shows, in the order of the scene, each with the value it has in this placement.
// Without a scene or without inputs it has no fields.
internal sealed class PlacedSceneInputsSectionViewModel : FieldsSectionViewModel
{
    private readonly SceneDrawable _placement;
    private readonly IServiceProvider _services;
    private readonly List<PlacedSceneInputViewModel> _inputs = [];
    private readonly SerialDisposable _clock = new();
    private readonly Project? _project;
    private Scene? _scene;

    public PlacedSceneInputsSectionViewModel(SceneDrawable placement, IServiceProvider services) : base(Strings.SceneInputs, [])
    {
        _placement = placement;
        _services = services;
        _project = placement.FindHierarchicalParent<Project>();
        placement.ReferencedScene.Edited += OnReferenceChanged;
        placement.OffsetPosition.Edited += OnTimingEdited;
        placement.InputValues.CollectionChanged += OnValuesChanged;
        placement.InputValues.Edited += OnValuesEdited;
        if (_project is not null) _project.Items.CollectionChanged += OnReferenceChanged;
        FollowClock();
        FollowScene();
    }

    // Raised when a field came or went, as the section shows only while it has some.
    public event EventHandler? FieldsChanged;

    // It decides itself what it shows.
    public override void Show(Func<IPropertyEditorContext, bool> shows)
    {
    }

    public void TakeServices()
    {
        FollowClock();
        foreach (PlacedSceneInputViewModel input in _inputs)
            input.TakeServices();
    }

    public override void Dispose()
    {
        _placement.ReferencedScene.Edited -= OnReferenceChanged;
        _placement.OffsetPosition.Edited -= OnTimingEdited;
        _placement.InputValues.CollectionChanged -= OnValuesChanged;
        _placement.InputValues.Edited -= OnValuesEdited;
        if (_project is not null) _project.Items.CollectionChanged -= OnReferenceChanged;
        _clock.Dispose();
        LeaveScene();
        Fields.Clear();
        foreach (PlacedSceneInputViewModel input in _inputs)
            Remove(input);
        _inputs.Clear();
    }

    private void FollowClock()
        => _clock.Disposable = _services.GetService<IEditorClock>()?.CurrentTime.Subscribe(_ => RefreshDerived());

    // An input can read another one, whose value here is the placement's.
    private void OnValuesEdited(object? sender, EventArgs e) => RefreshDerived();

    private void RefreshDerived()
    {
        foreach (PlacedSceneInputViewModel input in _inputs)
            input.RefreshDerived();
    }

    private void OnReferenceChanged(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(FindScene(), _scene)) FollowScene();
    }

    private Scene? FindScene() => SceneReference.Find(_placement, _placement.ReferencedScene);

    private void FollowScene()
    {
        LeaveScene();
        _scene = FindScene();
        if (_scene is not null)
        {
            _scene.Inputs.CollectionChanged += OnInputsChanged;
            _scene.Start.Edited += OnTimingEdited;
        }

        UpdateInputs();
    }

    private void LeaveScene()
    {
        if (_scene is null) return;

        _scene.Inputs.CollectionChanged -= OnInputsChanged;
        _scene.Start.Edited -= OnTimingEdited;
        _scene = null;
    }

    private void OnInputsChanged(object? sender, EventArgs e) => UpdateInputs();

    // The field of an input that stays is kept, with what is being edited in it.
    private void UpdateInputs()
    {
        PlacedSceneInputViewModel[] previous = [.. _inputs];
        PlacedSceneInputViewModel[] current = _scene is not { } scene
            ? []
            : [.. scene.Inputs.Select(input => Array.Find(previous, item => ReferenceEquals(item.Input, input)) ?? Create(scene, input))];
        _inputs.Clear();
        _inputs.AddRange(current);
        UpdateFields();
        foreach (PlacedSceneInputViewModel input in previous.Except(current))
            Remove(input);
    }

    private PlacedSceneInputViewModel Create(Scene scene, SceneInput input)
    {
        var item = new PlacedSceneInputViewModel(_placement, scene, input, _services);
        item.EditorReplaced += OnEditorReplaced;
        return item;
    }

    private void Remove(PlacedSceneInputViewModel input)
    {
        input.EditorReplaced -= OnEditorReplaced;
        input.Dispose();
    }

    private void OnEditorReplaced(object? sender, PropertyEditorViewModel? previous)
    {
        UpdateFields();
        previous?.Dispose();
    }

    // An input whose value is of a type that is missing has no editor.
    private void UpdateFields()
    {
        Fields.Update([.. _inputs.Select(input => input.Editor).OfType<PropertyEditorViewModel>()]);
        FieldsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnValuesChanged(object? sender, EventArgs e)
    {
        foreach (PlacedSceneInputViewModel input in _inputs.ToArray())
            input.Update();
    }

    private void OnTimingEdited(object? sender, EventArgs e)
    {
        foreach (PlacedSceneInputViewModel input in _inputs)
            input.Refresh();
    }
}
