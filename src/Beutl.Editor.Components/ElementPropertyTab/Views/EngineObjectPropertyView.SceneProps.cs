using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.ElementPropertyTab.Views;

public sealed partial class EngineObjectPropertyView
{
    private SceneDrawable? _observedPlacement;
    private Scene? _observedTemplate;
    private IDisposable? _sceneEditability;
    private int _sceneRefreshQueued;

    private void BindSceneParameters()
    {
        UnbindSceneParameters();
        if (this.IsAttachedToVisualTree()
            && DataContext is EngineObjectPropertyViewModel { Model: SceneDrawable placement } model)
        {
            _observedPlacement = placement;
            placement.Edited += OnSceneParameterEdited;
            _sceneEditability = model.CanEdit.Subscribe(_ => QueueSceneParameterRefresh());
        }
        RefreshSceneParameters();
    }

    private void UnbindSceneParameters()
    {
        _sceneEditability?.Dispose();
        _sceneEditability = null;
        if (_observedPlacement is { } placement)
            placement.Edited -= OnSceneParameterEdited;
        _observedPlacement = null;
        ObserveSceneTemplate(null);
    }

    private void ObserveSceneTemplate(Scene? template)
    {
        if (ReferenceEquals(_observedTemplate, template))
            return;
        if (_observedTemplate is { } old)
            old.Edited -= OnSceneParameterEdited;
        _observedTemplate = template;
        if (template is not null)
            template.Edited += OnSceneParameterEdited;
    }

    private void OnSceneParameterEdited(object? sender, EventArgs e) => QueueSceneParameterRefresh();

    private void QueueSceneParameterRefresh()
    {
        if (Interlocked.Exchange(ref _sceneRefreshQueued, 1) != 0)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _sceneRefreshQueued, 0);
            if (this.IsAttachedToVisualTree())
                RefreshSceneParameters();
        });
    }

    private void RefreshSceneParameters()
    {
        sceneParameterRows.Children.Clear();
        sceneParameterPanel.IsVisible = false;
        var placement = _observedPlacement;
        Scene? template = placement?.ResolveSourceScene();
        ObserveSceneTemplate(template);
        if (placement is null || template is null
            || DataContext is not EngineObjectPropertyViewModel model
            || placement.FindHierarchicalParent<Element>() is not { } element
            || element.FindHierarchicalParent<Scene>() is null
            || model.GetService<HistoryManager>() is not { } history)
        {
            return;
        }

        foreach (SceneExposedProperty exposure in template.ExposedProperties)
        {
            if (template.ResolveExposedProperty(exposure) is not { } property)
                continue;

            Guid id = exposure.Id.Value;
            string label = string.IsNullOrWhiteSpace(exposure.DisplayName.Value) ? property.Name : exposure.DisplayName.Value;
            ScenePropertyOverride? FindOverride() => placement.PropertyOverrides.FirstOrDefault(value => value.ExposureId.Value == id);

            ScenePropertyOverride? existing = FindOverride();
            string value = existing?.JsonValue.Value ?? ScenePropertyOverrideCodec.Serialize(property);
            string shownValue = value.StartsWith('"') ? DecodeEditorText(value) ?? value : value;
            var caption = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis };
            var valueLabel = new TextBlock { Text = shownValue, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(caption, label);
            ToolTip.SetTip(valueLabel, shownValue);
            var status = new TextBlock
            {
                Text = existing is null ? Strings.SceneProps_Inherited : Strings.SceneProps_Overridden,
                Opacity = 0.72,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var info = new StackPanel { Spacing = 2, Children = { caption, valueLabel, status } };

            var edit = new Button { Content = Strings.Edit, IsEnabled = model.CanEdit.Value, VerticalAlignment = VerticalAlignment.Center };
            var reset = new Button { Content = Strings.Reset, IsEnabled = model.CanEdit.Value && existing is not null, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(edit, $"{Strings.Edit}: {label}");
            AutomationProperties.SetName(reset, $"{Strings.Reset}: {label}");

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
            Grid.SetColumn(edit, 1);
            Grid.SetColumn(reset, 2);
            row.Children.Add(info);
            row.Children.Add(edit);
            row.Children.Add(reset);
            sceneParameterRows.Children.Add(row);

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
                var invalid = new TextBlock { Text = Strings.SceneProps_InvalidValue, IsVisible = false, TextWrapping = TextWrapping.Wrap };
                var content = new StackPanel { Spacing = 8, Children = { input, invalid } };
                var dialog = new FAContentDialog
                {
                    Title = label,
                    Content = content,
                    PrimaryButtonText = Strings.Apply,
                    DefaultButton = FAContentDialogButton.Primary,
                    CloseButtonText = Strings.Cancel
                };
                dialog.Opened += (_, _) => input.Focus();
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
                    QueueSceneParameterRefresh();
                };
                await dialog.ShowForViewAsync(this);
            };
            reset.Click += (_, _) =>
            {
                if (StillEditable() && FindOverride() is { } current && placement.PropertyOverrides.Remove(current))
                {
                    history.Commit(Strings.SceneProps_Overrides);
                    QueueSceneParameterRefresh();
                }
            };

            bool StillEditable() => ReferenceEquals(DataContext, model) && model.CanEdit.Value
                && ReferenceEquals(placement.FindHierarchicalParent<Element>(), element)
                && element.FindHierarchicalParent<Scene>() is not null
                && ReferenceEquals(placement.ResolveSourceScene(), template) && template.ExposedProperties.Contains(exposure)
                && ReferenceEquals(template.ResolveExposedProperty(exposure), property);
        }

        sceneParameterPanel.IsVisible = sceneParameterRows.Children.Count > 0;
    }

    private static string? DecodeEditorText(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<string>(json);
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
