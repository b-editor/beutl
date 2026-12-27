using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.ObjectPropertyTab.ViewModels;

public sealed class ObjectPropertyTabViewModel : IPinnableToolContext, IPropertyLinkSelectionHost
{
    private const int MaxCachedEditors = 7;
    private const int MaxBackStackLength = 31;
    private const string PinnedObjectJsonKey = "pinnedObjectId";
    private readonly CompositeDisposable _disposables = [];
    private readonly IEditorContext _editorContext;
    // インデックスが大きい方が新しい
    private readonly List<ObjectFieldsViewModel> _cache = new(MaxCachedEditors + 1);
    private readonly List<WeakReference<ICoreObject>> _backStack = new(MaxBackStackLength + 1);
    private readonly ConditionalWeakTable<ICoreObject, IServiceProvider> _providers = new();
    private readonly ReactivePropertySlim<bool> _canBack = new();
    private readonly ToolTabPin _pin;
    private readonly IPropertyLinkSelection? _linkSelection;
    private IHierarchical? _watchedTarget;

    public ObjectPropertyTabViewModel(IEditorContext editorContext)
    {
        _editorContext = editorContext;
        _linkSelection = editorContext.GetService<IPropertyLinkSelection>();
        _pin = new ToolTabPin(ChildContext.Select(child => child != null)).DisposeWith(_disposables);

        // Going back would change what a pinned tab shows.
        CanBack = _canBack
            .CombineLatest(_pin.IsPinned, (canBack, pinned) => canBack && !pinned)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        Header = _pin.IsPinned
            .CombineLatest(ChildContext, (pinned, child) => pinned ? child?.Target as CoreObject : null)
            .Select(ToolTabHeaderHelper.ObserveObjectLabel)
            .Switch()
            .Select(label => ToolTabHeaderHelper.Compose(Strings.Properties, label))
            .ToReadOnlyReactivePropertySlim(Strings.Properties)
            .DisposeWith(_disposables)!;

        Title = ChildContext
            .Select(child => ToolTabHeaderHelper.ObserveObjectName(child?.Target as CoreObject))
            .Switch()
            .ToReadOnlyReactivePropertySlim("")
            .DisposeWith(_disposables);

        ChildContext.Subscribe(child => WatchTarget(child?.Target as IHierarchical))
            .DisposeWith(_disposables);

        // A pinned tab outlives the property editor that opened its object, so its editors stop taking services
        // from that editor and take them from the tab, which finds the owning element itself.
        _pin.IsPinned.Where(pinned => pinned)
            .Subscribe(_ =>
            {
                if (ChildContext.Value is not { } child) return;
                _providers.Remove(child.Target);
                child.TakeServicesFrom(new ObjectServices(this, child.Target, null));
            })
            .DisposeWith(_disposables);
    }

    public ToolTabExtension Extension => ObjectPropertyTabExtension.Instance;

    IPropertyLinkSelection? IPropertyLinkSelectionHost.LinkSelection => _linkSelection;

    internal ReactiveProperty<ObjectFieldsViewModel?> ChildContext { get; } = new();

    // What the object in the tab is called.
    public ReadOnlyReactivePropertySlim<string> Title { get; }

    public IReadOnlyReactiveProperty<bool> CanBack { get; }

    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();

    public IReadOnlyReactiveProperty<string> Header { get; }

    public IReactiveProperty<bool> IsPinned => _pin.IsPinned;

    public IReadOnlyReactiveProperty<bool> HasTarget => _pin.HasTarget;

    /// <summary>
    /// Finds the tab to show <paramref name="target"/> in: the one already showing it, else an unpinned one.
    /// </summary>
    public static ObjectPropertyTabViewModel? FindReusable(IEditorContext editorContext, ICoreObject? target)
    {
        return ToolTabReuse.Find<ObjectPropertyTabViewModel>(
            editorContext,
            t => ReferenceEquals(t.ChildContext.Value?.Target, target),
            t => t.ChildContext.Value is null,
            retargetAnyOpen: true);
    }

    /// <summary>
    /// Shows <paramref name="target"/> in the tab <see cref="FindReusable"/> finds, or in a new one, and opens it.
    /// </summary>
    public static void Open(IEditorContext editorContext, ICoreObject? target, IServiceProvider? provider)
    {
        ObjectPropertyTabViewModel tab = FindReusable(editorContext, target) ?? new ObjectPropertyTabViewModel(editorContext);
        tab.NavigateCore(target, false, provider);
        editorContext.OpenToolTab(tab);
    }

    public void Back()
    {
        if (IsPinned.Value) return;

        for (int i = _backStack.Count - 2; i >= 0; i--)
        {
            WeakReference<ICoreObject> item = _backStack[i];
            if (item.TryGetTarget(out ICoreObject? obj))
            {
                IServiceProvider? provider = _providers.TryGetValue(obj, out IServiceProvider? p) ? p : null; ;
                NavigateCore(obj, true, provider);
                return;
            }
        }

        ChildContext.Value = null;
        _backStack.Clear();

        _canBack.Value = false;
    }

