using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.Collections;
using Beutl.Serialization;

namespace Beutl.Configuration;

// How the start page shows the recent projects.
public enum RecentProjectsLayout
{
    Grid,
    List,
}

// Which app icon Beutl shows: the dark tile, the light one, or the one that matches the theme's light or dark look.
public enum AppIconMode
{
    Dark,
    Light,
    FollowTheme,
}

// Settings this section no longer has, dropped rather than kept as unknown members: ShowStorageServices (the file
// browser always shows the registered storage services) and ShowExactBoundaries (the preview does not draw the
// selection's outline).
[DroppedMembers("ShowStorageServices", "ShowExactBoundaries")]
public sealed partial class ViewConfig : ConfigurationBase
{
    // How many commands RecentCommands keeps.
    public const int MaxRecentCommands = 20;

    // Extension ids must remain outside BuiltinThemeIds, whose normalization defines reserved ids.
    private const string DefaultThemeId = FirstPartyThemeIds.DarkBorder;

    public ViewConfig()
    {
        ScanProperties<ViewConfig>();
        RecentFiles.CollectionChanged += (_, _) => OnChanged();
        RecentProjects.CollectionChanged += (_, _) => OnChanged();
        ProjectListOrder.CollectionChanged += (_, _) => OnChanged();
        PinnedToolTabs.CollectionChanged += (_, _) => OnChanged();
        WindowProjectFiles.CollectionChanged += (_, _) => OnChanged();
        RecentCommands.CollectionChanged += (_, _) => OnChanged();
    }

    // Serialize and Deserialize write and read the theme, the window bounds and the lists themselves.
    [NotAutoSerialized]
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<string> Theme { get; } = Property.CreateValue(DefaultThemeId);

    // The icon of Beutl's windows, title bars and Information page, and on macOS of the Dock while Beutl runs.
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<AppIconMode> AppIcon { get; } = Property.CreateValue(AppIconMode.Dark);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<CultureInfo> UICulture { get; } = Property.CreateValue(CultureInfo.InstalledUICulture);

    [NotAutoSerialized]
    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<(int X, int Y)?> WindowPosition { get; } = Property.CreateValue<(int X, int Y)?>(null);

    [NotAutoSerialized]
    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<(int Width, int Height)?> WindowSize { get; } = Property.CreateValue<(int Width, int Height)?>(null);

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<bool?> IsWindowMaximized { get; } = Property.CreateValue<bool?>(null);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> UseCustomAccentColor { get; } = Property.CreateValue(false);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<string?> CustomAccentColor { get; } = Property.CreateValue<string?>(null);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<RecentProjectsLayout> RecentProjectsLayout { get; } = Property.CreateValue(Configuration.RecentProjectsLayout.Grid);

    // Whether the project list beside the editor was open when last used; closed, the editor area takes the whole
    // width. Each project remembers its own state in its view state, and this is what a project without one opens
    // with. It starts closed, so the editor keeps its full width until the user opens the list from the title bar.
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> IsProjectListExpanded { get; } = Property.CreateValue(false);

    // How wide the project list is, without its divider, as last dragged. Like the window's size it belongs to this
    // machine's screen. The pane shows it within the limits the window leaves, so a value out of range is harmless.
    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<double> ProjectListWidth { get; } = Property.CreateValue(256d);

    // macOS only: whether context menus and context flyouts appear as native menus.
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> UseNativeContextMenus { get; } = Property.CreateValue(true);

    // Whether nothing in the UI travels or changes size over time: what appears still fades, in place.
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> ReduceMotion { get; } = Property.CreateValue(false);

    [NotAutoSerialized]
    [SyncScope(SettingSyncScope.NotSynced)]
    public IListProperty<string> RecentFiles { get; } = new ListProperty<string> { AffectsRender = false };

    [NotAutoSerialized]
    [SyncScope(SettingSyncScope.NotSynced)]
    public IListProperty<string> RecentProjects { get; } = new ListProperty<string> { AffectsRender = false };

    // The recent projects in the order the project list shows them, which the list itself keeps up to date. A project keeps
    // its place when it is opened again, so that switching projects moves no row, and one that is new to the list comes
    // first. RecentProjects stays in the order of last use. The files are those of this machine.
    [NotAutoSerialized]
    [SyncScope(SettingSyncScope.NotSynced)]
    public IListProperty<string> ProjectListOrder { get; } = new ListProperty<string> { AffectsRender = false };

    // The tool tabs pinned to the top of the new-tab page, as extension type names in the order they were pinned.
    [NotAutoSerialized]
    [SyncScope(SettingSyncScope.Shared)]
    public IListProperty<string> PinnedToolTabs { get; } = new ListProperty<string> { AffectsRender = false };

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string?> LastOpenedProjectFile { get; } = Property.CreateValue<string?>(null);

    // The project files that the main windows show, one for each window that shows a project, the window used last at the
    // end. A crash ends every window, and the next start offers to open each of them again in a window of its own. With
    // none left, it offers LastOpenedProjectFile, as it did when there was one window. The files are those of this machine.
    [NotAutoSerialized]
    [SyncScope(SettingSyncScope.NotSynced)]
    public IListProperty<string> WindowProjectFiles { get; } = new ListProperty<string> { AffectsRender = false };

