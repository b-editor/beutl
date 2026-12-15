using Avalonia.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public sealed partial class PropertyEditorMenu
{
    private FAMenuFlyoutSubItem? _parameterMenu;
    private FAMenuFlyoutSubItem? _parameterNavigationMenu;

    private void RefreshParameterMenu(FAMenuFlyout menu)
    {
        if (_parameterMenu is not null)
        {
            menu.Items.Remove(_parameterMenu);
            _parameterMenu = null;
        }

        if (_parameterNavigationMenu is not null)
        {
            menu.Items.Remove(_parameterNavigationMenu);
            _parameterNavigationMenu = null;
        }

        if (DataContext is PropertyEditorViewModel editor
            && editor.GetService<SceneParametersPanel.ParameterBinding>() is { IsSource: true } parameterBinding)
        {
            _parameterNavigationMenu = parameterBinding.CreateSourceNavigation();
            if (_parameterNavigationMenu is not null)
                menu.Items.Add(_parameterNavigationMenu);

            if (editor.CanEditProperty.Value && !parameterBinding.IsReadOnly)
            {
                _parameterMenu = parameterBinding.CreateSourceActions(this);
                menu.Items.Add(_parameterMenu);
            }
            return;
        }

        if (DataContext is not PropertyEditorViewModel { CanEditProperty.Value: true } model
            || MarkedElement(model) is not { } element || element.FindHierarchicalParent<Scene>() is not { } scene
            || model.GetService<HistoryManager>() is not { } history
            || model.PropertyAdapter.GetEngineProperty() is not { } property
            || property.GetOwnerObject() is not EngineObject owner
            || !ReferenceEquals(scene.ResolveParameterTarget(owner.Id.Value, property.Name), property))
            return;

        Guid id = owner.Id.Value;
        string key = property.Name;
        var current = scene.Parameters.FirstOrDefault(p => p.Targets.Any(t => t.ObjectId.Value == id && t.PropertyName.Value == key));
        var submenu = new FAMenuFlyoutSubItem { Text = Strings.SceneParams_Title };
        _parameterMenu = submenu;
        menu.Items.Add(submenu);

        bool Available() => ReferenceEquals(DataContext, model) && !model.IsDisposed && model.CanEditProperty.Value
            && ReferenceEquals(scene.ResolveParameterTarget(id, key), property);

        if (current is not null)
        {
            var edit = new FAMenuFlyoutItem { Text = current.Name.Value + " · " + Strings.Edit };
            edit.Click += (_, _) =>
            {
                if (Available() && model.GetService<IEditorContext>() is { } editor)
                    SceneSettingsTabHelper.Show(editor);
            };
            submenu.Items.Add(edit);

            var disconnect = new FAMenuFlyoutItem { Text = Strings.SceneParams_Disconnect };
            disconnect.Click += (_, _) =>
            {
                if (Available() && scene.UnbindParameter(current, id, key))
                    history.Commit(Strings.SceneParams_Title);
            };
            submenu.Items.Add(disconnect);
            return;
        }

        var create = new FAMenuFlyoutItem { Text = Strings.SceneParams_Create };
        create.Click += async (sender, eventArgs) =>
        {
            if (!Available()) return;
            var name = new TextBox { Text = model.PropertyAdapter.DisplayName, PlaceholderText = Strings.Name };
            var dialog = new FAContentDialog
            {
                Title = Strings.SceneParams_Create,
                Content = name,
                PrimaryButtonText = Strings.Save,
                CloseButtonText = Strings.Cancel
            };
            dialog.PrimaryButtonClick += (dialogSender, args) =>
            {
                if (!Available()) return;
                if (!scene.TryCreateParameter(id, key, name.Text?.Trim() ?? "", out _))
                {
                    args.Cancel = true;
                    return;
                }
                history.Commit(Strings.SceneParams_Title);
            };
            await dialog.ShowForViewAsync(this);
        };
        submenu.Items.Add(create);

        var bind = new FAMenuFlyoutSubItem { Text = Strings.SceneParams_Connect };
        foreach (SceneParameter parameter in scene.Parameters)
        {
            if (!scene.TryGetParameterType(parameter, out Type? type) || type != property.ValueType)
                continue;
            var target = new FAMenuFlyoutItem { Text = parameter.Name.Value };
            target.Click += (_, _) =>
            {
                if (Available() && scene.TryBindParameter(parameter, id, key))
                    history.Commit(Strings.SceneParams_Title);
            };
            bind.Items.Add(target);
        }
        if (bind.Items.Count > 0)
            submenu.Items.Add(bind);
    }
}
