using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public static class TemplateMenuHelper
{
    public static void AddMenus(FAMenuFlyout menuFlyout, Control control)
    {
        FAMenuFlyoutSubItem? applySubMenu = null;
        FAMenuFlyoutSubItem? addSubMenu = null;

        menuFlyout.Opening += (_, _) =>
        {
            if (applySubMenu is null)
            {
                var dataContext = control
                    .GetObservable(StyledElement.DataContextProperty)
                    .Select(obj => obj as IObjectEditorCommands);

                var saveMenu = new FAMenuFlyoutItem { Text = Strings.SaveAsTemplateMenu };
                saveMenu.Bind(
                    InputElement.IsEnabledProperty,
                    dataContext.Select(d => d?.CanSaveAsTemplate ?? Observable.ReturnThenNever(false)).Switch()
                );
                saveMenu.Click += (_, _) =>
                {
                    if (
                        control.DataContext is not IObjectEditorCommands { IsDisposed: false } vm
                        || vm.GetTemplateTarget() is not { } target
                    )
                        return;

                    var templates = ((IServiceProvider)vm).GetRequiredService<ObjectTemplateService>();
                    var notifications = ((IServiceProvider)vm).GetRequiredService<INotificationService>();
                    TemplateSaving.ShowSaveFlyout(
                        notifications,
                        templates,
                        ((IServiceProvider)vm).GetService<Media.FontManager>(),
                        control,
                        target,
                        templates.GetUniqueName(vm.GetTemplateDefaultName()),
                        showAtPointer: true,
                        () => notifications.ShowInformation(Strings.Templates, Strings.TemplateSaved)
                    );
                };

                applySubMenu = new FAMenuFlyoutSubItem { Text = Strings.ApplyTemplate };
                addSubMenu = new FAMenuFlyoutSubItem { Text = Strings.AddFromTemplate };

                var separator = new FAMenuFlyoutSeparator();
                separator.Bind(
                    Visual.IsVisibleProperty,
                    dataContext.Select(d => d?.CanSaveAsTemplate ?? Observable.ReturnThenNever(false)).Switch()
                );
                menuFlyout.Items.Add(separator);
                menuFlyout.Items.Add(saveMenu);
                menuFlyout.Items.Add(applySubMenu);
                menuFlyout.Items.Add(addSubMenu);
            }

            RebuildTemplateSubMenus(control, applySubMenu, addSubMenu!);
        };
    }

    private static void RebuildTemplateSubMenus(
        Control control,
        FAMenuFlyoutSubItem applySubMenu,
        FAMenuFlyoutSubItem addSubMenu
    )
    {
        applySubMenu.Items.Clear();
        addSubMenu.Items.Clear();

        if (control.DataContext is not IObjectEditorCommands { IsDisposed: false } vm)
        {
            applySubMenu.IsVisible = true;
            addSubMenu.IsVisible = false;
            applySubMenu.IsEnabled = false;
            return;
        }

        bool isListItem = vm.IsListItemAdapter();
        bool isGroup = vm.IsTemplateGroup;
        var service = ((IServiceProvider)vm).GetRequiredService<ObjectTemplateService>();
        var templates = vm.GetApplicableTemplates(service).ToList();

        if (isListItem)
        {
            // ListItem: 「テンプレートを適用」(置き換え) と「テンプレートから追加」(親リストに追加) の2つを表示
            applySubMenu.IsVisible = true;
            addSubMenu.IsVisible = true;

            TemplateMenu.Populate(applySubMenu, service, templates, t => CreateApplyMenuItem(t, vm));
            TemplateMenu.Populate(addSubMenu, service, templates, t => CreateAddMenuItem(t, vm));
        }
        else if (isGroup)
        {
            // Group: 「テンプレートから追加」のみ表示（ApplyTemplate がグループに追加する）
            applySubMenu.IsVisible = false;
            addSubMenu.IsVisible = true;

            TemplateMenu.Populate(addSubMenu, service, templates, t => CreateApplyMenuItem(t, vm));
        }
        else
        {
            applySubMenu.IsVisible = true;
            addSubMenu.IsVisible = false;

            TemplateMenu.Populate(applySubMenu, service, templates, t => CreateApplyMenuItem(t, vm));
        }

        applySubMenu.IsEnabled = applySubMenu.Items.Count > 0;
        addSubMenu.IsEnabled = addSubMenu.Items.Count > 0;
    }

    private static FAMenuFlyoutItem CreateApplyMenuItem(ObjectTemplateItem template, IObjectEditorCommands vm)
    {
        var mi = new FAMenuFlyoutItem { Text = template.Name.Value, Tag = template };
        mi.Click += (_, _) => vm.ApplyTemplate(template);
        return mi;
    }

    private static FAMenuFlyoutItem CreateAddMenuItem(ObjectTemplateItem template, IObjectEditorCommands vm)
    {
        var mi = new FAMenuFlyoutItem { Text = template.Name.Value, Tag = template };
        mi.Click += (_, _) => vm.AddTemplateAsListItem(template);
        return mi;
    }
}
