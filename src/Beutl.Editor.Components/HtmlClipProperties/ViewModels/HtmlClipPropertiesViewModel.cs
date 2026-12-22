using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Api.Services;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Html;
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
    // Retains what was last successfully read of each file path so Reset still resolves
    // each clip's declared default when its HTML file is temporarily deleted or unreadable.
    private static readonly Lock s_declarationCacheLock = new();
    private static readonly Dictionary<string, (long Stamp, PageVariables Page, long AccessOrder)> s_declarationCache = new(StringComparer.Ordinal);
    private static long s_declarationCacheAccessOrder;
    internal const int MaxCachedDeclarationFiles = 128;

    // Test hook for simulating transient file read failures (e.g. exclusive file locks).
    internal static Func<string, string> ReadFileText { get; set; } = File.ReadAllText;

    private readonly IReadOnlyList<IPropertyAdapter> _props;
    private readonly CompositeDisposable _subscriptions = [];
    private readonly Dictionary<HtmlVariable, HtmlVariableItemViewModel> _itemsByVariable = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, PageVariables> _activePagesByPath = new(StringComparer.Ordinal);
    private PageVariables _page = PageVariables.Empty;
    private string? _declarationsPath;
    private long _declarationsStamp;
    // The stamps of the files of the shown clips as they were last read for a change, and as the last look found them.
    private int _readStamps;
    private int _seenStamps;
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

        RefreshSourceState(forceReadDeclarations: false);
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

    // Those of Variables that only other clips of the page use, which the panel folds away.
    internal ObservableCollection<HtmlVariableItemViewModel> OtherClipVariables { get; } = [];

    internal ReactivePropertySlim<bool> IsOtherClipVariablesExpanded { get; } = new(false);

    internal ReactivePropertySlim<bool> HasOtherClipVariables { get; } = new();

    internal ReactivePropertySlim<bool> UsesNoVariables { get; } = new();

    internal ReactivePropertySlim<string> OtherClipVariablesHeader { get; } = new(string.Empty);

    // Raised once Variables and OtherClipVariables are both up to date.
    internal event EventHandler? RowsChanged;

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
            _readStamps = _seenStamps = ReadStampsOfShownFiles();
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
        if (!TryReadPageFromDisk(path, out PageVariables? page))
        {
            _declarationsStamp = 0;
            return;
        }

        StorePage(path, page, stamp);
        UpdateEmptyVariablesMessage();

        bool changed = Clip.SyncVariables(page.List, removeUndeclared: false);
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
        var readByPath = new Dictionary<string, PageVariables?>(StringComparer.Ordinal);

        foreach (HtmlClip targetClip in session.FindEditableTargets(Clip))
        {
            if (targetClip.Source.Value is not { HasUri: true, Uri.IsFile: true } source)
            {
                continue;
            }

            string path = source.Uri.LocalPath;
            if (!readByPath.TryGetValue(path, out PageVariables? loaded))
            {
                long stamp = TryGetFileStamp(path);
                if (TryReadPageFromDisk(path, out loaded))
                {
                    if (string.Equals(path, shownPath, StringComparison.Ordinal))
                    {
                        StorePage(path, loaded, stamp);
                        updatedShownPath = true;
                    }
                    else
                    {
                        _activePagesByPath[path] = loaded;
                        if (stamp != 0)
                        {
                            CachePage(path, stamp, loaded);
                        }
                    }
                }
                else if (string.Equals(path, shownPath, StringComparison.Ordinal))
                {
                    _declarationsStamp = 0;
                    updatedShownPath = true;
                }

                readByPath[path] = loaded;
            }

            if (loaded is null)
            {
                continue;
            }

            if (targetClip.SyncVariables(loaded.List, removeUndeclared: false))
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

        if (json.TryGetPropertyValueAsJsonValue(nameof(IsOtherClipVariablesExpanded), out bool otherExpanded))
        {
            IsOtherClipVariablesExpanded.Value = otherExpanded;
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
        json[nameof(IsOtherClipVariablesExpanded)] = IsOtherClipVariablesExpanded.Value;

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
            _page = PageVariables.Empty;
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
            // A file that is as it was when it was read, for another selection, is not read again.
            if (!forceReadDeclarations && stamp != 0 && GetCachedPage(path, stamp) is { } cached)
            {
                StorePage(path, cached, stamp);
            }
            else if (TryReadPageFromDisk(path, out PageVariables? page))
            {
                StorePage(path, page, stamp);
            }
            else
            {
                // Do not cache failed reads so later refreshes and resets retry once the file is readable.
                if (!string.Equals(_declarationsPath, path, StringComparison.Ordinal))
                {
                    _page = GetCachedPage(path)
                        ?? (_activePagesByPath.TryGetValue(path, out PageVariables? active) ? active : null)
                        ?? PageVariables.Empty;
                    _declarationsPath = path;
                }

                _declarationsStamp = 0;
            }
        }

        UpdateEmptyVariablesMessage();
    }

    private void UpdateEmptyVariablesMessage()
    {
        EmptyVariablesMessage.Value = LocalFilePath.Value is not null && _declarationsStamp != 0 && _page.Declarations.Count == 0
            ? GraphicsStrings.HtmlClip_NoDeclaredVariables
            : GraphicsStrings.HtmlClip_NoVariables;
    }

    private void StorePage(string path, PageVariables page, long stamp)
    {
        _page = page;
        _declarationsPath = path;
        _declarationsStamp = stamp;
        _activePagesByPath[path] = page;

        if (_declarationsStamp != 0)
        {
            CachePage(path, _declarationsStamp, page);
        }
    }

    private static void CachePage(string path, long stamp, PageVariables page)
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

            s_declarationCache[path] = (stamp, page, ++s_declarationCacheAccessOrder);
        }
    }

    // What was last read of the file, whatever its stamp was then; with a stamp, only what was read of the file as it was at it.
    private static PageVariables? GetCachedPage(string path, long? stamp = null)
    {
        lock (s_declarationCacheLock)
        {
            if (!s_declarationCache.TryGetValue(path, out var cached) || (stamp is { } asked && cached.Stamp != asked))
            {
                return null;
            }

            s_declarationCache[path] = (cached.Stamp, cached.Page, ++s_declarationCacheAccessOrder);
            return cached.Page;
        }
    }

    private static PageVariables? GetPageForPath(string path)
    {
        long stamp = TryGetFileStamp(path);
        if (stamp != 0)
        {
            if (GetCachedPage(path, stamp) is { } cached)
            {
                return cached;
            }

            if (TryReadPageFromDisk(path, out PageVariables? page))
            {
                CachePage(path, stamp, page);
                return page;
            }
        }

        // File is missing or unreadable: fall back to what was last successfully read of this file.
        return GetCachedPage(path);
    }

    private static bool TryReadPageFromDisk(string path, [NotNullWhen(true)] out PageVariables? page)
    {
        try
        {
            string html = ReadFileText(path);
            IReadOnlyList<HtmlVariableDeclaration> list = HtmlVariableDeclaration.ReadMarkup(html);
            var map = new Dictionary<string, HtmlVariableDeclaration>(StringComparer.Ordinal);
            foreach (HtmlVariableDeclaration decl in list)
            {
                map.TryAdd(decl.Id, decl);
            }

            page = new PageVariables(list, map, HtmlVariableUsage.Read(html, map.Keys));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            page = null;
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
        if (!_disposed && _editorsCreated)
        {
            SyncVariableList();
        }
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

        List<(string? ClipId, HtmlVariableUsage Usage)> clips = ShownClips();
        List<HtmlVariableItemViewModel> ofOtherClips = ordered.FindAll(item => IsOnlyForOtherClips(item, clips));
        Replace(Variables, ordered);
        Replace(OtherClipVariables, ofOtherClips);
        HasAnyVariables.Value = ordered.Count > 0;
        HasOtherClipVariables.Value = ofOtherClips.Count > 0;
        UsesNoVariables.Value = ofOtherClips.Count > 0 && ofOtherClips.Count == ordered.Count;
        OtherClipVariablesHeader.Value = string.Format(
            CultureInfo.CurrentCulture, GraphicsStrings.HtmlClip_OtherClipVariablesFormat, ofOtherClips.Count);
        RowsChanged?.Invoke(this, EventArgs.Empty);

        static void Replace(ObservableCollection<HtmlVariableItemViewModel> target, List<HtmlVariableItemViewModel> items)
        {
            if (target.SequenceEqual(items)) return;

            target.Clear();
            foreach (HtmlVariableItemViewModel item in items)
            {
                target.Add(item);
            }
        }
    }

    // A variable is folded away when every clip that is shown uses the page's other clips' alone. One that the page does not
    // declare, as one that a person added, stays with the others.
    private static bool IsOnlyForOtherClips(HtmlVariableItemViewModel item, List<(string? ClipId, HtmlVariableUsage Usage)> clips)
        => item.IsDeclared
            && clips.Count > 0
            && clips.TrueForAll(clip => clip.ClipId is { } clipId && clip.Usage.IsOnlyForOtherClips(item.Name, clipId));

    // The clip that the panel shows, or the one of each selected element, each with what its page ties to it.
    private List<(string? ClipId, HtmlVariableUsage Usage)> ShownClips()
    {
        if (_services?.GetService<MultiElementEditSession>() is not { } session)
        {
            return [(Clip.ClipId.Value, _page.Usage)];
        }

        var usages = new Dictionary<string, HtmlVariableUsage>(StringComparer.Ordinal);
        var clips = new List<(string? ClipId, HtmlVariableUsage Usage)>();
        foreach (HtmlClip target in session.FindTargets(Clip))
        {
            HtmlVariableUsage usage = HtmlVariableUsage.None;
            if (target.Source.Value is { HasUri: true, Uri.IsFile: true } source)
            {
                string path = source.Uri.LocalPath;
                if (!usages.TryGetValue(path, out HtmlVariableUsage? read))
                {
                    usages.Add(path, read = GetPageForPath(path)?.Usage ?? HtmlVariableUsage.None);
                }

                usage = read;
            }

            clips.Add((target.ClipId.Value, usage));
        }

        return clips;
    }

    // The files of the clips that the panel shows.
    private IEnumerable<string> ShownFiles()
    {
        if (_services?.GetService<MultiElementEditSession>() is { } session)
        {
            foreach (HtmlClip target in session.FindTargets(Clip))
            {
                if (target.Source.Value is { HasUri: true, Uri.IsFile: true } source)
                {
                    yield return source.Uri.LocalPath;
                }
            }
        }
        else if (LocalFilePath.Value is { } path)
        {
            yield return path;
        }
    }

    private int ReadStampsOfShownFiles()
    {
        var stamps = new HashCode();
        foreach (string path in ShownFiles())
        {
            stamps.Add(TryGetFileStamp(path));
        }

        return stamps.ToHashCode();
    }

    // A page can be edited outside Beutl, and an edit that only changes which clips name a variable changes nothing of the scene,
    // so the view asks while it is on screen. A file is read once it has stayed the same from one look to the next, so that one
    // that is being written is not.
    internal void RefreshIfFileChanged()
    {
        if (_disposed || !_editorsCreated) return;

        int stamps = ReadStampsOfShownFiles();
        bool settled = stamps == _seenStamps;
        _seenStamps = stamps;
        if (!settled || stamps == _readStamps) return;

        RefreshSourceState(forceReadDeclarations: false);
        ReclassifyVariables();
        // A file that could not be read, as while another program holds it, is tried again at the next look. Only what is read of
        // a file as it is now is cached.
        if (ShownFiles().All(path => TryGetFileStamp(path) is var stamp && (stamp == 0 || GetCachedPage(path, stamp) is not null)))
        {
            _readStamps = stamps;
        }
    }

    internal HtmlVariableDeclaration? FindMatchingDeclaration(HtmlVariable variable)
    {
        string name = variable.Name.Value;
        if (string.IsNullOrEmpty(name)) return null;

        return _page.Declarations.TryGetValue(name, out HtmlVariableDeclaration? decl)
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
                && GetPageForPath(source.Uri.LocalPath) is { } page)
            {
                _activePagesByPath[source.Uri.LocalPath] = page;
            }
        }
    }

    internal HtmlVariableDeclaration? FindDeclarationForClip(HtmlClip clip, HtmlVariable variable)
    {
        string name = variable.Name.Value;
        if (string.IsNullOrEmpty(name)) return null;
        if (clip.Source.Value is not { HasUri: true, Uri.IsFile: true } source) return null;

        string path = source.Uri.LocalPath;
        PageVariables? page = GetPageForPath(path);
        if (page is not null)
        {
            _activePagesByPath[path] = page;
        }
        else
        {
            _activePagesByPath.TryGetValue(path, out page);
        }

        return page is not null
            && page.Declarations.TryGetValue(name, out HtmlVariableDeclaration? decl)
            && HtmlClip.VariableTypeFor(decl) == variable.GetType()
            ? decl
            : null;
    }

    internal static HtmlVariableDeclaration? FindDeclarationFor(HtmlClip clip, HtmlVariable variable)
    {
        string name = variable.Name.Value;
        if (string.IsNullOrEmpty(name)) return null;
        if (clip.Source.Value is not { HasUri: true, Uri.IsFile: true } source) return null;

        PageVariables? page = GetPageForPath(source.Uri.LocalPath);
        return page is not null
            && page.Declarations.TryGetValue(name, out HtmlVariableDeclaration? decl)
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
        _activePagesByPath.Clear();
        Variables.Clear();
        OtherClipVariables.Clear();
        RowsChanged = null;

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
        IsOtherClipVariablesExpanded.Dispose();
        HasOtherClipVariables.Dispose();
        UsesNoVariables.Dispose();
        OtherClipVariablesHeader.Dispose();
        HasAnyVariables.Dispose();
        EmptyVariablesMessage.Dispose();
    }

    // What the panel keeps of a page that it read: the variables that it declares, and which clips each is tied to.
    private sealed record PageVariables(
        IReadOnlyList<HtmlVariableDeclaration> List, Dictionary<string, HtmlVariableDeclaration> Declarations, HtmlVariableUsage Usage)
    {
        public static PageVariables Empty { get; } = new([], new(StringComparer.Ordinal), HtmlVariableUsage.None);
    }
}
