using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Api.Services;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Media.Html;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.HtmlClipProperties.ViewModels;

public sealed class HtmlClipPropertiesViewModel : IPropertyEditorContext, IServiceProvider
{
    // Retains the last successfully read declarations per file path so Reset still resolves
    // each clip's declared default when its HTML file is temporarily deleted or unreadable.
    private static readonly Lock s_declarationCacheLock = new();
    private static readonly Dictionary<string, (long Stamp, Dictionary<string, HtmlVariableDeclaration> Map, long AccessOrder)> s_declarationCache = new(StringComparer.Ordinal);
    private static long s_declarationCacheAccessOrder;
    internal const int MaxCachedDeclarationFiles = 128;

    // Test hook for simulating transient file read failures (e.g. exclusive file locks).
    internal static Func<string, string> ReadFileText { get; set; } = File.ReadAllText;

    private readonly IReadOnlyList<IPropertyAdapter> _props;
    private readonly CompositeDisposable _subscriptions = [];
    private readonly Dictionary<HtmlVariable, HtmlVariableItemViewModel> _itemsByVariable = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, Dictionary<string, HtmlVariableDeclaration>> _activeDeclarationsByPath = new(StringComparer.Ordinal);
    private Dictionary<string, HtmlVariableDeclaration> _declarations = new(StringComparer.Ordinal);
    private string? _declarationsPath;
    private long _declarationsStamp;
    private IServiceProvider? _services;
    private IDisposable? _editabilitySubscription;
    private IDisposable? _scopeSubscription;
    private Element? _element;
    private Scene? _scene;
    private bool _editorsCreated;
    private bool _disposed;

    public HtmlClipPropertiesViewModel(IReadOnlyList<IPropertyAdapter> properties)
    {
        _props = properties;
        Clip = (HtmlClip)properties[0].GetEngineProperty()!.GetOwnerObject()!;

        HasLocalFile = LocalFilePath
            .Select(p => !string.IsNullOrWhiteSpace(p))
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_subscriptions);

        Clip.Source.GetObservable()
            .Subscribe(_ => OnSourceChanged())
            .AddTo(_subscriptions);

        Clip.ClipId.GetObservable()
            .Subscribe(_ => RefreshClipIdState())
            .AddTo(_subscriptions);

        Clip.AttachedToHierarchy += OnHierarchyChanged;
        Clip.DetachedFromHierarchy += OnHierarchyChanged;
        Clip.RenderDiagnosticsChanged += OnRenderDiagnosticsChanged;

        if (Clip.Variables is INotifyCollectionChanged notify)
        {
            notify.CollectionChanged += OnVariablesCollectionChanged;
        }

