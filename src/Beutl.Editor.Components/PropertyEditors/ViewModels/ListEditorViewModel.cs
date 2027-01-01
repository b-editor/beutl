using System.Collections.Specialized;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public interface IListItemAccessor
{
    int Index { get; }

    System.Collections.IList List { get; }
}

public sealed class ListItemAccessorImpl<T> : IPropertyAdapter<T>, IListItemAccessor
{
    private readonly ReactivePropertySlim<T?> _inner = new();

    public ListItemAccessorImpl(int index, T? item, IList<T?> list)
    {
        Index = index;
        _inner.Value = item;
        List = list;
    }

    public IList<T?> List { get; }

    System.Collections.IList IListItemAccessor.List => (System.Collections.IList)List;

    public Type ImplementedType => throw new InvalidOperationException();

    public Type PropertyType => typeof(T);

    public string DisplayName => "";

    public bool IsReadOnly => false;

    public int Index { get; set; }

    // Runs before the item is set in the list.
    internal Action? BeforeWrite { get; init; }

    public string? Description => null;

    public object? GetDefaultValue()
    {
        return default(T);
    }

    public IObservable<T?> GetObservable()
    {
        return _inner;
    }

    public T? GetValue()
    {
        return _inner.Value;
    }

    public void SetValue(T? value)
    {
        BeforeWrite?.Invoke();
        List[Index] = value;
    }

    public void OnItemChanged(T? value)
    {
        _inner.Value = value;
    }
}

public interface IListItemEditorViewModel : IJsonSerializable
{
    void OnDeleteRequested();
}

public interface IListEditorViewModel
{
    Type ItemType { get; }

    bool IsListNull { get; }

    bool IsDisposed { get; }

    void MoveItem(int oldIndex, int newIndex);

    void Initialize();

    void Delete();

    void AddItem(Type type);

    void AddItem(Type type, string? libraryItemId);
}

public sealed class ListItemEditorViewModel<TItem> : IDisposable, IListItemEditorViewModel
{
    public ListItemEditorViewModel(ListEditorViewModel<TItem> parent, ListItemAccessorImpl<TItem?> itemAccessor, IPropertyEditorFactory factory)
    {
        Parent = parent;
        ItemAccessor = itemAccessor;

        if (factory.CreateListItemEditor(itemAccessor) is { } context)
        {
            Context = context;
        }

        // An item that takes the place of another keeps its row, which then tells of the new item.
        IsShown = itemAccessor.GetObservable()
            .Select(item => PropertyEditorScope.ObserveShows(item))
            .Switch()
            .ToReadOnlyReactivePropertySlim(true);
    }

    // False for an item of an object that stands for those of several others when one of them holds none in its place.
    public ReadOnlyReactivePropertySlim<bool> IsShown { get; }

    public ListEditorViewModel<TItem> Parent { get; }

    public ListItemAccessorImpl<TItem?> ItemAccessor { get; }

    public IPropertyEditorContext? Context { get; }

    public void Dispose()
    {
        Context?.Dispose();
        IsShown.Dispose();
    }

    public void OnDeleteRequested()
    {
        Parent.RemoveItem(ItemAccessor.Index);
    }

    public void ReadFromJson(JsonObject json)
    {
        Context?.ReadFromJson(json);
    }

    public void WriteToJson(JsonObject json)
    {
        Context?.WriteToJson(json);
    }
}

public sealed class ListEditorViewModel<TItem> : PropertyEditorViewModel, IListEditorViewModel
{
    private static readonly NotifyCollectionChangedEventArgs s_resetCollectionChanged =
        new(NotifyCollectionChangedAction.Reset);

    private INotifyCollectionChanged? _incc;

