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
    private Control? _sceneExposureMenu;

    private void RefreshSceneExposureItems(FAMenuFlyout menu)
    {
        if (_sceneExposureMenu is not null)
        {
            menu.Items.Remove(_sceneExposureMenu);
            _sceneExposureMenu = null;
        }

        if (DataContext is not PropertyEditorViewModel { CanEditProperty.Value: true } model
            || MarkedElement(model) is not { } element
            || element.FindHierarchicalParent<Scene>() is not { } scene
            || model.GetService<HistoryManager>() is not { } history
            || model.PropertyAdapter.GetEngineProperty() is not { } property)
        {
            return;
        }

        if (property.GetOwnerObject() is not EngineObject owner
            || !ReferenceEquals(owner.FindHierarchicalParent<Element>(), element))
            return;

        SceneExposedProperty? existing = scene.ExposedProperties.FirstOrDefault(exposure =>
            exposure.ElementId.Value == element.Id.Value && exposure.ObjectId.Value == owner.Id.Value
            && exposure.PropertyName.Value == property.Name);
        var target = existing ?? new SceneExposedProperty
        {
            ElementId = { Value = element.Id.Value },
            ObjectId = { Value = owner.Id.Value },
            PropertyName = { Value = property.Name }
        };
        if (existing is null && !ScenePropertyOverrideCodec.IsSupported(property))
            return;

        var edit = new FAMenuFlyoutItem { Text = existing is null ? Strings.SceneProps_Expose : Strings.Edit };
        edit.Click += async (_, _) =>
        {
            var field = new TextBox { Text = existing?.DisplayName.Value ?? model.PropertyAdapter.DisplayName, PlaceholderText = Strings.Name };
            var dialog = new FAContentDialog
            {
                Title = Strings.SceneProps_Expose,
                Content = field,
                PrimaryButtonText = Strings.Save,
                CloseButtonText = Strings.Cancel
            };

            if (await dialog.ShowForViewAsync(this) != FAContentDialogResult.Primary
                || !ReferenceEquals(DataContext, model) || model.IsDisposed || !model.CanEditProperty.Value
                || !ReferenceEquals(owner.FindHierarchicalParent<Element>(), element)
                || !ReferenceEquals(element.FindHierarchicalParent<Scene>(), scene)
                || !owner.Properties.Any(candidate => ReferenceEquals(candidate, property))
                || field.Text?.Trim() is not { Length: > 0 } name)
            {
                return;
            }

            if (existing is not null && !scene.ExposedProperties.Contains(existing))
                return;
            if (existing is null && scene.ExposedProperties.Any(candidate =>
                    candidate.ElementId.Value == target.ElementId.Value && candidate.ObjectId.Value == target.ObjectId.Value
                    && candidate.PropertyName.Value == target.PropertyName.Value))
                return;

            target.DisplayName.Value = name;
            if (existing is null)
                scene.ExposedProperties.Add(target);
            history.Commit(Strings.SceneProps_Exposure);
        };
        if (existing is null)
        {
            _sceneExposureMenu = edit;
            menu.Items.Insert(0, edit);
        }
        else
        {
            var submenu = new FAMenuFlyoutSubItem { Text = Strings.SceneProps_Exposure };
            submenu.Items.Add(edit);
            var remove = new FAMenuFlyoutItem { Text = Strings.Remove };
            remove.Click += (_, _) =>
            {
                if (ReferenceEquals(DataContext, model) && !model.IsDisposed && model.CanEditProperty.Value
                    && scene.ExposedProperties.Remove(existing))
                    history.Commit(Strings.SceneProps_Exposure);
            };
            submenu.Items.Add(remove);
            _sceneExposureMenu = submenu;
            menu.Items.Insert(0, submenu);
        }
    }
}
