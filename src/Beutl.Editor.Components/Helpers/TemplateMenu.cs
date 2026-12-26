using Beutl.Editor.Services;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.Helpers;

internal static class TemplateMenu
{
    /// <summary>
    /// Fills <paramref name="menu"/> with the templates, one submenu per directory that sets them apart.
    /// </summary>
    public static void Populate(
        FAMenuFlyoutSubItem menu,
        ObjectTemplateService service,
        IEnumerable<ObjectTemplateItem> templates,
        Func<ObjectTemplateItem, FAMenuFlyoutItem> createItem
    )
    {
        menu.Items.Clear();
        Add(menu, ObjectTemplateFolder.Create(service, templates).SkipSingleFolders(), createItem);
    }

    private static void Add(
        FAMenuFlyoutSubItem menu,
        ObjectTemplateFolder folder,
        Func<ObjectTemplateItem, FAMenuFlyoutItem> createItem
    )
    {
        foreach (ObjectTemplateFolder child in folder.Folders)
        {
            var subMenu = new FAMenuFlyoutSubItem { Text = child.Name };
            Add(subMenu, child, createItem);
            menu.Items.Add(subMenu);
        }

        foreach (ObjectTemplateItem template in folder.Templates)
        {
            menu.Items.Add(createItem(template));
        }
    }
}
