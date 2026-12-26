using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class TimelineTabView
{
    private void PopulateAddElementSubMenu()
    {
        AddElementSubMenu.Items.Clear();
        if (ViewModel is not { } viewModel)
            return;
        foreach (LibraryItem item in viewModel.GetRequiredService<LibraryService>().Items)
        {
            Control? menuItem = CreateMenuItemForLibraryItem(item);
            if (menuItem != null)
            {
                AddElementSubMenu.Items.Add(menuItem);
            }
        }
    }

    private Control? CreateMenuItemForLibraryItem(LibraryItem item)
    {
        switch (item)
        {
            case SingleTypeLibraryItem single when single.Format == KnownLibraryItemFormats.EngineObject:
            {
                var menuItem = new FAMenuFlyoutItem
                {
                    Text = single.DisplayName,
                    Tag = new LibraryElementItem(single.Id, single.ImplementationType),
                };
                menuItem.Click += AddElementWithTypeClick;
                return menuItem;
            }

            case MultipleTypeLibraryItem multiple
                when multiple.Types.TryGetValue(KnownLibraryItemFormats.EngineObject, out Type? type):
            {
                var menuItem = new FAMenuFlyoutItem
                {
                    Text = multiple.DisplayName,
                    Tag = new LibraryElementItem(null, type),
                };
                menuItem.Click += AddElementWithTypeClick;
                return menuItem;
            }

            case GroupLibraryItem group:
            {
                var subItems = new List<Control>();
                foreach (LibraryItem child in group.Items)
                {
                    Control? childItem = CreateMenuItemForLibraryItem(child);
                    if (childItem != null)
                    {
                        subItems.Add(childItem);
                    }
                }

                if (subItems.Count == 0)
                    return null;

                var subMenu = new FAMenuFlyoutSubItem { Text = group.DisplayName };
                foreach (Control subItem in subItems)
                {
                    subMenu.Items.Add(subItem);
                }
                return subMenu;
            }

            default:
                return null;
        }
    }

    private void AddElementWithTypeClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null)
            return;
        if (sender is not FAMenuFlyoutItem { Tag: LibraryElementItem item })
            return;

        bool joinsGroups = IsClickInGroup(ViewModel);
        AddEngineObjectAtClick(
            ViewModel,
            ViewModel.GetRequiredService<LibraryService>(),
            item.LibraryItemId,
            item.Type,
            description => description with { JoinsGroups = joinsGroups }
        );
    }

    // An empty group shows a row below it, and what is added there goes into the group.
    private static bool IsClickInGroup(TimelineTabViewModel viewModel) =>
        viewModel.IsInGroupBox(viewModel.CalculateClickedLayer(), viewModel.ClickedFrame);

    private static void AddEngineObjectAtClick(
        TimelineTabViewModel viewModel,
        LibraryService libraryService,
        string? libraryItemId,
        Type type,
        Func<ElementDescription, ElementDescription> place
    )
    {
        ElementDescription description = LibraryElementDescription.Create(
            libraryService,
            libraryItemId,
            type,
            viewModel.ClickedFrame,
            s_defaultElementLength,
            viewModel.CalculateClickedLayer()
        );
        viewModel.AddElement.Execute(place(description));
    }

    // An HTML file whose clips become the elements of the timeline, or a page that is one element: the same as dropping it.
    private async void AddHtmlCompositionClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        IReadOnlyList<IStorageFile> files = await topLevel.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("HTML File") { Patterns = ["*.html", "*.htm"] }],
            }
        );
        if (SceneFileDrop.GetLocalPaths(files) is not { Length: > 0 } paths)
            return;

        await AddDroppedFilesAsync(viewModel, paths);
    }

    private void AddAdjustmentLayerClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null)
            return;

        ViewModel.AddElement.Execute(
            new ElementDescription(
                ViewModel.ClickedFrame,
                s_defaultElementLength,
                ViewModel.CalculateClickedLayer(),
                new ElementSource.EngineObject(() => new Beutl.Graphics.SourceBackdrop { Clear = { Value = true } }),
                Name: Strings.AdjustmentLayer
            )
            {
                JoinsGroups = IsClickInGroup(ViewModel),
            }
        );
    }

    private void PopulateAddFromTemplateSubMenu()
    {
        AddFromTemplateSubMenu.Items.Clear();
        if (ViewModel is not { } viewModel)
            return;
        var templates = viewModel.GetRequiredService<ObjectTemplateService>();
        TemplateMenu.Populate(
            AddFromTemplateSubMenu,
            templates,
            ElementTemplateResolver.FindElementTemplates(templates),
            template =>
            {
                var menuItem = new FAMenuFlyoutItem { Text = template.Name.Value, Tag = template };
                menuItem.Click += AddElementFromTemplateClick;
                return menuItem;
            }
        );

        AddFromTemplateSubMenu.IsEnabled = AddFromTemplateSubMenu.Items.Count > 0;
    }

    private void AddElementFromTemplateClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null)
            return;
        if (sender is not FAMenuFlyoutItem { Tag: ObjectTemplateItem template })
            return;

        ElementDescription description = ElementTemplateResolver.CreateDescription(
            template,
            ViewModel.ClickedFrame,
            ViewModel.CalculateClickedLayer()
        );
        ViewModel.AddElement.Execute(description with { JoinsGroups = IsClickInGroup(ViewModel) });
    }

    private void ShowSceneSettings(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            SceneSettingsTabHelper.Show(viewModel.EditorContext);
        }
    }

    private void ShowBpmGridFlyout(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null)
            return;

        TimelineHelper.ShowBpmGridFlyout(ViewModel.Options, TimelinePanel, ViewModel.EditorContext);
    }
}
