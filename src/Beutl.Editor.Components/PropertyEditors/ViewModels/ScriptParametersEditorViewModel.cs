using System.Collections.Specialized;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Graphics;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// An editor with a title of its own, so that it makes a section of a panel.
internal interface ISectionEditorViewModel;

// The parameters of a script, a field each, which has the name of the parameter and the ordinary editor of its value.
internal sealed class ScriptParametersEditorViewModel
    : PropertyEditorViewModel<ICoreList<ScriptParameter>>, INestedFieldsEditorViewModel, ISectionEditorViewModel
{
    private static readonly Type[] s_shaderTypes =
    [
        typeof(NumberScriptParameter), typeof(ColorScriptParameter), typeof(PointScriptParameter), typeof(BooleanScriptParameter),
    ];

    private static readonly Type[] s_types = [.. s_shaderTypes, typeof(TextScriptParameter), typeof(ImageScriptParameter)];

    private readonly List<ScriptParameterFieldViewModel> _items = [];

    public ScriptParametersEditorViewModel(IPropertyAdapter<ICoreList<ScriptParameter>> property) : base(property)
    {
        Language = property.GetAttributes().OfType<ScriptParametersAttribute>().FirstOrDefault()?.Language ?? ScriptLanguage.CSharp;
        List.CollectionChanged += OnCollectionChanged;
    }

    public ScriptLanguage Language { get; }

    // What a parameter can hold there: a shader takes numbers alone.
    public IReadOnlyList<Type> Types => Language == ScriptLanguage.CSharp ? s_types : s_shaderTypes;

    public CoreList<IPropertyEditorContext> Fields { get; } = [];

    internal IListProperty<ScriptParameter> List => (IListProperty<ScriptParameter>)PropertyAdapter.GetEngineProperty()!;

    public IPropertyEditorContext? Find(CoreObject target, string? propertyName)
        => _items.Find(item => EngineObjectPropertyViewModel.Holds(item.Parameter, target))?.Editor;

    // Adds a parameter under a name that is free, and gives it back, as its name is what one sets first.
    public ScriptParameter? Add(Type type)
    {
        if (!IsElementEditable) return null;

        var parameter = (ScriptParameter)Activator.CreateInstance(type)!;
        parameter.Name.Value = FindFreeName();
        List.Add(parameter);
        Commit();
        return parameter;
    }

    public void Delete(ScriptParameter parameter)
    {
        // As in other lists, one that could not be loaded can go while nothing else can be edited.
        if (!CanDelete(parameter) || !List.Remove(parameter)) return;

        CompleteElementRepair();
        Commit();
    }

    public bool CanDelete(ScriptParameter parameter) => IsElementEditable || CanReplace(parameter);

    public void Move(ScriptParameter parameter, int offset)
    {
        if (!CanMove(parameter, offset)) return;

        int index = List.IndexOf(parameter);
        List.Move(index, index + offset);
        Commit();
    }

    public bool CanMove(ScriptParameter parameter, int offset)
        => IsElementEditable && List.IndexOf(parameter) is >= 0 and var index && index + offset >= 0 && index + offset < List.Count;

    public bool CanRename => IsElementEditable;

    public void Rename(ScriptParameter parameter, string? name)
    {
        name = name?.Trim();
        if (!CanRename || string.IsNullOrEmpty(name) || name == parameter.Name.Value) return;

        parameter.Name.Value = name;
        Commit();
    }

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (IsDisposed || visitor is not IServiceProvider) return;

        foreach (ScriptParameterFieldViewModel item in _items)
            item.TakeServices();
        UpdateItems();
    }

    protected override void Dispose(bool disposing)
    {
        List.CollectionChanged -= OnCollectionChanged;
        Fields.Clear();
        foreach (ScriptParameterFieldViewModel item in _items)
            Remove(item);
        _items.Clear();
        base.Dispose(disposing);
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateItems();

    // The field of a parameter that stays is kept, with what is being edited in it.
    private void UpdateItems()
    {
        ScriptParameterFieldViewModel[] previous = [.. _items];
        ScriptParameterFieldViewModel[] current =
            [.. List.Select(parameter => Array.Find(previous, item => ReferenceEquals(item.Parameter, parameter)) ?? Create(parameter))];
        _items.Clear();
        _items.AddRange(current);
        UpdateFields();
        foreach (ScriptParameterFieldViewModel item in previous.Except(current))
            Remove(item);
    }

    private ScriptParameterFieldViewModel Create(ScriptParameter parameter)
    {
        var item = new ScriptParameterFieldViewModel(this, parameter);
        item.EditorReplaced += OnEditorReplaced;
        return item;
    }

    private void Remove(ScriptParameterFieldViewModel item)
    {
        item.EditorReplaced -= OnEditorReplaced;
        item.Dispose();
    }

    private void OnEditorReplaced(object? sender, PropertyEditorViewModel? previous)
    {
        UpdateFields();
        previous?.Dispose();
    }

    private void UpdateFields() => Fields.Update([.. _items.Select(item => item.Editor).OfType<PropertyEditorViewModel>()]);

    private string FindFreeName()
    {
        IEnumerable<ScriptParameter> parameters = List;
        // The new one joins the scripts of the other elements that are edited with this one, too.
        if (List.GetOwnerObject() is { } owner && this.GetService<MultiElementEditSession>() is { } session)
        {
            parameters = parameters.Concat(session.FindEditableTargets(owner)
                .SelectMany(target => target.Properties.OfType<IListProperty<ScriptParameter>>())
                .SelectMany(list => list));
        }

        HashSet<string> taken = [.. parameters.Select(parameter => parameter.Name.Value)];
        return Enumerable.Range(1, int.MaxValue).Select(number => $"parameter{number}").First(name => !taken.Contains(name));
    }
}