    // The ids of the commands last run from the command palette, the latest first, which it lists before the others.
    [NotAutoSerialized]
    [SyncScope(SettingSyncScope.NotSynced)]
    public IListProperty<string> RecentCommands { get; } = new ListProperty<string> { AffectsRender = false };

    // The template the last project was created from, which the new project dialog selects first.
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<string?> LastProjectTemplate { get; } = Property.CreateValue<string?>(null);

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);

        Theme.Value = context is IJsonSerializationContext jsonContext
            ? NormalizeThemeId(jsonContext.GetNode(nameof(Theme)))
            : DefaultThemeId;

        // A missing or null key keeps the existing empty list (Replace(null) throws).
        if (TryReadValue(context, nameof(RecentFiles), out CoreList<string>? recentFiles) && recentFiles is not null)
        {
            RecentFiles.Replace(recentFiles);
        }

        if (TryReadValue(context, nameof(RecentProjects), out CoreList<string>? recentProjects) && recentProjects is not null)
        {
            RecentProjects.Replace(recentProjects);
        }

        if (TryReadValue(context, nameof(ProjectListOrder), out CoreList<string>? projectListOrder) && projectListOrder is not null)
        {
            ProjectListOrder.Replace(projectListOrder);
        }

        if (TryReadValue(context, nameof(PinnedToolTabs), out CoreList<string>? pinnedToolTabs) && pinnedToolTabs is not null)
        {
            PinnedToolTabs.Replace(pinnedToolTabs);
        }

        if (TryReadValue(context, nameof(WindowProjectFiles), out CoreList<string>? windowProjectFiles) && windowProjectFiles is not null)
        {
            WindowProjectFiles.Replace(windowProjectFiles);
        }

        if (TryReadValue(context, nameof(RecentCommands), out CoreList<string>? recentCommands) && recentCommands is not null)
        {
            RecentCommands.Replace(recentCommands);
        }

        WindowPosition.Value = null;
        if (TryReadValue(context, nameof(WindowPosition), out WindowPositionRecord? pos) && pos is not null)
        {
            WindowPosition.Value = (pos.X, pos.Y);
        }

        WindowSize.Value = null;
        if (TryReadValue(context, nameof(WindowSize), out WindowSizeRecord? size) && size is not null)
        {
            WindowSize.Value = (size.Width, size.Height);
        }
    }

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);
        context.SetValue(nameof(Theme), Theme.Value);
        context.SetValue(nameof(RecentFiles), RecentFiles);
        context.SetValue(nameof(RecentProjects), RecentProjects);
        context.SetValue(nameof(ProjectListOrder), ProjectListOrder);
        context.SetValue(nameof(PinnedToolTabs), PinnedToolTabs);
        context.SetValue(nameof(WindowProjectFiles), WindowProjectFiles);
        context.SetValue(nameof(RecentCommands), RecentCommands);

        if (WindowPosition.Value.HasValue)
        {
            (int x, int y) = WindowPosition.Value.Value;
            context.SetValue(nameof(WindowPosition), new WindowPositionRecord(x, y));
        }

        if (WindowSize.Value.HasValue)
        {
            (int width, int height) = WindowSize.Value.Value;
            context.SetValue(nameof(WindowSize), new WindowSizeRecord(width, height));
        }
    }

    public void UpdateRecentFile(string filename)
    {
        RecentFiles.Remove(filename);
        RecentFiles.Insert(0, filename);
    }

    public void UpdateRecentProject(string filename)
    {
        RecentProjects.Remove(filename);
        RecentProjects.Insert(0, filename);
    }

    public void UpdateRecentCommand(string commandId)
    {
        RecentCommands.Replace([commandId, .. RecentCommands.Where(id => id != commandId).Take(MaxRecentCommands - 1)]);
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs args)
    {
        base.OnPropertyChanged(args);
        if (args.PropertyName is nameof(Theme) or nameof(AppIcon) or nameof(UICulture) or nameof(UseCustomAccentColor) or nameof(CustomAccentColor) or nameof(RecentProjectsLayout) or nameof(IsProjectListExpanded) or nameof(ProjectListWidth) or nameof(UseNativeContextMenus) or nameof(ReduceMotion) or nameof(LastOpenedProjectFile) or nameof(LastProjectTemplate))
        {
            OnChanged();
        }
    }

    // Migrate legacy <2.0 ViewTheme enum values (a JSON number, or a PascalCase name) to the stable
    // lowercase id. Missing, corrupt, and pre-2.0-default values use the current default.
    private static string NormalizeThemeId(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return DefaultThemeId;
        }

        // A JSON number is only ever the legacy enum; ids are persisted as strings.
        if (value.TryGetValue(out int legacyEnum))
        {
            return BuiltinThemeIds.TryFromLegacyEnum(legacyEnum) ?? DefaultThemeId;
        }

        return BuiltinThemeIds.TryNormalize(value.TryGetValue(out string? raw) ? raw : null) ?? DefaultThemeId;
    }

    private record WindowPositionRecord(int X, int Y);

    private record WindowSizeRecord(int Width, int Height);
}
