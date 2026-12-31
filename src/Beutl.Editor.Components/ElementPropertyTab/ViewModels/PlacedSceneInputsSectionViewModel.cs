using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// The inputs of the scene that a placement shows, in the order of the scene, each with the value it has in this placement.
// A placed sound has those that the sounds of the scene use, and a placed picture the others and those that both use. An input
// that the placement has a value for stays in any case, so that it can be reverted. Without any it has no fields.
// While several elements are edited together, their placements have them in common when they are of the same scene.
internal sealed class PlacedSceneInputsSectionViewModel : FieldsSectionViewModel
{
    private readonly IScenePlacement _placement;
    // The other placements that take the edits, or null when something else stands for one of them.
    private readonly IScenePlacement[]? _others;
    private readonly IServiceProvider _services;
    private readonly List<PlacedSceneInputViewModel> _inputs = [];
    private readonly SerialDisposable _clock = new();
    private readonly Project? _project;
    private Scene? _scene;
    private SceneInputUses? _uses;

    public PlacedSceneInputsSectionViewModel(IScenePlacement placement, IServiceProvider services) : base(Strings.SceneInputs, [])
    {
        _placement = placement;
        _services = services;
        IReadOnlyList<CoreObject?> others = services.GetService<IPropertyEditorMirror>()?.FindOthers((CoreObject)placement) ?? [];
        _others = others.All(other => other?.GetType() == placement.GetType()) ? [.. others.Cast<IScenePlacement>()] : null;
        // What is shown for several elements is in none of their projects.
        _project = placement.FindHierarchicalParent<Project>() ?? services.GetService<Scene>()?.FindHierarchicalParent<Project>();
        foreach (IScenePlacement each in All)
        {
            each.ReferencedScene.Edited += OnReferenceChanged;
            foreach (IProperty property in each.TimeMapping)
                property.Edited += OnTimingEdited;
            each.InputValues.CollectionChanged += OnValuesChanged;
            each.InputValues.Edited += OnValuesEdited;
        }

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
        foreach (IScenePlacement each in All)
        {
            each.ReferencedScene.Edited -= OnReferenceChanged;
            foreach (IProperty property in each.TimeMapping)
                property.Edited -= OnTimingEdited;
            each.InputValues.CollectionChanged -= OnValuesChanged;
            each.InputValues.Edited -= OnValuesEdited;
        }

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

    private IEnumerable<IScenePlacement> All => (_others ?? []).Append(_placement);

    // Null as well when the placements are not all of one scene.
    private Scene? FindScene()
        => _others is not null && SceneReference.Find(_project, _placement.ReferencedScene) is { } scene
           && _others.All(other => ReferenceEquals(SceneReference.Find(_project, other.ReferencedScene), scene))
            ? scene
            : null;

    private void FollowScene()
    {
        LeaveScene();
        _scene = FindScene();
        if (_scene is not null)
        {
            _scene.Inputs.CollectionChanged += OnInputsChanged;
            _scene.Start.Edited += OnTimingEdited;
            _scene.Edited += OnSceneEdited;
            _uses = new SceneInputUses(_scene);
        }

        UpdateInputs();
    }

    private void LeaveScene()
    {
        if (_scene is null) return;

        _scene.Inputs.CollectionChanged -= OnInputsChanged;
        _scene.Start.Edited -= OnTimingEdited;
        _scene.Edited -= OnSceneEdited;
        _scene = null;
        _uses = null;
    }

    private void OnInputsChanged(object? sender, EventArgs e) => UpdateUses();

    private void OnSceneEdited(object? sender, EventArgs e)
    {
        if (_uses?.CanChangeWith(sender, e) == true) UpdateUses();
    }

    private void UpdateUses()
    {
        if (_scene is null) return;

        _uses = new SceneInputUses(_scene);
        UpdateInputs();
    }

    private bool Shows(SceneInput input)
        => _uses is { } uses && (_placement is SceneSound
                ? uses.IsUsedBySounds(input)
                : uses.IsUsedByPictures(input) || !uses.IsUsedBySounds(input))
            || All.Any(each => each.InputValues.Any(value => value.InputId.Value == input.Id.Value));

    // The field of an input that stays is kept, with what is being edited in it.
    private void UpdateInputs()
    {
        PlacedSceneInputViewModel[] previous = [.. _inputs];
        PlacedSceneInputViewModel[] current = _scene is not { } scene
            ? []
            : [.. scene.Inputs.Where(Shows).Select(input => Array.Find(previous, item => ReferenceEquals(item.Input, input)) ?? Create(scene, input))];
        _inputs.Clear();
        _inputs.AddRange(current);
        UpdateFields();
        foreach (PlacedSceneInputViewModel input in previous.Except(current))
            Remove(input);
    }

    private PlacedSceneInputViewModel Create(Scene scene, SceneInput input)
    {
        var item = new PlacedSceneInputViewModel(_placement, _others ?? [], scene, input, _services);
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
        UpdateInputs();
    }

    private void OnTimingEdited(object? sender, EventArgs e)
    {
        foreach (PlacedSceneInputViewModel input in _inputs)
            input.Refresh();
    }
}