        RefreshSourceState(forceReadDeclarations: true);
        RefreshClipIdState();
        RefreshDiagnostics();
        AttachProject();
    }

    public HtmlClip Clip { get; }

    internal IReadOnlyList<IPropertyAdapter> Adapters => _props;

    public PropertyEditorExtension Extension => HtmlClipPropertiesExtension.Instance;

    public ReactivePropertySlim<bool> CanEdit { get; } = new(true);

    public ReactivePropertySlim<IPropertyEditorContext?> SourceEditor { get; } = new();

    public ReactivePropertySlim<IPropertyEditorContext?> ClipIdEditor { get; } = new();

    public ReactivePropertySlim<IPropertyEditorContext?> SizeEditor { get; } = new();

    public ReactivePropertySlim<string?> LocalFilePath { get; } = new();

    public ReadOnlyReactivePropertySlim<bool> HasLocalFile { get; }

    public ReactivePropertySlim<bool> IsCompositionClip { get; } = new();

    public ReactivePropertySlim<string?> RenderError { get; } = new();

    public ObservableCollection<string> RenderWarnings { get; } = [];

    public ReactivePropertySlim<bool> HasRenderWarnings { get; } = new();

    public ReactivePropertySlim<string?> RenderWarningsHeader { get; } = new();

    public ReactivePropertySlim<string?> RenderWarningsMessage { get; } = new();

    public ReactivePropertySlim<bool> IsVariablesExpanded { get; } = new(true);

    public ObservableCollection<HtmlVariableItemViewModel> Variables { get; } = [];

    public ReactivePropertySlim<bool> HasAnyVariables { get; } = new();

    public ReactivePropertySlim<string> EmptyVariablesMessage { get; } = new(GraphicsStrings.HtmlClip_NoVariables);

    public object? GetService(Type serviceType) => _services?.GetService(serviceType);

    public void Accept(IPropertyEditorContextVisitor visitor)
    {
        visitor.Visit(this);
        if (visitor is not IServiceProvider services) return;

        _services = services;
        AttachProject();
        WarmSelectedClipDeclarations();

        if (!_editorsCreated)
        {
            CreateChildEditors(services);
            _editorsCreated = true;
            RebuildVariables();
        }
        else
        {
            var childVisitor = new ChildVisitor(this);
            SourceEditor.Value?.Accept(childVisitor);
            ClipIdEditor.Value?.Accept(childVisitor);
            SizeEditor.Value?.Accept(childVisitor);
            foreach (HtmlVariableItemViewModel item in _itemsByVariable.Values)
            {
                item.AcceptVisitor();
            }
        }
    }

    public void SyncVariables()
    {
        if (_disposed || !CanEdit.Value) return;

        if (_services?.GetService<MultiElementEditSession>() is { } session)
        {
            SyncMultiSelectedClips(session);
            return;
        }

        if (LocalFilePath.Value is not { } path) return;

        long stamp = TryGetFileStamp(path);
        if (!TryReadDeclarationsFromDisk(path, out IReadOnlyList<HtmlVariableDeclaration> list))
        {
            _declarationsStamp = 0;
            return;
        }

        StoreDeclarations(path, list, stamp);
        UpdateEmptyVariablesMessage();

        bool changed = Clip.SyncVariables(list, removeUndeclared: false);
        if (changed)
        {
            Commit();
        }

        if (_editorsCreated)
        {
            ReclassifyVariables();
        }
    }

    private void SyncMultiSelectedClips(MultiElementEditSession session)
    {
        bool anyChanged = false;
        var invalidator = _services?.GetService<IFrameCacheInvalidator>();
        string? shownPath = LocalFilePath.Value;
        bool updatedShownPath = false;
        var readByPath = new Dictionary<string, (long Stamp, IReadOnlyList<HtmlVariableDeclaration> List)?>(StringComparer.Ordinal);

        foreach (HtmlClip targetClip in session.FindEditableTargets(Clip))
        {
            if (targetClip.Source.Value is not { HasUri: true, Uri.IsFile: true } source)
            {
                continue;
            }

            string path = source.Uri.LocalPath;
            if (!readByPath.TryGetValue(path, out (long Stamp, IReadOnlyList<HtmlVariableDeclaration> List)? loaded))
            {
                long stamp = TryGetFileStamp(path);
                if (TryReadDeclarationsFromDisk(path, out IReadOnlyList<HtmlVariableDeclaration> parsed))
                {
                    loaded = (stamp, parsed);
                    if (string.Equals(path, shownPath, StringComparison.Ordinal))
                    {
                        StoreDeclarations(path, parsed, stamp);
                        updatedShownPath = true;
                    }
                    else
                    {
                        var map = new Dictionary<string, HtmlVariableDeclaration>(StringComparer.Ordinal);
                        foreach (HtmlVariableDeclaration decl in parsed)
                        {
                            map.TryAdd(decl.Id, decl);
                        }

                        _activeDeclarationsByPath[path] = map;
                        if (stamp != 0)
                        {
                            CacheDeclarations(path, stamp, map);
                        }
                    }
                }
                else
                {
                    loaded = null;
                    if (string.Equals(path, shownPath, StringComparison.Ordinal))
                    {
                        _declarationsStamp = 0;
                        updatedShownPath = true;
                    }
                }

                readByPath[path] = loaded;
            }

            if (loaded is not { } result)
            {
                continue;
            }

            if (targetClip.SyncVariables(result.List, removeUndeclared: false))
            {
                anyChanged = true;
                if (targetClip.FindHierarchicalParent<Element>() is { } element)
                {
                    invalidator?.Invalidate(element.Range);
                }
            }
        }

        if (!updatedShownPath && shownPath is not null)
        {
            RefreshSourceState(forceReadDeclarations: true);
        }
        else
        {
            UpdateEmptyVariablesMessage();
        }

        if (anyChanged)
        {
            Commit();
            session.Refresh();
        }

        if (!_disposed && _editorsCreated)
        {
            ReclassifyVariables();
        }
    }

    public HtmlVariable? AddVariable(Type variableType)
    {
        if (_disposed || !CanEdit.Value) return null;
        if (!typeof(HtmlVariable).IsAssignableFrom(variableType) || variableType.IsAbstract) return null;
        if (Activator.CreateInstance(variableType) is not HtmlVariable variable) return null;

        variable.Name.Value = SuggestVariableName();
        Clip.Variables.Add(variable);
        IsVariablesExpanded.Value = true;
        Commit();
        return variable;
    }

    public bool CanRenameVariable(HtmlVariable variable)
        => !_disposed && CanEdit.Value && !IsDeclaredInAnyEditableClip(variable);

    public bool CanDeleteVariable(HtmlVariable variable)
    {
        if (_disposed) return false;
        if (_element is { IsRecoveryProtected: true })
        {
            return ElementEditability.CanRepair(_element, variable, _scene);
        }

        return CanEdit.Value && !IsDeclaredInAnyEditableClip(variable);
    }

    public bool RenameVariable(HtmlVariable variable, string? newName)
    {
        if (!CanRenameVariable(variable)) return false;

        string? trimmed = newName?.Trim();
        if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, variable.Name.Value, StringComparison.Ordinal))
        {
            return false;
        }

        if (HasNameCollision(variable, trimmed))
        {
            _services?.GetService<INotificationService>()?.ShowWarning(
                GraphicsStrings.HtmlClipVariables,
                GraphicsStrings.HtmlClip_DuplicateVariableName);
            return false;
        }

        variable.Name.Value = trimmed;
        Commit();
        return true;
    }

    public bool DeleteVariable(HtmlVariable variable)
    {
        if (!CanDeleteVariable(variable)) return false;
        if (!Clip.Variables.Remove(variable)) return false;

        if (_element is not null && _services?.GetService<HistoryManager>() is { } history)
        {
            ElementRecoveryService.TryCompleteRepair(_element, history);
        }

        Commit();
        return true;
    }

    public void ReadFromJson(JsonObject json)
    {
        if (json.TryGetPropertyValueAsJsonValue(nameof(IsVariablesExpanded), out bool expanded))
        {
            IsVariablesExpanded.Value = expanded;
        }

        if (json.TryGetPropertyValue(nameof(SourceEditor), out JsonNode? sourceNode) && sourceNode is JsonObject sourceObj)
        {
            SourceEditor.Value?.ReadFromJson(sourceObj);
        }

        if (json.TryGetPropertyValue(nameof(SizeEditor), out JsonNode? sizeNode) && sizeNode is JsonObject sizeObj)
        {
            SizeEditor.Value?.ReadFromJson(sizeObj);
        }
    }

    public void WriteToJson(JsonObject json)
    {
        json[nameof(IsVariablesExpanded)] = IsVariablesExpanded.Value;

        if (SourceEditor.Value is { } sourceEditor)
        {
            var sourceObj = new JsonObject();
            sourceEditor.WriteToJson(sourceObj);
            if (sourceObj.Count > 0)
            {
                json[nameof(SourceEditor)] = sourceObj;
            }
        }

        if (SizeEditor.Value is { } sizeEditor)
        {
            var sizeObj = new JsonObject();
            sizeEditor.WriteToJson(sizeObj);
            if (sizeObj.Count > 0)
            {
                json[nameof(SizeEditor)] = sizeObj;
            }
        }
    }

    private void CreateChildEditors(IServiceProvider services)
    {
        var childVisitor = new ChildVisitor(this);
        var factory = services.GetService<IPropertyEditorFactory>();
        var extensionProvider = services.GetService<ExtensionProvider>();

        IPropertyAdapter? sourceAdapter = _props.FirstOrDefault(p => ReferenceEquals(p.GetEngineProperty(), Clip.Source));
        if (sourceAdapter is not null && factory is not null)
        {
            SourceEditor.Value = factory.CreateEditor(sourceAdapter);
            SourceEditor.Value?.Accept(childVisitor);
        }

        IPropertyAdapter? clipIdAdapter = _props.FirstOrDefault(p => ReferenceEquals(p.GetEngineProperty(), Clip.ClipId));
        if (clipIdAdapter is not null && factory is not null)
        {
            ClipIdEditor.Value = factory.CreateEditor(clipIdAdapter);
            ClipIdEditor.Value?.Accept(childVisitor);
        }

        IPropertyAdapter? widthAdapter = _props.FirstOrDefault(p => ReferenceEquals(p.GetEngineProperty(), Clip.Width));
        IPropertyAdapter? heightAdapter = _props.FirstOrDefault(p => ReferenceEquals(p.GetEngineProperty(), Clip.Height));
        if (widthAdapter is not null && heightAdapter is not null)
        {
            var sizeAdapters = new List<IPropertyAdapter> { widthAdapter, heightAdapter };
            var created = new List<IPropertyEditorContext>(1);
            if (extensionProvider is not null)
            {
                CoreObjectPropertyEditorBuilder.CreateContexts(sizeAdapters, extensionProvider, created.Add);
            }
            else
            {
                PropertyEditorResolver.CreateContexts(sizeAdapters, [PropertyEditorExtension.Instance], PropertyEditorSurface.Panel, created.Add);
            }

            if (created is [var sizeCtx])
            {
                if (sizeCtx is PropertyEditorViewModel vm && string.IsNullOrWhiteSpace(vm.Description.Value))
                {
                    vm.Description.Value = GraphicsStrings.HtmlClip_SizeHint;
                }

                SizeEditor.Value = sizeCtx;
                SizeEditor.Value.Accept(childVisitor);
            }
            else
            {
                foreach (IPropertyEditorContext ctx in created)
                {
                    ctx.Dispose();
                }
            }
        }
    }

    private void OnHierarchyChanged(object? sender, HierarchyAttachmentEventArgs e) => AttachProject();

    private void AttachProject()
    {
        _editabilitySubscription?.Dispose();
        _element = Clip.FindHierarchicalParent<Element>() ?? _services?.GetService<Element>();
        _scene = _element?.FindHierarchicalParent<Scene>() ?? _services?.GetService<Scene>();
        _editabilitySubscription = ElementEditability.Observe(_element, _scene)
            .Subscribe(editable => CanEdit.Value = editable);

        _scopeSubscription?.Dispose();
        _scopeSubscription = PropertyEditorScope.Of(Clip)?.Changed
            .Subscribe(_ => OnScopeChanged());
    }

    private void OnScopeChanged()
    {
        if (_disposed || !_editorsCreated) return;

        foreach (HtmlVariableItemViewModel item in _itemsByVariable.Values)
        {
            item.RefreshForScope();
        }

        SyncVariableList();
    }

    private void OnSourceChanged()
    {
        if (_disposed) return;

        RefreshSourceState(forceReadDeclarations: false);
        if (_editorsCreated)
        {
            ReclassifyVariables();
        }
    }

    private void RefreshSourceState(bool forceReadDeclarations)
    {
        string? path = Clip.Source.Value is { HasUri: true, Uri.IsFile: true } source
            ? source.Uri.LocalPath
            : null;
        LocalFilePath.Value = path;

        if (path is null)
        {
            _declarations = new Dictionary<string, HtmlVariableDeclaration>(StringComparer.Ordinal);
            _declarationsPath = null;
            _declarationsStamp = 0;
            UpdateEmptyVariablesMessage();
            return;
        }

        long stamp = TryGetFileStamp(path);
        if (forceReadDeclarations
            || !string.Equals(_declarationsPath, path, StringComparison.Ordinal)
            || _declarationsStamp != stamp)
        {
            if (TryReadDeclarationsFromDisk(path, out IReadOnlyList<HtmlVariableDeclaration> list))
            {
                StoreDeclarations(path, list, stamp);
            }
            else
            {
                // Do not cache failed reads so later refreshes and resets retry once the file is readable.
                if (!string.Equals(_declarationsPath, path, StringComparison.Ordinal))
                {
                    _declarations = GetCachedDeclarationsMap(path)
                        ?? (_activeDeclarationsByPath.TryGetValue(path, out var activeMap) ? activeMap : null)
                        ?? new Dictionary<string, HtmlVariableDeclaration>(StringComparer.Ordinal);
                    _declarationsPath = path;
                }

                _declarationsStamp = 0;
            }
        }

        UpdateEmptyVariablesMessage();
    }

    private void UpdateEmptyVariablesMessage()
    {
        EmptyVariablesMessage.Value = LocalFilePath.Value is not null && _declarationsStamp != 0 && _declarations.Count == 0
            ? GraphicsStrings.HtmlClip_NoDeclaredVariables
            : GraphicsStrings.HtmlClip_NoVariables;
    }

    private void StoreDeclarations(string path, IReadOnlyList<HtmlVariableDeclaration> list, long? stamp = null)
    {
        var map = new Dictionary<string, HtmlVariableDeclaration>(StringComparer.Ordinal);
        foreach (HtmlVariableDeclaration decl in list)
        {
            map.TryAdd(decl.Id, decl);
        }

        _declarations = map;
        _declarationsPath = path;
        _declarationsStamp = stamp ?? TryGetFileStamp(path);
        _activeDeclarationsByPath[path] = map;

        if (_declarationsStamp != 0)
        {
            CacheDeclarations(path, _declarationsStamp, map);
        }
    }

    private static void CacheDeclarations(string path, long stamp, Dictionary<string, HtmlVariableDeclaration> map)
    {
        lock (s_declarationCacheLock)
        {
            if (s_declarationCache.Count >= MaxCachedDeclarationFiles && !s_declarationCache.ContainsKey(path))
            {
                string? oldestKey = null;
                long oldestOrder = long.MaxValue;
                foreach (var entry in s_declarationCache)
                {
                    if (entry.Value.AccessOrder < oldestOrder)
                    {
                        oldestOrder = entry.Value.AccessOrder;
                        oldestKey = entry.Key;
                    }
                }

                if (oldestKey is not null)
                {
                    s_declarationCache.Remove(oldestKey);
                }
            }

            s_declarationCache[path] = (stamp, map, ++s_declarationCacheAccessOrder);
        }
    }

    private static Dictionary<string, HtmlVariableDeclaration>? GetCachedDeclarationsMap(string path)
    {
        lock (s_declarationCacheLock)
        {
            if (!s_declarationCache.TryGetValue(path, out var cached))
            {
                return null;
            }

            s_declarationCache[path] = (cached.Stamp, cached.Map, ++s_declarationCacheAccessOrder);
            return cached.Map;
        }
    }

    private static Dictionary<string, HtmlVariableDeclaration>? GetDeclarationsMapForPath(string path)
    {
        long stamp = TryGetFileStamp(path);
        if (stamp != 0)
        {
            lock (s_declarationCacheLock)
            {
                if (s_declarationCache.TryGetValue(path, out var cached) && cached.Stamp == stamp)
                {
                    s_declarationCache[path] = (cached.Stamp, cached.Map, ++s_declarationCacheAccessOrder);
                    return cached.Map;
                }
            }

            if (TryReadDeclarationsFromDisk(path, out IReadOnlyList<HtmlVariableDeclaration> list))
            {
                var map = new Dictionary<string, HtmlVariableDeclaration>(StringComparer.Ordinal);
                foreach (HtmlVariableDeclaration decl in list)
                {
                    map.TryAdd(decl.Id, decl);
                }

                CacheDeclarations(path, stamp, map);
                return map;
            }
        }

        // File is missing or unreadable: fall back to the last successfully read declarations for this file.
        return GetCachedDeclarationsMap(path);
    }

    private static bool TryReadDeclarationsFromDisk(string path, out IReadOnlyList<HtmlVariableDeclaration> declarations)
    {
        try
        {
            declarations = HtmlVariableDeclaration.ReadMarkup(ReadFileText(path));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            declarations = [];
            return false;
        }
    }

    private static long TryGetFileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? HashCode.Combine(info.LastWriteTimeUtc.Ticks, info.Length) : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return 0;
        }
    }

    private void RefreshClipIdState()
    {
        IsCompositionClip.Value = Clip.ClipId.Value is not null;
    }

    private void OnRenderDiagnosticsChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;

        if (Dispatcher.UIThread.CheckAccess())
        {
            RefreshDiagnostics();
        }
        else
        {
            Dispatcher.UIThread.Post(RefreshDiagnostics);
        }
    }

    private void RefreshDiagnostics()
    {
        if (_disposed) return;

        RenderError.Value = Clip.RenderError;
        IReadOnlyList<string> warnings = Clip.RenderWarnings;
        if (!RenderWarnings.SequenceEqual(warnings))
        {
            RenderWarnings.Clear();
            foreach (string warning in warnings)
            {
                RenderWarnings.Add(warning);
            }
        }

        bool hasWarnings = warnings.Count > 0;
        HasRenderWarnings.Value = hasWarnings;
        RenderWarningsHeader.Value = hasWarnings
            ? string.Format(CultureInfo.CurrentCulture, GraphicsStrings.HtmlClip_RenderWarningsFormat, warnings.Count)
            : null;
        RenderWarningsMessage.Value = hasWarnings
            ? string.Join(Environment.NewLine, warnings)
            : null;
    }

    private void OnVariablesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed || !_editorsCreated) return;

        RefreshSourceState(forceReadDeclarations: false);
        RebuildVariables();
    }

    private void OnVariableItemNameChanged(HtmlVariableItemViewModel item)
    {
        if (_disposed || !_editorsCreated) return;

        SyncVariableList();
    }

    private void RebuildVariables()
    {
        var current = new HashSet<HtmlVariable>(Clip.Variables, ReferenceEqualityComparer.Instance);

        foreach (HtmlVariable stale in _itemsByVariable.Keys.Where(v => !current.Contains(v)).ToArray())
        {
            if (_itemsByVariable.Remove(stale, out HtmlVariableItemViewModel? item))
            {
                Variables.Remove(item);
                item.Dispose();
            }
        }

        foreach (HtmlVariable variable in Clip.Variables)
        {
            HtmlVariableDeclaration? decl = FindMatchingDeclaration(variable);
            if (_itemsByVariable.TryGetValue(variable, out HtmlVariableItemViewModel? existing))
            {
                existing.UpdateDeclaration(decl);
            }
            else
            {
                _itemsByVariable[variable] = new HtmlVariableItemViewModel(this, variable, decl, OnVariableItemNameChanged);
            }
        }

        SyncVariableList();
    }

    private void ReclassifyVariables()
    {
        foreach ((HtmlVariable variable, HtmlVariableItemViewModel item) in _itemsByVariable)
        {
            item.UpdateDeclaration(FindMatchingDeclaration(variable));
        }

        SyncVariableList();
    }

    private void SyncVariableList()
    {
        var ordered = new List<HtmlVariableItemViewModel>(Clip.Variables.Count);
        foreach (HtmlVariable variable in Clip.Variables)
        {
            if (_itemsByVariable.TryGetValue(variable, out HtmlVariableItemViewModel? item)
                && item.Editor is not null)
            {
                ordered.Add(item);
            }
        }

        if (!Variables.SequenceEqual(ordered))
        {
            Variables.Clear();
            foreach (HtmlVariableItemViewModel item in ordered)
            {
                Variables.Add(item);
            }
        }

        HasAnyVariables.Value = ordered.Count > 0;
    }

    internal HtmlVariableDeclaration? FindMatchingDeclaration(HtmlVariable variable)
    {
        string name = variable.Name.Value;
        if (string.IsNullOrEmpty(name)) return null;

        return _declarations.TryGetValue(name, out HtmlVariableDeclaration? decl)
            && HtmlClip.VariableTypeFor(decl) == variable.GetType()
            ? decl
            : null;
    }

    private void WarmSelectedClipDeclarations()
    {
        if (_services?.GetService<MultiElementEditSession>() is not { } session)
        {
            return;
        }

        foreach (HtmlClip targetClip in session.FindEditableTargets(Clip))
        {
            if (targetClip.Source.Value is { HasUri: true, Uri.IsFile: true } source
                && GetDeclarationsMapForPath(source.Uri.LocalPath) is { } map)
            {
                _activeDeclarationsByPath[source.Uri.LocalPath] = map;
            }
        }
    }

    internal HtmlVariableDeclaration? FindDeclarationForClip(HtmlClip clip, HtmlVariable variable)
    {
        string name = variable.Name.Value;
        if (string.IsNullOrEmpty(name)) return null;
        if (clip.Source.Value is not { HasUri: true, Uri.IsFile: true } source) return null;

        string path = source.Uri.LocalPath;
        Dictionary<string, HtmlVariableDeclaration>? map = GetDeclarationsMapForPath(path);
        if (map is not null)
        {
            _activeDeclarationsByPath[path] = map;
        }
        else
        {
            _activeDeclarationsByPath.TryGetValue(path, out map);
        }

        return map is not null
            && map.TryGetValue(name, out HtmlVariableDeclaration? decl)
            && HtmlClip.VariableTypeFor(decl) == variable.GetType()
            ? decl
            : null;
    }

    internal static HtmlVariableDeclaration? FindDeclarationFor(HtmlClip clip, HtmlVariable variable)
    {
        string name = variable.Name.Value;
        if (string.IsNullOrEmpty(name)) return null;
        if (clip.Source.Value is not { HasUri: true, Uri.IsFile: true } source) return null;

        Dictionary<string, HtmlVariableDeclaration>? map = GetDeclarationsMapForPath(source.Uri.LocalPath);
        return map is not null
            && map.TryGetValue(name, out HtmlVariableDeclaration? decl)
            && HtmlClip.VariableTypeFor(decl) == variable.GetType()
            ? decl
            : null;
    }

    private bool IsDeclaredInAnyEditableClip(HtmlVariable variable)
    {
        if (FindMatchingDeclaration(variable) is not null)
        {
            return true;
        }

        if (_services?.GetService<MultiElementEditSession>() is not { } session)
        {
            return false;
        }

        foreach (HtmlVariable targetVar in session.FindEditableTargets(variable))
        {
            if (targetVar.FindHierarchicalParent<HtmlClip>() is { } targetClip
                && FindDeclarationForClip(targetClip, targetVar) is not null)
            {
                return true;
            }
        }

        return false;
    }

    private bool HasNameCollision(HtmlVariable variable, string candidateName)
    {
        if (Clip.Variables.Any(v => !ReferenceEquals(v, variable)
            && string.Equals(v.Name.Value, candidateName, StringComparison.Ordinal)))
        {
            return true;
        }

        if (_services?.GetService<MultiElementEditSession>() is not { } session)
        {
            return false;
        }

        foreach (HtmlVariable targetVar in session.FindEditableTargets(variable))
        {
            if (targetVar.FindHierarchicalParent<HtmlClip>() is { } targetClip
                && targetClip.Variables.Any(v => !ReferenceEquals(v, targetVar)
                    && string.Equals(v.Name.Value, candidateName, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private string SuggestVariableName()
    {
        var existing = new HashSet<string>(Clip.Variables.Select(v => v.Name.Value), StringComparer.Ordinal);
        if (_services?.GetService<MultiElementEditSession>() is { } session)
        {
            foreach (HtmlClip targetClip in session.FindEditableTargets(Clip))
            {
                foreach (HtmlVariable v in targetClip.Variables)
                {
                    existing.Add(v.Name.Value);
                }
            }
        }

        for (int i = 1; ; i++)
        {
            string candidate = $"variable{i}";
            if (!existing.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private void Commit() => _services?.GetService<HistoryManager>()?.Commit();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        Clip.AttachedToHierarchy -= OnHierarchyChanged;
        Clip.DetachedFromHierarchy -= OnHierarchyChanged;
        Clip.RenderDiagnosticsChanged -= OnRenderDiagnosticsChanged;
        if (Clip.Variables is INotifyCollectionChanged notify)
        {
            notify.CollectionChanged -= OnVariablesCollectionChanged;
        }

        _editabilitySubscription?.Dispose();
        _editabilitySubscription = null;
        _scopeSubscription?.Dispose();
        _scopeSubscription = null;
        _subscriptions.Dispose();

        foreach (HtmlVariableItemViewModel item in _itemsByVariable.Values)
        {
            item.Dispose();
        }
        _itemsByVariable.Clear();
        _activeDeclarationsByPath.Clear();
        Variables.Clear();

        SourceEditor.Value?.Dispose();
        SourceEditor.Dispose();
        ClipIdEditor.Value?.Dispose();
        ClipIdEditor.Dispose();
        SizeEditor.Value?.Dispose();
        SizeEditor.Dispose();
        CanEdit.Dispose();
        LocalFilePath.Dispose();
        IsCompositionClip.Dispose();
        RenderError.Dispose();
        HasRenderWarnings.Dispose();
        RenderWarningsHeader.Dispose();
        RenderWarningsMessage.Dispose();
        IsVariablesExpanded.Dispose();
        HasAnyVariables.Dispose();
        EmptyVariablesMessage.Dispose();
    }
}