    public ListEditorViewModel(IPropertyAdapter property)
        : base(property)
    {
        List = property.GetObservable()
            .Select(x => x as IList<TItem?>)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        IsExpanded.Skip(1)
            .Take(1)
            // Creating the items uses IPropertyEditorFactory, so wait until Accept delivers the ExtensionProvider.
            .SelectMany(_ => ObserveExtensionProvider().Take(1))
            .Subscribe(_ =>
                List.Subscribe(list =>
                    {
                        if (_incc != null)
                        {
                            _incc.CollectionChanged -= OnCollectionChanged;
                            _incc = null;

                            OnCollectionChanged(s_resetCollectionChanged);
                        }

                        if (list is INotifyCollectionChanged incc)
                        {
                            _incc = incc;
                            _incc.CollectionChanged += OnCollectionChanged;
                            var args = new NotifyCollectionChangedEventArgs(
                                action: NotifyCollectionChangedAction.Add,
                                changedItems: list.ToArray(),
                                startingIndex: 0);
                            OnCollectionChanged(args);
                        }
                    })
                    .DisposeWith(Disposables))
            .DisposeWith(Disposables);
    }

    public Type ItemType => typeof(TItem);

    public bool IsListNull => List.Value == null;

    public ReadOnlyReactivePropertySlim<IList<TItem?>?> List { get; }

    public CoreList<ListItemEditorViewModel<TItem>> Items { get; } = [];

