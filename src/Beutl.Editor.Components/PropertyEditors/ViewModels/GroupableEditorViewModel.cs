using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// What the audio effect, filter effect and transform editors share: a value that may be a group of
// values of its own kind, edited as a nested list, or a fallback for one that could not be read.
public abstract class GroupableEditorViewModel<T, TGroup, TFallback> : ValueEditorViewModel<T?>, IFallbackObjectViewModel, IObjectListEditorViewModel, IObjectRowViewModel
    where T : EngineObject
    where TGroup : T, new()
    where TFallback : T
{
    private ReadOnlyReactivePropertySlim<string?>? _summary;
    private ReadOnlyReactivePropertySlim<bool>? _canResetProperties;
    private ReadOnlyReactivePropertySlim<bool>? _isGroupOff;
    private ReadOnlyReactivePropertySlim<bool>? _canTurnGroupOn;

    protected GroupableEditorViewModel(IPropertyAdapter<T?> property)
        : base(property)
    {
        CanCopy = Value.Select(v => v is T and not TFallback)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        (IsFallback, ActualTypeName, FallbackMessage) = FallbackEditorHelper.ObserveFallbackInfo(Value, Disposables);

        IsGroupOrNull = Value.Select(v => v is TGroup || v == null)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        HoldsOwnObject = Value.Select(v => v is not (null or TGroup))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        ObjectName = Value.Select(v => v is null ? null : GetObjectName(v))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        IsExpanded.SkipWhile(v => !v)
            .Take(1)
            .Subscribe(_ =>
                Value.Subscribe(v =>
                {
                    Properties.Value?.Dispose();
                    Properties.Value = null;
                    Group.Value?.Dispose();
                    Group.Value = null;

                    if (v is TGroup group)
                    {
                        var prop = new EnginePropertyAdapter<ICoreList<T>>(ChildrenOf(group), group);
                        Group.Value = new ListEditorViewModel<T>(prop)
                        {
                            IsExpanded = { Value = true }
                        };
                    }
                    else if (v != null)
                    {
                        Properties.Value = new PropertiesEditorViewModel(
                            v, GetExtensionProvider(), PropertiesEditorViewModel.SurfaceOf(this));
                    }

                    AcceptChild();
                })
                .DisposeWith(Disposables))
            .DisposeWith(Disposables);

        IsEnabled = Value.Select(x => x?.IsEnabled.GetObservable() ?? Observable.ReturnThenNever(x?.IsEnabled.Value ?? false))
            .Switch()
            .ToReactiveProperty()
            .DisposeWith(Disposables);

        IsEnabled.Skip(1)
            .Subscribe(v =>
            {
                if (Value.Value is { } value && value.IsEnabled.Value != v)
                {
                    // What an expression gives is locked with the element that holds it, and a fallback that saves the
                    // JSON it was read from as it is would lose the change.
                    if (!IsElementEditable
                        || !ElementEditability.IsEditable(value.FindHierarchicalParent<Element>())
                        || value is IFallback fallback && !fallback.SavesItsMembers())
                    {
                        IsEnabled.Value = value.IsEnabled.Value;
                        return;
                    }
                    value.IsEnabled.Value = v;
                    Commit();
                }
            })
            .DisposeWith(Disposables);
    }

    public IReadOnlyReactiveProperty<bool> CanCopy { get; }

    public ReactivePropertySlim<bool> CanPaste { get; } = new();

    public IReadOnlyReactiveProperty<bool> CanSaveAsTemplate => CanCopy;

    Type? IObjectEditorCommands.TemplateBaseType => typeof(T);

    protected abstract DataFormat<string>? PasteFormat { get; }

    DataFormat<string>? IObjectEditorCommands.PasteFormat => PasteFormat;

    public ReadOnlyReactivePropertySlim<bool> IsGroupOrNull { get; }

    public IReadOnlyReactiveProperty<bool> HoldsOwnObject { get; }

    // What the object's row calls it.
    public ReadOnlyReactivePropertySlim<string?> ObjectName { get; }

    // Made for the first row that shows it. An open row says nothing, as its properties do.
    public IReadOnlyReactiveProperty<string?> Summary => _summary ??= Value
        .CombineLatest(IsExpanded, (value, expanded) => expanded ? Observable.Return<string?>(null) : ObjectSummary.Observe(value))
        .Switch()
        .ToReadOnlyReactivePropertySlim()
        .DisposeWith(Disposables);

    // Made for the first row that shows it, as well.
    public IReadOnlyReactiveProperty<bool> CanResetProperties => _canResetProperties ??= Properties
        .Select(properties => properties?.Properties.Any(editor => editor is PropertyEditorViewModel or ISharedEditorViewModel) == true)
        .ToReadOnlyReactivePropertySlim()
        .DisposeWith(Disposables);

    // Made for the first section that shows it. Of the group itself, as IsEnabled takes a change back that is not allowed.
    public IReadOnlyReactiveProperty<bool> IsGroupOff => _isGroupOff ??= Value
        .Select(value => value is TGroup ? value.IsEnabled.GetObservable() : Observable.ReturnThenNever(true))
        .Switch()
        .Select(isEnabled => !isEnabled)
        .ToReadOnlyReactivePropertySlim()
        .DisposeWith(Disposables);

    public IReadOnlyReactiveProperty<bool> CanTurnGroupOn => _canTurnGroupOn ??= Value
        .Select(value => ElementEditability.Observe(value?.FindHierarchicalParent<Element>()))
        .Switch()
        .CombineLatest(CanEditProperty, (isOpen, canEdit) => isOpen && canEdit)
        .ToReadOnlyReactivePropertySlim()
        .DisposeWith(Disposables);

    Type IObjectListEditorViewModel.ItemType => typeof(T);

    public abstract string LibraryFormat { get; }

    public virtual bool ShowsThumbnails => false;

    public virtual Func<IReadOnlyList<TargetObjectInfo>>? FindTargets => null;

    // Replacing or clearing the whole value is how the user repairs what could not be loaded, so the editor offers
    // it only then.
    public bool NeedsRepair => CanReplaceContent && (IsFallback.Value || !IsElementEditable);

    public ReactivePropertySlim<bool> IsExpanded { get; } = new();

    public ReactiveProperty<bool> IsEnabled { get; }

    public ReactivePropertySlim<PropertiesEditorViewModel?> Properties { get; } = new();

    public ReactivePropertySlim<ListEditorViewModel<T>?> Group { get; } = new();

    public IReadOnlyReactiveProperty<bool> IsFallback { get; }

    public IReadOnlyReactiveProperty<string> ActualTypeName { get; }

    public IReadOnlyReactiveProperty<string> FallbackMessage { get; }

    public IObservable<IFallback?> GetFallback() => Value.Select(value => value as IFallback);

    public IObservable<string?> GetJsonString() => FallbackHelper.GetFallbackJson(Value);

    public void SetJsonString(string? str)
    {
        T? previous = Value.Value;
        SetValue(previous, FallbackHelper.DeserializeInstance<T>(str));
    }

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        AcceptChild();
    }

    private void AcceptChild()
    {
        NestedEditorContextHelper.AcceptChildren(new ChildVisitor(this), Group.Value, Properties.Value);
    }

    protected void ChangeValue(T instance, string? commandName = null)
    {
        IsExpanded.Value = true;
        GroupedEditorHelper.SetAddedValue(this, Value.Value, instance, commandName);
    }

    public void ChangeType(Type type)
        => ChangeType(type, null);

    public void ChangeType(Type type, string? libraryItemId)
    {
        if (LibraryItemFactory.CreateInstance(this.GetService<LibraryService>(), libraryItemId, type) is T instance)
            ChangeValue(instance);
    }

    public void AddItem(Type type)
        => AddItem(type, null);

    public void AddItem(Type type, string? libraryItemId)
    {
        if (LibraryItemFactory.CreateInstance(this.GetService<LibraryService>(), libraryItemId, type) is T instance)
            AddItem(instance);
    }

    public void MakeRows()
    {
        // The editors follow the value from the first time the list is open. A single object's row starts shut.
        bool open = IsExpanded.Value;
        IsExpanded.Value = true;
        IsExpanded.Value = open || !HoldsOwnObject.Value;
    }

    public IPropertyEditorContext? FindRow(CoreObject target, string? propertyName)
    {
        // What the list itself is, for a value that has been replaced.
        if (propertyName is not null && EngineProperties.Any(property => property.Name == propertyName && ReferenceEquals(property.GetOwnerObject(), target)))
            return this;
        if (!EngineObjectPropertyViewModel.Holds(Value.Value, target)) return null;

        IsExpanded.Value = true;
        IPropertyEditorContext? found = Group.Value is { } group
            ? group.Items.Select(item => (item.Context as IObjectListEditorViewModel)?.FindRow(target, propertyName))
                .FirstOrDefault(row => row is not null)
            : EngineObjectPropertyViewModel.FindEditor(Properties.Value?.Properties ?? [], target, propertyName);
        return found ?? this;
    }

    public bool TryAddItem(object? item)
    {
        if (item is not T instance) return false;

        AddItem(instance);
        return true;
    }

    public ICoreSerializable? GetCopyTarget()
        => Value.Value is T value and not TFallback ? value : null;

    public ICoreSerializable? GetTemplateTarget() => GetCopyTarget();

    public void ResetProperties()
    {
        if (IsDisposed || !IsElementEditable || Properties.Value is not { } properties) return;

        PropertyEditorViewModel[] editors =
        [
            .. properties.Properties
                .SelectMany(editor => editor is ISharedEditorViewModel shared ? shared.Properties : [editor])
                .OfType<PropertyEditorViewModel>(),
        ];
        bool[] defers = [.. editors.Select(editor => editor.DefersCommit)];
        foreach (PropertyEditorViewModel editor in editors)
            editor.DefersCommit = true;
        try
        {
            foreach (IPropertyEditorContext editor in properties.Properties)
            {
                (editor as ISharedEditorViewModel)?.Reset();
                (editor as PropertyEditorViewModel)?.Reset();
            }
        }
        finally
        {
            foreach ((PropertyEditorViewModel editor, bool deferred) in editors.Zip(defers))
                editor.DefersCommit = deferred;
        }

        Commit();
    }

    public bool TryPasteJson(string json)
    {
        return GroupedEditorHelper.TryPasteJson(
            json, this, IsExpanded,
            Value.Value is TGroup group ? ChildrenOf(group) : null);
    }

    public bool IsTemplateGroup => Value.Value is TGroup;

    public bool ApplyTemplate(ObjectTemplateItem template)
    {
        return GroupedEditorHelper.ApplyTemplate(
            template, this, IsExpanded,
            Value.Value is TGroup,
            AddItem, ChangeValue);
    }

    public void AddItem(T instance, string? commandName = null)
    {
        // An expression decides the value: what is added would not show, and the value it gives belongs elsewhere.
        if (HasExpression.Value) return;

        // Where the elements hold values of different kinds, as when some hold none, each adds to what it holds itself.
        if (ValueDifference.Value is not null
            && Mirrors(
                (editor, _) => ((GroupableEditorViewModel<T, TGroup, TFallback>)editor).AddItem(
                    ReferenceEquals(editor, this) ? instance : (T)Mirror!.CopyValue(instance)!),
                commitName: commandName))
        {
            return;
        }

        if (!IsElementEditable)
        {
            // Nothing can be added while the element is under repair, but a value that is no group can be replaced.
            if (Value.Value is not TGroup)
            {
                ChangeValue(instance, commandName);
            }

            return;
        }

        PlacedSceneInputEdits.Prepare(this);
        TGroup group = EngineObjectGroups.GetOrCreateGroup<T, TGroup>(
            Value.Value, group => PropertyAdapter.SetValue(group), ChildrenOf, out _);
        IsExpanded.Value = true;
        IListProperty<T> children = ChildrenOf(group);
        int index = GetInsertionIndex(children, instance);
        children.Insert(index, instance);
        OnItemAdded(instance);
        Commit(commandName);

        if (Group.Value?.Items.ElementAtOrDefault(index)?.Context is GroupableEditorViewModel<T, TGroup, TFallback> vm)
        {
            vm.IsExpanded.Value = true;
        }
    }

    public virtual void AddTarget(CoreObject target)
    {
    }

    void IObjectEditorCommands.OnObjectAdded(object added)
    {
        if (added is T item) OnItemAdded(item);
    }

    // Before the step of the history that adds the item ends.
    protected virtual void OnItemAdded(T item)
    {
    }

    // A new item goes at the end by default; a transform group puts each kind in its fixed place.
    protected virtual int GetInsertionIndex(IReadOnlyList<T> children, T instance) => children.Count;

    public void SetNull()
    {
        SetValue(Value.Value, null);
    }

    // For a value that presents another object.
    public void SetTarget(T? target)
    {
        // Only the presenter's target is replaced, so check that rather than the whole value.
        if (IsDisposed || Value.Value is not IPresenter<T> presenter) return;
        if (!CanReplace(presenter.Target.Value)) return;
        PlacedSceneInputEdits.Prepare(this);
        PresenterEditorHelper.AssignTarget(presenter, target);
        CompleteElementRepair();
        Commit();
    }

    public IReadOnlyList<TargetObjectInfo> GetAvailableTargets()
        => TargetObjectSearchHelper.GetAvailableTargets<T>(this);

    public override void ReadFromJson(JsonObject json)
    {
        base.ReadFromJson(json);
        NestedEditorContextHelper.ReadNestedJson(json, IsExpanded, () => Properties.Value, () => Group.Value);
    }

    public override void WriteToJson(JsonObject json)
    {
        base.WriteToJson(json);
        NestedEditorContextHelper.WriteNestedJson(json, IsExpanded.Value, Properties.Value, Group.Value);
    }

    protected abstract IListProperty<T> ChildrenOf(TGroup group);

    protected virtual string GetObjectName(T value) => TypeDisplayHelpers.GetLocalizedName(value.GetType());

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Properties.Value?.Dispose();
        Group.Value?.Dispose();
    }
}
