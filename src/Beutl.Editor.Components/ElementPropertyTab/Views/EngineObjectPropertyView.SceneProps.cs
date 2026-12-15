using System.Text.Json;
using Avalonia.Controls;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.ElementPropertyTab.Views;

public sealed partial class EngineObjectPropertyView
{
    private void RefreshSceneOverrideItems()
    {
        sceneOverridesMenu.Items.Clear();
        sceneOverridesMenu.IsVisible = false;
        if (DataContext is not EngineObjectPropertyViewModel { Model: SceneDrawable placement } model
            || placement.FindHierarchicalParent<Element>() is not { } element
            || element.FindHierarchicalParent<Scene>() is null
            || placement.ResolveSourceScene() is not { } template
            || model.GetService<HistoryManager>() is not { } history)
        {
            return;
        }

        foreach (SceneExposedProperty exposure in template.ExposedProperties)
        {
            if (template.ResolveExposedProperty(exposure) is not { } property)
                continue;

            Guid id = exposure.Id.Value;
            var entry = new FAMenuFlyoutSubItem
            {
                Text = string.IsNullOrWhiteSpace(exposure.DisplayName.Value) ? property.Name : exposure.DisplayName.Value
            };
            ScenePropertyOverride? FindOverride() => placement.PropertyOverrides.FirstOrDefault(value => value.ExposureId.Value == id);

            var edit = new FAMenuFlyoutItem { Text = Strings.Edit, IsEnabled = model.CanEdit.Value };
            edit.Click += async (_, _) =>
            {
                if (!StillEditable())
                    return;

                string initial = FindOverride()?.JsonValue.Value ?? ScenePropertyOverrideCodec.Serialize(property);
                bool isImage = property.ValueType == typeof(ImageSource);
                bool usePlainText = isImage || property.ValueType == typeof(string) || initial.StartsWith('"');
                var input = new TextBox
                {
                    Text = usePlainText ? DecodeEditorText(initial) : initial,
                    PlaceholderText = usePlainText ? null : "JSON"
                };
                var invalid = new TextBlock { Text = Strings.SceneProps_InvalidValue, IsVisible = false, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
                var content = new StackPanel { Spacing = 8, Children = { input, invalid } };
                var dialog = new FAContentDialog
                {
                    Title = entry.Text,
                    Content = content,
                    PrimaryButtonText = Strings.Apply,
                    CloseButtonText = Strings.Cancel
                };
                dialog.PrimaryButtonClick += (_, args) =>
                {
                    if (!StillEditable())
                        return;

                    string json = usePlainText
                        ? JsonSerializer.Serialize(isImage && string.IsNullOrWhiteSpace(input.Text) ? null : input.Text ?? "")
                        : input.Text ?? "";
                    if (!placement.TrySetPropertyOverride(id, json))
                    {
                        args.Cancel = true;
                        invalid.IsVisible = true;
                        return;
                    }

                    history.Commit(Strings.SceneProps_Overrides);
                };
                await dialog.ShowForViewAsync(this);
            };
            entry.Items.Add(edit);

            var reset = new FAMenuFlyoutItem { Text = Strings.Reset, IsEnabled = model.CanEdit.Value && FindOverride() is not null };
            reset.Click += (_, _) =>
            {
                if (StillEditable() && FindOverride() is { } current && placement.PropertyOverrides.Remove(current))
                    history.Commit(Strings.SceneProps_Overrides);
            };
            entry.Items.Add(reset);
            sceneOverridesMenu.Items.Add(entry);

            bool StillEditable() => ReferenceEquals(DataContext, model) && model.CanEdit.Value
                && ReferenceEquals(placement.FindHierarchicalParent<Element>(), element)
                && element.FindHierarchicalParent<Scene>() is not null
                && ReferenceEquals(placement.ResolveSourceScene(), template) && template.ExposedProperties.Contains(exposure)
                && ReferenceEquals(template.ResolveExposedProperty(exposure), property);
        }

        sceneOverridesMenu.IsVisible = sceneOverridesMenu.Items.Count > 0;
    }

    private static string? DecodeEditorText(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<string>(json);
        }
        catch (JsonException)
        {
            // Preserve malformed stored text so users can repair or reset a placement.
            return json;
        }
    }
}