    public void NavigateCore(ICoreObject? obj, bool back, IServiceProvider? provider)
    {
        // Showing the same object again would only clear it for a moment, which releases a pin.
        if (obj != null && ReferenceEquals(ChildContext.Value?.Target, obj)) return;

        ChildContext.Value = null;
        WeakReference<ICoreObject> weakRef = _backStack.Find(x => x.TryGetTarget(out ICoreObject? item) && ReferenceEquals(item, obj))
            ?? new WeakReference<ICoreObject>(obj!);

        if (obj != null)
        {
            ShowEditor(obj, provider);
            TrimEditorCache();
        }

        RecordNavigation(weakRef, obj, back);
    }

    private void ShowEditor(ICoreObject obj, IServiceProvider? provider)
    {
        ObjectFieldsViewModel? result = _cache.Find(x => ReferenceEquals(x.Target, obj));

        if (result != null)
        {
            _cache.Remove(result);
        }
        else
        {
            if (provider != null)
            {
                _providers.AddOrUpdate(obj, provider);
            }
            result = new ObjectFieldsViewModel(obj, new ObjectServices(this, obj, provider));
        }

        ChildContext.Value = result;
        _cache.Add(result);
    }

    private void TrimEditorCache()
    {
        if (_cache.Count > MaxCachedEditors)
        {
            int count = _cache.Count - MaxCachedEditors;
            for (int i = 0; i < count; i++)
            {
                _cache[i].Dispose();
            }
            _cache.RemoveRange(0, count);
        }
    }

    private void RecordNavigation(WeakReference<ICoreObject> weakRef, ICoreObject? obj, bool back)
    {
        if (!back)
        {
            _backStack.Add(weakRef);
        }
        else
        {
            int start = 0;
            int count = 1;
            for (int i = _backStack.Count - 2; i >= 0; i--)
            {
                if (_backStack[i].TryGetTarget(out ICoreObject? item) && ReferenceEquals(item, obj))
                {
                    start = i;
                    break;
                }
                count++;
            }

            _backStack.RemoveRange(start + 1, count);
        }

        _backStack.RemoveAll(x => !x.TryGetTarget(out _));
        if (_backStack.Count > MaxBackStackLength)
        {
            _backStack.RemoveRange(0, _backStack.Count - MaxBackStackLength);
        }

        _canBack.Value = _backStack.Count > 0;
    }

    private void WatchTarget(IHierarchical? target)
    {
        if (_watchedTarget != null)
            _watchedTarget.DetachedFromHierarchy -= OnTargetDetached;

        _watchedTarget = target;
        if (target != null)
            target.DetachedFromHierarchy += OnTargetDetached;
    }

    // A removed object leaves the tab empty, which also releases the pin.
    private void OnTargetDetached(object? sender, HierarchyAttachmentEventArgs e)
    {
        ChildContext.Value = null;
    }

    public void Dispose()
    {
        _disposables.Dispose();
        WatchTarget(null);
        ChildContext.Value = null;
        foreach (ObjectFieldsViewModel editor in _cache)
        {
            editor.Dispose();
        }
        _cache.Clear();
    }

    public void ReadFromJson(JsonObject json)
    {
        if (ToolTabPin.WasPinned(json)
            && json.TryGetPropertyValueAsJsonValue(PinnedObjectJsonKey, out Guid id)
            && _editorContext.GetService<Scene>() is { } scene
            && new ObjectSearcher(scene, o => o is CoreObject obj && obj.Id.Value == id).Search() is ICoreObject target)
        {
            NavigateCore(target, false, null);
            _pin.IsPinned.Value = true;
        }
    }

    public void WriteToJson(JsonObject json)
    {
        _pin.WriteToJson(json);
        if (IsPinned.Value && ChildContext.Value?.Target is { } target)
            json[PinnedObjectJsonKey] = target.Id.Value;
        else
            json.Remove(PinnedObjectJsonKey);
    }

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(Element))
        {
            return (ChildContext.Value?.Target as IHierarchical)?.FindHierarchicalParent<Element>();
        }
        return _editorContext.GetService(serviceType);
    }

    // What the editors of one object find around it. The editor that opened the object, if one did, comes first: it knows, for
    // example, what else an edit counts for. The tab has what that one does not, as once it is gone.
    private sealed class ObjectServices(ObjectPropertyTabViewModel tab, ICoreObject target, IServiceProvider? opener) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => opener?.GetService(serviceType)
               ?? (serviceType == typeof(Element)
                   ? (target as IHierarchical)?.FindHierarchicalParent<Element>()
                   : tab._editorContext.GetService(serviceType));
    }
}
