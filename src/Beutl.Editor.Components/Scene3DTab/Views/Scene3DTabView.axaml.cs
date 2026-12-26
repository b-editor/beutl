using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.Scene3DTab.ViewModels;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Models;
using Beutl.Language;
using FluentAvalonia.UI.Controls;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.Scene3DTab.Views;

public sealed partial class Scene3DTabView : UserControl
{
    public Scene3DTabView()
    {
        InitializeComponent();

        Tree.ContextFlyout = CreateRowMenu();
        SearchList.ContextFlyout = CreateRowMenu();

        Tree.AddHandler(ContextRequestedEvent, OnContextRequested, RoutingStrategies.Tunnel);
        SearchList.AddHandler(ContextRequestedEvent, OnContextRequested, RoutingStrategies.Tunnel);
    }

    private Scene3DTabViewModel? ViewModel => DataContext as Scene3DTabViewModel;

    private void TreeSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (
            ViewModel is { IsSyncingSelection: false } vm
            && e.AddedItems.OfType<Scene3DItemViewModel>().LastOrDefault() is { } row
        )
        {
            vm.UserSelectRow(row);
        }
    }

    private void SearchListSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (
            ViewModel is { IsSyncingSelection: false } vm
            && e.AddedItems.OfType<Scene3DItemViewModel>().LastOrDefault() is { } row
        )
        {
            vm.UserSelectRow(row);
        }
    }

    private void VisibilityClick(object? sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { DataContext: Scene3DItemViewModel row } button && ViewModel is { } vm)
        {
            vm.ToggleVisibility(row);
            button.IsChecked = !row.IsHidden.Value;
        }
    }

    private void SearchClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
            return;
        vm.ToggleSearch();
        if (vm.IsSearchOpen.Value)
        {
            SearchBox.Focus();
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (ReferenceEquals(ViewModel, vm) && vm.IsSearchOpen.Value)
                        SearchBox.Focus();
                },
                DispatcherPriority.Input
            );
        }
    }

    private void SearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm || e.Key != Key.Escape)
            return;
        vm.CloseSearch();
        e.Handled = true;
        SearchButton.Focus();
    }

    private void ViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is Visual source && source.FindAncestorOfType<TextBox>(includeSelf: true) is not null)
            return;

        Scene3DTabViewModel? model = ViewModel;
        if (model is null)
            return;
        Scene3DItemViewModel? row = model.SelectedItem;
        if (row is null)
            return;
        if (e.Key == Key.F2)
        {
            if (model.CanRenameRow(row))
                BeginRename(model, row);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete)
        {
            if (model.CanDeleteRow(row))
                model.DeleteRow(row);
            e.Handled = true;
        }
    }

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (ViewModel is { } vm && FindRow(e.Source) is { } row)
            vm.UserSelectRow(row);
    }

    private static Scene3DItemViewModel? FindRow(object? source)
    {
        if (source is StyledElement { DataContext: Scene3DItemViewModel row })
            return row;
        if (source is Visual visual)
        {
            foreach (Visual ancestor in visual.GetVisualAncestors())
            {
                if (ancestor is StyledElement { DataContext: Scene3DItemViewModel parentRow })
                    return parentRow;
            }
        }

        return null;
    }

    private void BeginRename(Scene3DTabViewModel vm, Scene3DItemViewModel row)
    {
        Control anchor = FindRowAnchor(row) ?? (Control)this;
        var flyout = new RenameFlyout { Text = vm.RenameTextOf(row) };
        EventHandler<string?>? handler = null;
        handler = (_, text) =>
        {
            flyout.Confirmed -= handler;
            vm.RenameRow(row, text);
        };
        flyout.Confirmed += handler;
        flyout.ShowAt(anchor);
    }

    private Control? FindRowAnchor(Scene3DItemViewModel row)
    {
        foreach (Control root in new Control[] { Tree, SearchList })
        {
            if (
                root.GetVisualDescendants()
                    .OfType<Grid>()
                    .FirstOrDefault(grid =>
                        grid.Name == "RowRoot" && grid.IsEffectivelyVisible && ReferenceEquals(grid.DataContext, row)
                    ) is
                { } grid
            )
            {
                return grid;
            }
        }

        return null;
    }

    private FAMenuFlyout CreateRowMenu()
    {
        var frame = new FAMenuFlyoutItem
        {
            Text = Strings.Viewport3D_FrameSelected,
            IconSource = new FluentIconSource { Icon = Icon.FullScreenMaximize },
        };
        frame.Click += (_, _) =>
        {
            if (ViewModel is { SelectedItem: { } row } vm)
                vm.FrameRow(row);
        };

        var showOnTimeline = new FAMenuFlyoutItem
        {
            Text = Strings.Scene3DTabShowOnTimeline,
            IconSource = new FluentIconSource { Icon = Icon.Location },
        };
        showOnTimeline.Click += (_, _) =>
        {
            if (ViewModel is { SelectedItem: { } row } vm)
                vm.ShowOnTimelineRow(row);
        };

        var sceneItemsSeparator = new FAMenuFlyoutSeparator();
        var useCamera = new FAMenuFlyoutItem
        {
            Text = Strings.Scene3DTabUseCamera,
            IconSource = new FluentIconSource { Icon = Icon.Camera },
        };
        useCamera.Click += (_, _) =>
        {
            if (ViewModel is { SelectedItem: { } row } vm)
                vm.UseModelCamera(row, 0);
        };

        var cameraMenu = new FAMenuFlyoutSubItem
        {
            Text = Strings.Scene3DTabUseCamera,
            IconSource = new FluentIconSource { Icon = Icon.Camera },
        };
        var addLights = new FAMenuFlyoutItem
        {
            Text = Strings.Scene3DTabAddLights,
            IconSource = new FluentIconSource { Icon = Icon.Lightbulb },
        };
        addLights.Click += (_, _) =>
        {
            if (ViewModel is { SelectedItem: { } row } vm)
                vm.AddModelLights(row);
        };
        var applyAnimation = new FAMenuFlyoutItem
        {
            Text = Strings.Scene3DTabApplyAnimation,
            IconSource = new FluentIconSource { Icon = Icon.Play },
        };
        applyAnimation.Click += (_, _) =>
        {
            if (ViewModel is { SelectedItem: { } row } vm)
            {
                IReadOnlyList<int> animations = vm.ModelAnimationsOf(row);
                if (animations.Count == 1)
                    vm.ApplyModelAnimation(row, animations[0]);
            }
        };
        var applyAnimationMenu = new FAMenuFlyoutSubItem
        {
            Text = Strings.Scene3DTabApplyAnimation,
            IconSource = new FluentIconSource { Icon = Icon.Play },
        };

        var rename = new FAMenuFlyoutItem
        {
            Text = Strings.Rename,
            InputGesture = new KeyGesture(Key.F2),
            IconSource = new FluentIconSource { Icon = Icon.Rename },
        };
        rename.Click += (_, _) =>
        {
            if (ViewModel is { SelectedItem: { } row } vm && vm.CanRenameRow(row))
                BeginRename(vm, row);
        };

        var delete = new FAMenuFlyoutItem
        {
            Text = Strings.Delete,
            InputGesture = new KeyGesture(Key.Delete),
            IconSource = new FluentIconSource { Icon = Icon.Delete },
        };
        delete.Click += (_, _) =>
        {
            if (ViewModel is { SelectedItem: { } row } vm)
                vm.DeleteRow(row);
        };

        var menu = new FAMenuFlyout();
        menu.Items.Add(frame);
        menu.Items.Add(showOnTimeline);
        menu.Items.Add(sceneItemsSeparator);
        menu.Items.Add(useCamera);
        menu.Items.Add(cameraMenu);
        menu.Items.Add(addLights);
        menu.Items.Add(applyAnimation);
        menu.Items.Add(applyAnimationMenu);
        menu.Items.Add(new FAMenuFlyoutSeparator());
        menu.Items.Add(rename);
        menu.Items.Add(delete);
        menu.Opening += (_, e) =>
        {
            if (ViewModel is not { SelectedItem: { } row } vm)
            {
                ((System.ComponentModel.CancelEventArgs)e).Cancel = true;
                return;
            }

            frame.IsEnabled = vm.CanFrameRow(row);
            showOnTimeline.IsEnabled = vm.CanShowOnTimelineRow(row);
            rename.IsEnabled = vm.CanRenameRow(row);
            delete.IsEnabled = vm.CanDeleteRow(row);

            IReadOnlyList<ModelCamera> cameras = vm.ModelCamerasOf(row);
            bool canUseCamera = vm.CanUseModelCamera(row);
            useCamera.IsVisible = cameras.Count == 1;
            useCamera.IsEnabled = canUseCamera;
            cameraMenu.IsVisible = cameras.Count > 1;
            cameraMenu.IsEnabled = canUseCamera;
            cameraMenu.Items.Clear();
            if (cameras.Count > 1)
            {
                for (int i = 0; i < cameras.Count; i++)
                {
                    int index = i;
                    string text = !string.IsNullOrWhiteSpace(cameras[i].Name)
                        ? cameras[i].Name!
                        : TypeDisplayHelpers.GetLocalizedName(
                            cameras[i].OrthographicWidth.HasValue
                                ? typeof(OrthographicCamera)
                                : typeof(PerspectiveCamera)
                        );
                    var item = new FAMenuFlyoutItem { Text = text, IsEnabled = canUseCamera };
                    item.Click += (_, _) =>
                    {
                        if (ViewModel is { SelectedItem: { } currentRow } currentVm)
                            currentVm.UseModelCamera(currentRow, index);
                    };
                    cameraMenu.Items.Add(item);
                }
            }

            addLights.IsVisible = vm.ModelLightsOf(row).Count > 0;
            addLights.IsEnabled = vm.CanAddModelLights(row);
            IReadOnlyList<int> animations = vm.ModelAnimationsOf(row);
            bool canApplyAnimation = vm.CanApplyModelAnimation(row);
            applyAnimation.IsVisible = animations.Count == 1;
            applyAnimation.IsEnabled = canApplyAnimation;
            applyAnimationMenu.IsVisible = animations.Count > 1;
            applyAnimationMenu.IsEnabled = canApplyAnimation;
            applyAnimationMenu.Items.Clear();
            if (animations.Count > 1)
            {
                ModelSource? source = (row.Object as Model3D)?.Source.Value;
                foreach (int animationIndex in animations)
                {
                    string? name =
                        source?.AnimationNames is { } names && animationIndex < names.Count
                            ? names[animationIndex]
                            : null;
                    string text = !string.IsNullOrWhiteSpace(name)
                        ? name!
                        : $"{Strings.Animation} {animationIndex + 1}";
                    var item = new FAMenuFlyoutItem { Text = text, IsEnabled = canApplyAnimation };
                    int index = animationIndex;
                    item.Click += (_, _) =>
                    {
                        if (ViewModel is { SelectedItem: { } currentRow } currentVm)
                            currentVm.ApplyModelAnimation(currentRow, index);
                    };
                    applyAnimationMenu.Items.Add(item);
                }
            }

            sceneItemsSeparator.IsVisible =
                cameras.Count > 0 || addLights.IsVisible || applyAnimation.IsVisible || applyAnimationMenu.IsVisible;
        };
        return menu;
    }
}
