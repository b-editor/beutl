using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SubjectFraming;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// The menus of the bar, of a file and of the page behind the files, and the one that asks about a file of the same name.
public partial class FileBrowserTabView
{
    private static readonly KeyModifiers s_command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    // Whether the question about a file of the same name comes where the files were dropped.
    private bool _asksAtPointer;

    // The menu that was opened last, for tests.
    internal FAMenuFlyout? OpenedMenu { get; private set; }

    private static FAMenuFlyoutItem CreateItem(
        string text, Action click, Icon? icon = null, string? feature = null, KeyGesture? gesture = null, object? tag = null)
    {
        var item = new FAMenuFlyoutItem { Text = text, Tag = tag, InputGesture = gesture };
        if (icon is { } symbol)
            item.IconSource = new FluentIconSource { Icon = symbol };
        if (feature != null)
            UsageTracking.SetFeature(item, "FileBrowser." + feature);
        item.Click += (_, _) => click();
        return item;
    }

    private void OnViewClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel) return;

        var menu = new FAMenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        AddMode(FileBrowserViewMode.Icon, Strings.IconView);
        AddMode(FileBrowserViewMode.List, Strings.ListView);
        // The project's media are in one list, whatever folders they are in.
        if (viewModel.Page.Value == FileBrowserPage.Folder)
            AddMode(FileBrowserViewMode.Tree, Strings.TreeView);
        // The tree is by name. A search shows a list in its place.
        if (!FolderTree.IsVisible)
        {
            menu.Items.Add(new FAMenuFlyoutSeparator());
            menu.Items.Add(new FAMenuFlyoutItem { Text = Strings.FileBrowser_SortBy, IsEnabled = false });
            AddSort(FileBrowserSort.Added, Strings.FileBrowser_DateAdded);
            AddSort(FileBrowserSort.Name, Strings.Name);
            AddSort(FileBrowserSort.Size, Strings.Size);
        }
        if (viewModel.Page.Value == FileBrowserPage.Project && viewModel.KnowsUse)
        {
            menu.Items.Add(new FAMenuFlyoutSeparator());
            var unused = new FAToggleMenuFlyoutItem { Text = Strings.FileBrowser_UnusedOnly, IsChecked = viewModel.ShowsUnusedOnly.Value, Tag = "UnusedOnly" };
            UsageTracking.SetFeature(unused, "FileBrowser.UnusedOnly");
            unused.Click += (_, _) => viewModel.ShowsUnusedOnly.Value = !viewModel.ShowsUnusedOnly.Value;
            menu.Items.Add(unused);
        }

        OpenedMenu = menu;
        menu.ShowAt(ViewModeButton);

        void AddMode(FileBrowserViewMode mode, string text)
        {
            FileBrowserViewMode shown = viewModel.Page.Value == FileBrowserPage.Project && viewModel.ViewMode.Value == FileBrowserViewMode.Tree
                ? FileBrowserViewMode.List
                : viewModel.ViewMode.Value;
            var item = new FARadioMenuFlyoutItem { Text = text, GroupName = "FileBrowserView", IsChecked = shown == mode, Tag = mode };
            UsageTracking.SetFeature(item, "FileBrowser.ViewMode");
            item.Click += (_, _) => viewModel.ViewMode.Value = mode;
            menu.Items.Add(item);
        }

        void AddSort(FileBrowserSort sort, string text)
        {
            var item = new FARadioMenuFlyoutItem
            {
                Text = text,
                GroupName = "FileBrowserSort",
                IsChecked = viewModel.CurrentSort.Value == sort,
                Tag = sort,
            };
            UsageTracking.SetFeature(item, "FileBrowser.Sort");
            item.Click += (_, _) => viewModel.CurrentSort.Value = sort;
            menu.Items.Add(item);
        }
    }

    private void OnMenuClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel) return;

        var menu = new FAMenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        AddPageItems(menu, viewModel);
        menu.Items.Add(CreateItem(
            Strings.FileBrowser_ChooseFolder, () => _ = FilePlacesView.ChooseFolderAsync(this, viewModel), Icon.FolderOpen, "OpenFolder"));
        if (viewModel.ProjectAssets != null)
        {
            menu.Items.Add(new FAMenuFlyoutSeparator());
            FAMenuFlyoutItem assets = CreateItem(ProjectAssetsStrings.MenuLabel, viewModel.OpenProjectAssets, Icon.Broom, "ProjectAssets", tag: "ProjectAssets");
            assets.IsEnabled = viewModel.CanManageProjectAssets.Value;
            menu.Items.Add(assets);
        }

        OpenedMenu = menu;
        menu.ShowAt(MenuButton);
    }

    // What can be done with the page and not with one of its files.
    private void AddPageItems(FAMenuFlyout menu, FileBrowserTabViewModel viewModel)
    {
        if (viewModel.Page.Value == FileBrowserPage.Folder)
            menu.Items.Add(CreateItem(Strings.NewFolder, viewModel.CreateNewFolder, Icon.FolderAdd, "NewFolder"));
        if (viewModel.TargetDirectory != null)
        {
            menu.Items.Add(CreateItem(
                Strings.Paste, () => _ = PasteAsync(), Icon.ClipboardPaste, "Paste", new KeyGesture(Key.V, s_command)));
        }

        menu.Items.Add(CreateItem(Strings.Refresh, viewModel.Refresh, Icon.ArrowClockwise, "Refresh", new KeyGesture(Key.F5)));
    }

    private void OnFilesContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Handled || ViewModel is not { } viewModel || !viewModel.ShowLocalBrowser.Value || e.Source is TextBox) return;

        FileEntryControl? entry = FilePage.FindEntry(e.Source) ?? FindTreeEntry(e.Source);
        bool isOnPage = (e.Source as Visual) is { } source && (Files.IsVisualAncestorOf(source) || ReferenceEquals(Files, source)
            || EmptyPage.IsVisualAncestorOf(source) || FolderTree.IsVisualAncestorOf(source));
        FAMenuFlyout? menu = entry?.Item is { } item ? CreateFileMenu(viewModel, item, entry)
            : isOnPage ? new FAMenuFlyout()
            : null;
        if (menu == null) return;

        if (entry == null)
            AddPageItems(menu, viewModel);
        e.Handled = true;
        OpenedMenu = menu;
        // A menu that the keyboard asks for comes at the file.
        menu.ShowAt(entry ?? (Control)this, showAtPointer: e.TryGetPosition(this, out _));
    }

    internal FAMenuFlyout CreateFileMenu(FileBrowserTabViewModel viewModel, FileSystemItemViewModel item, FileEntryControl entry)
    {
        var menu = new FAMenuFlyout();
        bool isPlace = IsPlace(entry) || NodeTemplateFolder.Is(item.FullPath);
        IReadOnlyList<FileSystemItemViewModel> targets = isPlace ? [item] : GetTargets(item);
        bool isSingle = targets.Count == 1;

        if (item.IsDirectory && isSingle)
        {
            menu.Items.Add(CreateItem(
                Strings.Open, () => OpenPlace(item), Icon.FolderOpen, "Open"));
        }

        if (targets.Any(viewModel.CanAdd))
        {
            menu.Items.Add(CreateItem(
                Strings.Library_AddAtPlayhead, () => _ = AddAsync(targets, entry), Icon.Add, "AddAtPlayhead", tag: "Add"));
        }

        if (isSingle && viewModel.CanReplaceSelected(item))
        {
            menu.Items.Add(CreateItem(
                Strings.FileBrowser_ReplaceSelected, () => _ = viewModel.ReplaceSelectedAsync(item), Icon.ArrowSwap, "ReplaceSelected", tag: "ReplaceSelected"));
        }

        if (isSingle && item.Entry.Scene != null)
            menu.Items.Add(CreateItem(Strings.Open, () => viewModel.OpenScene(item), Icon.Open, "OpenScene", tag: "OpenScene"));
        if (isSingle && item.Entry.Scene is { Children.Count: > 0 } scene && viewModel.EditorContext.GetService<ISceneShapeCopier>() is { } copier)
        {
            var shapes = new FAMenuFlyoutSubItem
            {
                Text = Strings.DuplicateInOtherShape,
                IconSource = new FluentIconSource { Icon = Icon.DocumentCopy },
                Tag = "DuplicateInOtherShape",
            };
            foreach (FAMenuFlyoutItem shape in SceneShapeMenu.CreateItems(copier, scene, "FileBrowser.DuplicateInOtherShape")) shapes.Items.Add(shape);
            menu.Items.Add(shapes);
        }
        if (isSingle && item.IsMissing.Value && viewModel.CanRelink)
            menu.Items.Add(CreateItem(MissingMediaStrings.Title, () => _ = viewModel.RelinkAsync(item), Icon.Link, "Relink", tag: "Relink"));
        if (isSingle && viewModel.IsUsed(item))
        {
            menu.Items.Add(CreateItem(
                Strings.Scene3DTabShowOnTimeline, () => viewModel.ShowUsers(item), Icon.Timeline, "ShowOnTimeline", tag: "ShowOnTimeline"));
        }

        if (isSingle && viewModel.CanPreview(item))
        {
            menu.Items.Add(CreateItem(
                Strings.Preview, () =>
                {
                    viewModel.Preview(item);
                    // The arrows go on to the next video from here.
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => entry.Focus(), Avalonia.Threading.DispatcherPriority.Background);
                }, Icon.Play, "Preview", new KeyGesture(Key.Space), "Preview"));
        }

        if (isSingle && viewModel.CanListen(item))
        {
            bool isHeard = viewModel.GetPlayback(item) != null;
            menu.Items.Add(CreateItem(
                isHeard ? Strings.Stop : Strings.FileBrowser_Listen, () => viewModel.ToggleListening(item), isHeard ? Icon.Stop : Icon.Play,
                "Listen", new KeyGesture(Key.Space), "Listen"));
        }

        if (targets.Any(viewModel.CanGenerateProxy))
        {
            menu.Items.Add(CreateItem(
                Strings.FileBrowser_GenerateProxy, () => _ = viewModel.GenerateProxiesAsync(targets), Icon.VideoClipMultiple, "GenerateProxy", tag: "GenerateProxy"));
        }

        // What follows needs a file or a folder of the user.
        if (targets.Any(target => !target.IsDirectory && !target.IsFile) || (!isPlace && targets.Any(target => !target.CanChange))) return menu;

        if (isSingle)
        {
            if (!item.IsDirectory)
                menu.Items.Add(CreateItem(Strings.FileBrowser_OpenWithDefaultApp, () => viewModel.OpenFile(item.FullPath), Icon.Open, "Open", tag: "OpenFile"));
            menu.Items.Add(CreateItem(
                FileManagerLauncher.MenuHeader, () => _ = viewModel.OpenInFileManagerAsync(item), Icon.OpenFolder, "OpenInFileManager",
                tag: "OpenInFileManager"));
            if (!item.IsDirectory && AgentComposerLauncher.IsAvailable(viewModel.EditorContext))
            {
                menu.Items.Add(CreateItem(
                    AgentStrings.SendToAgent, () => _ = AgentComposerLauncher.SendFileAsync(viewModel.EditorContext, item.FullPath), Icon.Bot,
                    tag: "SendToAgent"));
            }
        }

        // A place is only a way to the folder, whose files are not at stake there.
        if (!isPlace)
        {
            menu.Items.Add(new FAMenuFlyoutSeparator());
            menu.Items.Add(CreateItem(
                Strings.Copy, () => _ = CopyAsync(targets), Icon.Copy, "Copy", new KeyGesture(Key.C, s_command), "Copy"));
            if (isSingle)
                menu.Items.Add(CreateItem(Strings.RenameMenu, () => StartRename(item, entry), Icon.Rename, "Rename", new KeyGesture(Key.F2), "Rename"));
            menu.Items.Add(CreateItem(
                Strings.FileBrowser_MoveToTrash, () => _ = viewModel.DeleteItemsAsync(targets), Icon.Delete, "Delete",
                new KeyGesture(Key.Delete), "Delete"));
        }

        if (isSingle)
            AddPlaceItems(menu, viewModel, item, isPlace);
        return menu;
    }

    private static void AddPlaceItems(FAMenuFlyout menu, FileBrowserTabViewModel viewModel, FileSystemItemViewModel item, bool isPlace)
    {
        // Templates and materials are always among the favorites.
        bool isFixed = isPlace && viewModel.IsFixedFavorite(item);
        string? sharedName = viewModel.GetSharedMediaFolderName(item);
        bool canShare = item.IsDirectory && viewModel.IsSharedMediaFolderAvailable;
        if (isFixed && !canShare) return;

        menu.Items.Add(new FAMenuFlyoutSeparator());
        if (!isFixed)
        {
            bool isFavorite = viewModel.Favorites.Contains(item.FullPath);
            menu.Items.Add(CreateItem(
                isFavorite ? Strings.RemoveFromFavorites : Strings.AddToFavorites,
                () => viewModel.ToggleFavorite(item.FullPath),
                Icon.Star, "ToggleFavoriteContextMenu", tag: "FavoriteToggle"));
        }

        if (!canShare) return;

        var shared = new FAToggleMenuFlyoutItem
        {
            Text = sharedName is null ? Strings.UseAsSharedMediaFolder : string.Format(Strings.SharedMediaFolderIs, sharedName),
            IconSource = new FluentIconSource { Icon = Icon.Folder },
            IsChecked = sharedName is not null,
            IsEnabled = sharedName is null,
            Tag = "SharedMediaFolder",
        };
        UsageTracking.SetFeature(shared, "FileBrowser.SharedMediaFolder");
        shared.Click += (_, _) =>
        {
            viewModel.UseAsSharedMediaFolder(item);
            viewModel.RefreshPlaces();
        };
        menu.Items.Add(shared);
    }

    // Asks what to do with a file whose name is taken. One click answers, and closing the menu cancels.
    private Task<FileConflictChoice?> ChooseConflictAsync(FileConflict conflict)
    {
        var closed = new TaskCompletionSource<FileConflictChoice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        FileConflictChoice? chosen = null;
        var menu = new FAMenuFlyout();
        menu.Items.Add(new FAMenuFlyoutItem
        {
            Text = string.Format(CultureInfo.CurrentCulture, Strings.FileBrowser_FileExists, conflict.Name),
            IsEnabled = false,
        });
        foreach (FAMenuFlyoutItemBase answer in CreateAnswers(forRest: false))
            menu.Items.Add(answer);
        if (conflict.Remaining > 0)
        {
            menu.Items.Add(new FAMenuFlyoutSeparator());
            var all = new FAMenuFlyoutSubItem
            {
                Text = string.Format(CultureInfo.CurrentCulture, Strings.FileBrowser_ForAllFiles, conflict.Remaining + 1),
            };
            foreach (FAMenuFlyoutItemBase answer in CreateAnswers(forRest: true))
                all.Items.Add(answer);
            menu.Items.Add(all);
        }

        // An item reports its click before the menu closes.
        menu.Closed += (_, _) => closed.TrySetResult(chosen);
        // A file dragged from another app leaves that app in front, where a click would only bring Beutl back.
        (TopLevel.GetTopLevel(this) as Window)?.Activate();
        OpenedMenu = menu;
        if (_asksAtPointer)
        {
            menu.ShowAt(this, showAtPointer: true);
        }
        else
        {
            menu.Placement = PlacementMode.Center;
            menu.ShowAt(this);
        }

        return closed.Task;

        IEnumerable<FAMenuFlyoutItemBase> CreateAnswers(bool forRest)
        {
            yield return Create(Strings.FileBrowser_KeepBoth, FileConflictAnswer.KeepBoth, true);
            yield return Create(Strings.FileBrowser_ReplaceFile, FileConflictAnswer.Replace, forRest || conflict.CanReplace);
            yield return Create(Strings.FileBrowser_DoNotAdd, FileConflictAnswer.Skip, true);

            FAMenuFlyoutItem Create(string text, FileConflictAnswer answer, bool isEnabled)
            {
                var item = new FAMenuFlyoutItem { Text = text, IsEnabled = isEnabled, Tag = answer };
                item.Click += (_, _) => chosen = new FileConflictChoice(answer, forRest);
                return item;
            }
        }
    }
}
