using System.Text.Json.Nodes;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using Beutl.Services;
using Beutl.ViewModels.Dock;
using Dock.Model.Controls;
using Dock.Model.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public class DockHostViewModel : IDisposable, IJsonSerializable, IToolDockHost
{
    private const int DockVersion = 2;
    private readonly string _sceneId;
    private readonly EditViewModel _editViewModel;
    private readonly ILogger _logger = Log.CreateLogger<DockHostViewModel>();
    private bool _layoutInitialized;
    // The built-in layout the dock was laid out as, which decides the tools it opens by default. Null for a layout
    // restored from a file or a preset, and before the dock is laid out, when the scene's size picks one.
    private BuiltInDockLayout? _builtInLayout;

    public DockHostViewModel(EditViewModel editViewModel)
    {
        _sceneId = editViewModel.SceneId;
        _editViewModel = editViewModel;
        Factory = new BeutlDockFactory(editViewModel);

        var placeholder = Factory.CreateRootDock();
        placeholder.Id = DockIds.Root;
        placeholder.IsCollapsable = false;
        Layout = new ReactivePropertySlim<IRootDock>(placeholder);
    }

    public BeutlDockFactory Factory { get; }

    public ReactivePropertySlim<IRootDock> Layout { get; }

    public T? FindToolTab<T>(Func<T, bool> condition) where T : IToolContext
    {
        return Factory.EnumerateTools()
            .Select(t => t.ToolContext)
            .OfType<T>()
            .FirstOrDefault(condition);
    }

    public IToolContext? FindToolContext(Type extensionType)
    {
        return Factory.EnumerateTools()
            .Select(t => t.ToolContext)
            .FirstOrDefault(ctx => ctx.Extension.GetType() == extensionType);
    }

    // Of the tabs that show, the one the user was in last.
    internal object? FindCommandTarget(Type extensionType)
    {
        return Factory.EnumerateTools()
            .Where(tool => tool.ToolContext.Extension.GetType() == extensionType)
            .OrderByDescending(tool => tool.LastInteraction)
            .Select(tool => tool.FindCommandTarget())
            .FirstOrDefault(target => target is not null);
    }

    internal BeutlToolDockable? FindDockable(IToolContext tool)
        => Factory.EnumerateTools().FirstOrDefault(dockable => dockable.ToolContext == tool);

    internal bool IsAutoHidden(IToolContext tool)
        => FindDockable(tool) is { } tab && Factory.IsDockablePinned(tab);

    private IDock? VisibleOwner(BeutlToolDockable tab)
        => tab.Owner is IDock owner && owner.VisibleDockables?.Contains(tab) == true && !Factory.IsDockablePinned(tab)
            ? owner : null;

    // The tool in front of the dock that holds the given one, which may be that tool itself.
    internal IToolContext? FindFrontTool(IToolContext tool)
        => FindDockable(tool) is { } tab ? VisibleOwner(tab)?.ActiveDockable?.Context as IToolContext : null;

    public bool OpenToolTab(IToolContext item)
    {
        return OpenToolTab(item, target: null);
    }

    public bool OpenToolTab(IToolContext item, IToolDock? target)
    {
        return OpenToolTab(item, target, replacing: null);
    }

    /// <summary>Opens <paramref name="item"/>, or finds it already open, in <paramref name="target"/>.</summary>
    /// <param name="activate">Whether the tab comes to the front of its dock.</param>
    internal bool OpenToolTab(IToolContext item, IToolDock? target, bool activate)
    {
        return OpenToolTab(item, target, replacing: null, activate);
    }

    private bool OpenToolTab(IToolContext item, IToolDock? target, NewToolTabDockable? replacing, bool activate = true)
    {
        _logger.LogInformation("Attempting to open tool tab '{ToolTabName}' ({SceneId})", item.Extension.Name, _sceneId);
        try
        {
            EnsureDefaultLayout();

            var existing = FindDockable(item);
            if (existing is not null)
            {
                if (activate && !Factory.TryPreviewPinnedTool(existing))
                    Factory.SetActiveDockable(existing);
                return true;
            }

            if (!item.Extension.CanMultiple &&
                Factory.EnumerateTools().Any(t => t.ToolContext.Extension == item.Extension))
            {
                _logger.LogWarning("Tool tab '{ToolTabName}' cannot be opened multiple times. ({SceneId})", item.Extension.Name, _sceneId);
                return false;
            }

            // Another tab of a tool already open goes into the same dock, e.g. next to a pinned tab.
            // Next comes a tab of a tool that opens in the same dock by default, which the user may
            // have moved elsewhere. With none to join, it goes to its tool's own dock.
            if (target?.Owner is IRootDock root && target == root.PinnedDock)
                target = Factory.FindToolDock(target.ActiveDockable);
            target ??= Factory.FindToolDock(Factory.EnumerateTools()
                    .FirstOrDefault(t => t.ToolContext.Extension == item.Extension))
                ?? Factory.FindDockOfAnchoredTools(item.Extension.DefaultAnchor)
                ?? Factory.GetAnchoredDock(item.Extension.DefaultAnchor);

            var dockable = replacing is null
                ? Factory.AddTool(item, target, activate)
                : Factory.ReplaceNewToolTab(replacing, item);
            if (dockable is null)
            {
                _logger.LogWarning("No dock zone found for tool '{ToolTabName}'. ({SceneId})", item.Extension.Name, _sceneId);
                return false;
            }
            _logger.LogInformation("Tool tab '{ToolTabName}' opened successfully. ({SceneId})", item.Extension.Name, _sceneId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open tool tab '{ToolTabName}'. ({SceneId})", item.Extension.Name, _sceneId);
            return false;
        }
    }

    public void CloseToolTab(IToolContext item)
    {
        _logger.LogInformation("Attempting to close tool tab '{ToolName}' ({SceneId})", item.Extension.Name, _sceneId);
        try
        {
            var dockable = FindDockable(item);
            if (dockable is null)
            {
                item.Dispose();
                return;
            }

            Factory.CloseDockable(dockable);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to close tool tab '{ToolName}'. ({SceneId})", item.Extension.Name, _sceneId);
        }
    }

    // Releases the open tools whose extension belongs to a package that reloads, keeping their state, their place and
    // their Id (b-editor/beutl#5385). The other tools stay as they are.
    internal IReadOnlyList<HeldToolTab> HoldToolTabs(Func<Type, bool> belongsToExtension)
    {
        var held = new List<HeldToolTab>();
        foreach (BeutlToolDockable tool in Factory.EnumerateTools()
                     .Where(tool => belongsToExtension(tool.ToolContext.Extension.GetType()))
                     .ToList())
        {
            JsonObject? state = new();
            try
            {
                tool.ToolContext.WriteToJson(state);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to save tool state for '{ToolName}' before a reload ({SceneId})",
                    tool.ToolContext.Extension.Name, _sceneId);
                state = null;
            }

            string extensionType = TypeFormat.ToString(tool.ToolContext.Extension.GetType());
            string name = tool.ToolContext.Extension.Name;
            var dock = Factory.FindToolDock(tool);
            string id = tool.Id;
            NewToolTabDockable? place = Factory.ReleaseForReload(tool);
            held.Add(new HeldToolTab(extensionType, name, id, state, place, dock));
        }

        return held;
    }

    // Opens each held tool from the build now loaded, in its place, with its state and Id. Returns those whose
    // extension the build no longer has; their places close.
    internal IReadOnlyList<HeldToolTab> RestoreToolTabs(IReadOnlyList<HeldToolTab> held)
    {
        var missing = new List<HeldToolTab>();
        foreach (HeldToolTab tab in held)
        {
            IToolContext? context = null;
            if (TypeFormat.ToType(tab.ExtensionType) is { } type
                && _editViewModel.ExtensionProvider.AllExtensions.FirstOrDefault(x => x.GetType() == type)
                    is ToolTabExtension extension)
            {
                context = CreateToolContext(extension);
            }

            if (context is null)
            {
                if (tab.Place?.Owner is not null) Factory.CloseDockable(tab.Place);
                missing.Add(tab);
                continue;
            }

            if (tab.State is { } state)
            {
                try
                {
                    context.ReadFromJson(state);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to restore tool state for '{ToolName}' after a reload ({SceneId})",
                        tab.Name, _sceneId);
                }
            }

            BeutlToolDockable? dockable = tab.Place?.Owner is not null
                ? Factory.ReplaceNewToolTab(tab.Place, context, activate: false)
                : OpenToolTab(context, tab.Dock, activate: false) ? FindDockable(context) : null;
            if (dockable is null)
            {
                context.Dispose();
                if (tab.Place?.Owner is not null) Factory.CloseDockable(tab.Place);
                missing.Add(tab);
                continue;
            }

            dockable.Id = tab.Id;
        }

        return missing;
    }

    public void OpenDefaultTabs()
    {
        _logger.LogInformation("Opening default tabs ({SceneId})", _sceneId);

        EnsureDefaultLayout();

        var fallback = Factory.GetAnchoredDock(DockAnchor.Left) ?? Factory.FindFirstToolDock();

        if (_builtInLayout is { } builtIn && BuiltInDockLayouts.GetTools(builtIn) is { } tools)
        {
            foreach ((Type extensionType, DockAnchor anchor) in tools)
            {
                if (_editViewModel.ExtensionProvider.AllExtensions
                        .OfType<ToolTabExtension>()
                        .FirstOrDefault(e => e.GetType() == extensionType) is { } ext)
                {
                    OpenToolTabFromExtension(ext, Factory.GetAnchoredDock(anchor) ?? fallback);
                    if (FindToolContext(extensionType) is { } tool)
                        BuiltInDockLayouts.SetUpTool(builtIn, tool);
                }
            }
        }
        else
        {
            var extensions = _editViewModel.ExtensionProvider.AllExtensions
                .OfType<ToolTabExtension>()
                .Where(e => e.OpenByDefault)
                .OrderBy(e => (int)e.DefaultAnchor)
                .ThenBy(e => e.DefaultOrder);

            foreach (var ext in extensions)
            {
                var target = Factory.GetAnchoredDock(ext.DefaultAnchor) ?? fallback;
                OpenToolTabFromExtension(ext, target);
            }
        }

        if (Factory.GetAnchoredDock(DockAnchor.Bottom) is { } bottomDock)
            bottomDock.ActiveDockable = bottomDock.VisibleDockables?.FirstOrDefault();

        if (Factory.GetAnchoredDock(DockAnchor.Left) is { } leftDock)
            leftDock.ActiveDockable = leftDock.VisibleDockables?.FirstOrDefault();

        if (Factory.GetAnchoredDock(DockAnchor.Right) is { } rightDock)
            rightDock.ActiveDockable = rightDock.VisibleDockables?.FirstOrDefault();
    }

    internal bool OpenToolTabFromExtension(ToolTabExtension ext, IToolDock? target)
    {
        return OpenToolTabFromExtension(ext, target, replacing: null);
    }

    /// <summary>Opens <paramref name="ext"/> in place of an empty tab the add button opened.</summary>
    internal bool ReplaceNewToolTab(NewToolTabDockable newTab, ToolTabExtension ext)
    {
        return OpenToolTabFromExtension(ext, target: null, replacing: newTab);
    }

    private bool OpenToolTabFromExtension(ToolTabExtension ext, IToolDock? target, NewToolTabDockable? replacing)
    {
        if (CreateToolContext(ext) is not { } tab)
        {
            return false;
        }

        if (OpenToolTab(tab, target, replacing))
        {
            return true;
        }

        tab.Dispose();
        return false;
    }

    private IToolContext? CreateToolContext(ToolTabExtension extension)
        => ExtensionGuard.Call(extension, _editViewModel.GetService<INotificationService>(),
            () => extension.TryCreateContext(_editViewModel, out IToolContext? created) ? created : null);

    private void EnsureDefaultLayout()
    {
        if (_layoutInitialized) return;
        BuiltInDockLayout builtIn = _builtInLayout ?? BeutlDockFactory.DefaultLayoutFor(_editViewModel.Scene);
        var layout = Factory.CreateLayout(builtIn);
        Factory.InitLayout(layout);
        ShowLayout(layout);
        _builtInLayout = builtIn;
        _layoutInitialized = true;
    }

    // The floating windows of the layout before go with it, as its tools do.
    private void ShowLayout(IRootDock layout)
    {
        IRootDock previous = Layout.Value;
        Layout.Value = layout;
        previous.ExitWindows.Execute(null);
    }

    /// <summary>
    /// Replaces the current layout with <paramref name="layout"/> and the tools it opens, and opens or closes the
    /// project list as the layout has it.
    /// </summary>
    public void ApplyBuiltInLayout(BuiltInDockLayout layout)
    {
        _logger.LogInformation("Applying the built-in dock layout {Layout} ({SceneId})", layout, _sceneId);

        // Dispose after the swap, and directly — CloseDockable would walk the old tree.
        var previousTools = Factory.EnumerateTools().ToList();

        var root = Factory.CreateLayout(layout);
        Factory.InitLayout(root);
        ShowLayout(root);
        _builtInLayout = layout;
        _layoutInitialized = true;

        DisposeAll(previousTools, "replaced");

        OpenDefaultTabs();
        _editViewModel.OpenSelectionInPropertyTabs();

        IsProjectListExpanded = BuiltInDockLayouts.ShowsProjectList(layout);
    }

    // The project list is the window's, not the dock's, but a layout keeps whether it is open with it. An editor without a
    // window has the setting, as a window that opens now would have it. A scene in a window of its own has no project list, and
    // leaves that of the main window as it is.
    private bool IsProjectListExpanded
    {
        get => _editViewModel.EditorService.IsProjectListExpanded?.Value ?? ProjectListSetting.Value;
        set
        {
            if (IsInWindowOfItsOwn)
                return;

            if (_editViewModel.EditorService.IsProjectListExpanded is { } list)
                list.Value = value;
            else
                ProjectListSetting.Value = value;
        }
    }

    private bool IsInWindowOfItsOwn => _editViewModel.EditorService.FindDetached(_editViewModel) is not null;

    private IProperty<bool> ProjectListSetting
        => _editViewModel.GetRequiredService<GlobalConfiguration>().ViewConfig.IsProjectListExpanded;

    public void Dispose()
    {
        _logger.LogInformation("Disposing DockHostViewModel ({SceneId})", _sceneId);
        foreach (var dockable in Factory.EnumerateTools().ToList())
        {
            Factory.CloseDockable(dockable);
        }

        // One with the preview is still open.
        Layout.Value.ExitWindows.Execute(null);
    }

    public void WriteToJson(JsonObject json)
    {
        _logger.LogInformation("Writing DockHostViewModel to JSON ({SceneId})", _sceneId);
        json["_dockVersion"] = DockVersion;
        json["DockLayout"] = DockLayoutJsonWriter.SaveNode(Layout.Value);
    }

    public void ReadFromJson(JsonObject json)
    {
        _logger.LogInformation("Reading DockHostViewModel from JSON ({SceneId})", _sceneId);

        if (IsCurrentVersion(json) &&
            json.TryGetPropertyValue("DockLayout", out var layoutNode) &&
            layoutNode is JsonObject layoutObj)
        {
            try
            {
                var reader = new DockLayoutJsonReader(
                    Factory, _editViewModel, _logger, _sceneId, restoredTools: null, restoringArrangementOnly: false);
                var restored = reader.RestoreNode(layoutObj);
                if (restored is IRootDock rootDock)
                {
                    Factory.SetRootDock(rootDock);
                    Factory.InitLayout(rootDock);
                    ShowLayout(rootDock);
                    _builtInLayout = null;
                    _layoutInitialized = true;
                }
                else
                {
                    ResetToDefaultLayout("restored root dock was not an IRootDock");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to restore dock layout, using defaults ({SceneId})", _sceneId);
                ResetToDefaultLayout("restore threw an exception");
            }
        }
        else if (BuiltInDockLayouts.TryRead(json, out BuiltInDockLayout? builtIn))
        {
            // A scene that was made to open in a built-in layout and has not been laid out since. The default tabs
            // below lay it out.
            _logger.LogInformation("Opening in the built-in dock layout {Layout} ({SceneId})", builtIn, _sceneId);
            _builtInLayout = builtIn;
        }
        else
        {
            _logger.LogInformation(
                "Dock layout version missing or mismatched, initializing defaults ({SceneId})",
                _sceneId);
        }

        if (!HasOpenTabs())
        {
            OpenDefaultTabs();
        }
    }

    public void ResetLayout()
    {
        ResetToDefaultLayout("user requested");
        OpenDefaultTabs();
        _editViewModel.OpenSelectionInPropertyTabs();
    }

    public bool OpenBehind(IToolContext tool)
    {
        if (!OpenToolTab(tool, target: null, activate: false)) return false;
        if (FindDockable(tool) is { } alone && VisibleOwner(alone) is { ActiveDockable: null })
            Factory.SetActiveDockable(alone);
        return true;
    }

    bool IToolDockHost.IsEditorOpen => !_editViewModel.IsDisposingOrDisposed;

    IDisposable IToolDockHost.KeepOpen(IToolContext tool)
    {
        if (FindDockable(tool) is not { } kept)
            return Disposable.Empty;

        kept.CanClose = false;
        return Disposable.Create(() => kept.CanClose = true);
    }

    /// <summary>
    /// Captures the current layout in the same shape <see cref="WriteToJson"/> writes, and whether the project list
    /// is open with it, for <see cref="ApplyLayout"/> to restore later.
    /// </summary>
    /// <remarks>
    /// Per-tool state (selected element ids, search text, ...) is dropped; it belongs to the scene
    /// it was captured from. Only what a tool has of the layout itself stays, such as the width of the
    /// timeline's layer headers.
    /// </remarks>
    public JsonObject CaptureLayout()
    {
        EnsureDefaultLayout();
        var layout = new JsonObject
        {
            ["_dockVersion"] = DockVersion,
            ["DockLayout"] = DockLayoutJsonWriter.SaveNode(Layout.Value, includeToolState: false),
        };
        // A layout taken in a window of its own does not say, and leaves the project list as it is where it is applied.
        if (!IsInWindowOfItsOwn)
            layout[DockLayoutProjectList.Key] = IsProjectListExpanded;

        return layout;
    }

    /// <summary>
    /// Replaces the current layout with a previously captured one, and opens or closes the project list as it was
    /// captured. A layout that does not say leaves the project list as it is.
    /// </summary>
    /// <remarks>
    /// The outgoing tool contexts are disposed and the incoming layout builds fresh ones against
    /// this editor, so a layout captured elsewhere restores the arrangement only.
    /// </remarks>
    public bool ApplyLayout(JsonObject layout)
    {
        if (!ApplyLayout(layout, openDefaultTabs: true))
            return false;

        if (DockLayoutProjectList.Find(layout) is { } expanded)
            IsProjectListExpanded = expanded;

        return true;
    }

    // The project list stays as it is: the other scene's editor is in the same window.
    internal void InheritLayout(DockHostViewModel source)
        => ApplyLayout(source.CaptureLayout(), openDefaultTabs: source.HasOpenTabs());

    private bool ApplyLayout(JsonObject layout, bool openDefaultTabs)
    {
        _logger.LogInformation("Applying a saved dock layout ({SceneId})", _sceneId);

        // Restore first: a malformed preset must not leave the editor without a layout.
        IRootDock restored;
        // Collects every tool built during the walk, so a mid-walk failure can dispose them.
        var built = new List<BeutlToolDockable>();
        // A saved layout carries only the layout's part of a tool's state (see CaptureLayout), so the readers must
        // be skipped.
        var reader = new DockLayoutJsonReader(
            Factory, _editViewModel, _logger, _sceneId, built, restoringArrangementOnly: true);
        try
        {
            if (!IsCurrentVersion(layout))
            {
                _logger.LogWarning(
                    "Saved dock layout was written by an incompatible version ({SceneId})", _sceneId);
                return false;
            }

            if (!layout.TryGetPropertyValue("DockLayout", out JsonNode? layoutNode)
                || layoutNode is not JsonObject layoutObj)
            {
                _logger.LogWarning("Saved dock layout has no DockLayout node ({SceneId})", _sceneId);
                return false;
            }

            if (reader.RestoreNode(layoutObj) is not IRootDock rootDock)
            {
                _logger.LogWarning("Saved dock layout did not restore to an IRootDock ({SceneId})", _sceneId);
                DisposeAll(built, "partially restored");
                return false;
            }

            restored = rootDock;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to restore a saved dock layout ({SceneId})", _sceneId);
            DisposeAll(built, "partially restored");
            return false;
        }

        // Dispose after the swap, and directly — CloseDockable would walk the old tree.
        var previousTools = Factory.EnumerateTools().ToList();

        Factory.SetRootDock(restored);
        Factory.InitLayout(restored);
        ShowLayout(restored);
        _builtInLayout = null;
        _layoutInitialized = true;

        DisposeAll(previousTools, "replaced");

        if (openDefaultTabs && !HasOpenTabs())
        {
            OpenDefaultTabs();
        }

        _editViewModel.OpenSelectionInPropertyTabs();
        return true;
    }

    // An empty tab left open is part of the layout too, so restoring it must not add the default tools.
    private bool HasOpenTabs()
    {
        return Factory.EnumerateTools().Any()
               || BeutlDockFactory.Traverse(Layout.Value).OfType<NewToolTabDockable>().Any();
    }

    private void DisposeAll(IEnumerable<BeutlToolDockable> tools, string what)
    {
        foreach (BeutlToolDockable tool in tools)
        {
            try
            {
                tool.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to dispose a {What} tool tab ({SceneId})", what, _sceneId);
            }
        }
    }

    private static bool IsCurrentVersion(JsonObject json)
    {
        return json.TryGetPropertyValue("_dockVersion", out JsonNode? node)
               && node is JsonValue value
               && value.TryGetValue(out int version)
               && version == DockVersion;
    }

    private void ResetToDefaultLayout(string reason)
    {
        _logger.LogWarning("Resetting dock layout to defaults ({Reason}, {SceneId})", reason, _sceneId);
        foreach (var tool in Factory.EnumerateTools().ToList())
        {
            try
            {
                Factory.CloseDockable(tool);
            }
            catch
            {
            }
        }

        _layoutInitialized = false;
        _builtInLayout = null;
        EnsureDefaultLayout();
    }
}

// A tool released while its extension reloads. ExtensionType is the persisted name of its ToolTabExtension; Place is
// the empty tab that holds its place, or null when it had none, and Dock the dock it was in.
internal sealed record HeldToolTab(
    string ExtensionType, string Name, string Id, JsonObject? State, NewToolTabDockable? Place, IToolDock? Dock);
