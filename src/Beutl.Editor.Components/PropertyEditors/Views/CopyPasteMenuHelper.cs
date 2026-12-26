using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Beutl.Controls;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Services;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public static class CopyPasteMenuHelper
{
    public static void AddMenus(FAMenuFlyout menuFlyout, Control control)
    {
        bool initialized = false;
        menuFlyout.Opening += async (_, _) =>
        {
            if (!initialized)
            {
                initialized = true;
                var dataContext = control
                    .GetObservable(StyledElement.DataContextProperty)
                    .Select(obj => obj as IObjectEditorCommands);
                var copyMenu = new FAMenuFlyoutItem { Text = Strings.Copy };
                copyMenu.Bind(
                    InputElement.IsEnabledProperty,
                    dataContext.Select(d => d?.CanCopy ?? Observable.ReturnThenNever(false)).Switch()
                );
                copyMenu.Click += async (_, _) =>
                {
                    if (control.DataContext is not IObjectEditorCommands { IsDisposed: false } vm)
                        return;
                    try
                    {
                        await vm.CopyAsync();
                    }
                    catch (Exception ex)
                    {
                        ControlNotifications.FromDataContextOrDefault(control).ShowError(Strings.Error, ex.Message);
                    }
                };
                var pasteMenu = new FAMenuFlyoutItem { Text = Strings.Paste };
                pasteMenu.Bind(
                    InputElement.IsEnabledProperty,
                    dataContext.Select(d => d?.CanPaste ?? Observable.ReturnThenNever(false)).Switch()
                );
                pasteMenu.Click += async (_, _) =>
                {
                    if (control.DataContext is not IObjectEditorCommands { IsDisposed: false } vm)
                        return;
                    try
                    {
                        if (!await vm.PasteAsync())
                        {
                            ControlNotifications
                                .FromDataContextOrDefault(control)
                                .ShowInformation(Strings.Paste, MessageStrings.CannotPasteFromClipboard);
                        }
                    }
                    catch (Exception ex)
                    {
                        ControlNotifications.FromDataContextOrDefault(control).ShowError(Strings.Error, ex.Message);
                    }
                };

                if (menuFlyout.Items.Count > 0 && menuFlyout.Items[^1] is not FAMenuFlyoutSeparator)
                {
                    var separator = new FAMenuFlyoutSeparator();
                    separator.Bind(
                        Visual.IsVisibleProperty,
                        dataContext
                            .Select(d =>
                                d != null
                                    ? d.CanCopy.CombineLatest(d.CanPaste, (canCopy, canPaste) => canCopy || canPaste)
                                    : Observable.ReturnThenNever(false)
                            )
                            .Switch()
                    );
                    menuFlyout.Items.Add(separator);
                }

                menuFlyout.Items.Add(copyMenu);
                menuFlyout.Items.Add(pasteMenu);
            }

            if (control.DataContext is IObjectEditorCommands { IsDisposed: false } vm)
            {
                await vm.RefreshCanPasteAsync();
            }
        };
    }
}