    public ReactivePropertySlim<bool> IsExpanded { get; } = new(false);

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnCollectionChanged(e);
    }

    private void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        void Added(int index, TItem? obj)
        {
            var visitor = new ChildVisitor(this);
            var itemAccessor = new ListItemAccessorImpl<TItem?>(index, obj, List.Value!)
            {
                BeforeWrite = () => PlacedSceneInputEdits.Prepare(this),
            };
            var item = new ListItemEditorViewModel<TItem>(this, itemAccessor, this.GetRequiredService<IPropertyEditorFactory>());

            item.Context?.Accept(visitor);
            if (item.Context is PropertyEditorViewModel editor)
                editor.Own(editor.ObservePreviewing().Skip(1).Subscribe(PreviewWithItem));
            Items.Insert(index, item);
        }

        void Removed(int index)
        {
            ListItemEditorViewModel<TItem> item = Items[index];
            Items.RemoveAt(index);
            item.Dispose();
        }

        void UpdateIndex(int start)
        {
            for (int i = start; i < Items.Count; i++)
            {
                Items[i].ItemAccessor.Index = i;
            }
        }

        int index;
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                index = e.NewStartingIndex;
                foreach (TItem? item in e.NewItems!)
                {
                    Added(index++, item);
                }

                UpdateIndex(index);
                break;

            case NotifyCollectionChangedAction.Remove:
                index = e.OldStartingIndex;
                for (int i = e.OldItems!.Count - 1; i >= 0; --i)
                {
                    Removed(index + i);
                }

                UpdateIndex(index);
                break;

            case NotifyCollectionChangedAction.Replace:
                index = e.NewStartingIndex;
                for (int i = 0; i < e.NewItems!.Count; i++)
                {
                    Items[index].ItemAccessor.OnItemChanged(List.Value![index]);
                    index++;
                }

                break;

            case NotifyCollectionChangedAction.Move:
                int newIndex = e.NewStartingIndex;
                if (newIndex > e.OldStartingIndex)
                {
                    newIndex += e.OldItems!.Count;
                }

                Items.MoveRange(e.OldStartingIndex, e.NewItems!.Count, newIndex);

                UpdateIndex(0);
                break;

            case NotifyCollectionChangedAction.Reset:
                for (int i = Items.Count - 1; i >= 0; i--)
                {
                    ListItemEditorViewModel<TItem> item = Items[i];
                    Items.RemoveAt(i);
                    item.Dispose();
                }

                break;
        }
    }

    // A preview of an item is one of the list, which a placement that got its value from it goes by.
    private void PreviewWithItem(bool previewing)
    {
        if (IsDisposed) return;

        if (previewing) BeginPreview();
        else EndPreview(confirmed: true);
    }

    public void Initialize()
    {
        // Clearing the list can discard items that could not be loaded, which repairs the element.
        if (!CanReplace(List.Value)) return;

        if (List.Value == null)
        {
            Type listType = PropertyAdapter.PropertyType;
            if (PropertyAdapter.IsReadOnly)
                throw new InvalidOperationException("読み取り専用です。");

            if (listType.IsInterface || listType.IsAbstract)
                throw new InvalidOperationException("抽象型を初期化できません。");

            var list = Activator.CreateInstance(listType) as IList<TItem>;

            IPropertyAdapter prop = PropertyAdapter;

            PlacedSceneInputEdits.Prepare(this);
            prop.SetValue(list);
        }
        else if (List.Value.Count > 0)
        {
            PlacedSceneInputEdits.Prepare(this);
            List.Value.Clear();
        }

        CompleteElementRepair();
        Commit();
    }

    public void Delete()
    {
        if (!CanReplace(List.Value)) return;
        if (List.Value != null)
        {
            if (PropertyAdapter.IsReadOnly)
                throw new InvalidOperationException("読み取り専用です。");

            PlacedSceneInputEdits.Prepare(this);
            PropertyAdapter.SetValue(null);
            CompleteElementRepair();
            Commit();
        }
    }

    public override void Reset()
    {
        if (HasExpression.Value) return;
        try
        {
            Initialize();
        }
        catch (InvalidOperationException)
        {
        }
    }

    public void AddItem(Type type)
        => AddItem(type, null);

    public void AddItem(Type type, string? libraryItemId)
    {
        if (LibraryItemFactory.CreateInstance(
                this.GetService<Beutl.Services.LibraryService>(), libraryItemId, type) is TItem item)
        {
            AddItem(item);
        }
    }

    public void AddItem(TItem? item)
    {
        if (!IsElementEditable) return;
        PlacedSceneInputEdits.Prepare(this);
        List.Value!.Add(item);
        Commit();
    }

    public void RemoveItem(int index)
    {
        // Removing an item that could not be loaded repairs the element; removing another one is an ordinary edit.
        if (!IsElementEditable
            && !CanReplace(List.Value is { } list && index >= 0 && index < list.Count ? list[index] : null))
        {
            return;
        }

        PlacedSceneInputEdits.Prepare(this);
        List.Value!.RemoveAt(index);
        CompleteElementRepair();
        Commit();
    }

    public void MoveItem(int oldIndex, int newIndex) => MoveItems([(oldIndex, newIndex)]);

    // One after the other, as one step of the history.
    internal void MoveItems(IReadOnlyList<(int OldIndex, int NewIndex)> moves)
    {
        if (!IsElementEditable) return;
        PlacedSceneInputEdits.Prepare(this);
        foreach ((int oldIndex, int newIndex) in moves)
        {
            if (List.Value is ICoreList<TItem> coreList)
            {
                coreList.Move(oldIndex, newIndex);
            }
            else
            {
                var item = List.Value![oldIndex];
                List.Value!.RemoveAt(oldIndex);
                List.Value!.Insert(newIndex, item);
            }
        }

        Commit();
    }

    public override void ReadFromJson(JsonObject json)
    {
        base.ReadFromJson(json);
        try
        {
            IsExpanded.Value = (bool)json[nameof(IsExpanded)]!;
            NestedEditorContextHelper.ReadEditorArray(json, nameof(Items), Items);
        }
        catch
        {
        }
    }

    public override void WriteToJson(JsonObject json)
    {
        base.WriteToJson(json);
        try
        {
            json[nameof(IsExpanded)] = IsExpanded.Value;
            NestedEditorContextHelper.WriteEditorArray(json, nameof(Items), Items);
        }
        catch
        {
        }
    }

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        AcceptChild();
    }

    private void AcceptChild()
    {
        var visitor = new ChildVisitor(this);
        foreach (ListItemEditorViewModel<TItem> item in Items)
        {
            item.Context?.Accept(visitor);
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (_incc != null)
        {
            _incc.CollectionChanged -= OnCollectionChanged;
            _incc = null;
        }

        foreach (ListItemEditorViewModel<TItem> item in Items)
        {
            item.Dispose();
        }
    }
}
