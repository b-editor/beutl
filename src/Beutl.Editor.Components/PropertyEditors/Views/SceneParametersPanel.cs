using System.Reactive.Subjects;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public sealed class SceneParametersPanel : StackPanel
{
    private readonly CompositeDisposable _watchers = [];
    private readonly CompositeDisposable _rows = [];
    private IServiceProvider? _services;
    private Func<Scene?>? _getScene;
    private SceneDrawable? _placement;
    private Func<bool>? _canEdit;
    private IObservable<object?>? _referenceChanges;
    private Scene? _watchedScene;
    private readonly Subject<System.Reactive.Unit> _changed = new();
    private string? _schema;
    private bool _queued;

    public SceneParametersPanel()
    {
        IsVisible = false;
        Spacing = 4;
        Margin = new Thickness(8, 4);
    }

    internal void Configure(IServiceProvider? services, Func<Scene?>? getScene, SceneDrawable? placement,
        Func<bool>? canEdit, IObservable<object?>? referenceChanges = null)
    {
        Disconnect();
        (_services, _getScene, _placement, _canEdit, _referenceChanges) = (services, getScene, placement, canEdit, referenceChanges);
        if (this.IsAttachedToVisualTree())
            Connect();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Connect();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Disconnect();
        base.OnDetachedFromVisualTree(e);
    }

    private void Connect()
    {
        if (_getScene is null)
            return;
        if (_placement is { } placement)
        {
            _watchers.Add(Observable.FromEventPattern(h => placement.Edited += h, h => placement.Edited -= h)
                .Subscribe(_ => QueueRefresh()));
        }
        if (_referenceChanges is { } changes)
            _watchers.Add(changes.Subscribe(_ => QueueRefresh()));

        Refresh();
    }

    private void Disconnect()
    {
        WatchScene(null);
        _watchers.Clear();
        _rows.Clear();
        Children.Clear();
        _schema = null;
        IsVisible = false;
    }

    private void WatchScene(Scene? scene)
    {
        if (_watchedScene is not null)
            _watchedScene.Edited -= SceneEdited;
        _watchedScene = scene;
        if (_watchedScene is not null)
            _watchedScene.Edited += SceneEdited;
    }

    private void SceneEdited(object? sender, EventArgs args) => QueueRefresh();

    private void QueueRefresh()
    {
        if (_queued)
            return;
        _queued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _queued = false;
            if (this.IsAttachedToVisualTree())
                Refresh();
        }, DispatcherPriority.Background);
    }

    private void Refresh()
    {
        Scene? scene = _getScene?.Invoke();
        if (!ReferenceEquals(scene, _watchedScene))
        {
            WatchScene(scene);
            _schema = null;
        }

        string schema = scene is null ? "" : string.Join("\n", scene.Parameters.Select(parameter =>
            $"{parameter.Id.Value:D}:{parameter.Name.Value}:{parameter.ValueKind.Value}:" + string.Join("|",
                parameter.Targets.Select(target => $"{target.ObjectId.Value:D}:{target.PropertyName.Value}"))));
        if (_schema == schema)
        {
            _changed.OnNext(default);
            return;
        }

        _schema = schema;
        _rows.Clear();
        Children.Clear();
        IsVisible = false;
        if (scene is null || _services is not { } services)
            return;

        if (_placement is not null)
        {
            var open = new Button
            {
                Content = new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new FluentIcon { Icon = Icon.ArrowForward },
                        new TextBlock { Text = Strings.SceneParams_OpenSource }
                    }
                },
                Name = "OpenParameterSource"
            };
            Avalonia.Automation.AutomationProperties.SetName(open, Strings.SceneParams_OpenSource);
            open.Click += async (_, _) => await OpenSourceAsync(services, scene);
            Children.Add(open);
            IsVisible = true;
        }

        if (scene.Parameters.Count == 0)
            return;
        Children.Add(new TextBlock { Text = Strings.SceneParams_Title });
        IsVisible = true;
        foreach (SceneParameter parameter in scene.Parameters)
        {
            if (!scene.TryGetParameterType(parameter, out Type? type) || type is null)
                continue;
            var row = new StackPanel { Spacing = 4, Margin = new Thickness(0, 4) };
            var valueRow = new DockPanel();
            Control? input = null;
            var binding = new ParameterBinding(this, services, scene, parameter);
            var adapter = (IPropertyAdapter)Activator.CreateInstance(typeof(ParameterAdapter<>).MakeGenericType(type), binding)!;
            if (services.GetService<IPropertyEditorFactory>()?.CreateEditor(adapter) is { } editor)
            {
                editor.Accept(binding);
                _rows.Add(editor);
                if (PropertyEditorContextToViewConverter.HideMenu.Build(editor) is { } control)
                {
                    control.Name = "SceneParameterEditor";
                    input = control;
                }
            }
            row.Children.Add(valueRow);
            if (_placement is { } placement)
            {
                var reset = new Button { Content = Strings.Reset, Name = "ResetSceneParameter" };
                _rows.Add(_changed.StartWith(default(System.Reactive.Unit)).Subscribe(_ =>
                    reset.IsEnabled = CanEdit(scene, parameter) && placement.FindParameterOverride(parameter.Id.Value) is not null));
                reset.Click += (_, _) =>
                {
                    if (CanEdit(scene, parameter) && placement.ResetParameterOverride(parameter.Id.Value))
                    {
                        Commit(services);
                        QueueRefresh();
                    }
                };
                DockPanel.SetDock(reset, Dock.Right);
                valueRow.Children.Add(reset);
            }
            else
            {
                var options = new FAMenuFlyout();
                var button = new Button
                {
                    Content = new FluentIcon { Icon = Icon.MoreVertical },
                    Name = "SceneParameterOptions",
                    ContextFlyout = options
                };
                ToolTip.SetTip(button, Strings.SceneParams_Title);
                Avalonia.Automation.AutomationProperties.SetName(button, Strings.SceneParams_Title);
                button.Click += (_, _) => options.ShowAt(button);
                _rows.Add(_changed.StartWith(default(System.Reactive.Unit)).Subscribe(_ => button.IsEnabled = CanEdit(scene, parameter)));
                DockPanel.SetDock(button, Dock.Right);
                valueRow.Children.Add(button);

                var rename = new FAMenuFlyoutItem { Text = Strings.RenameMenu };
                rename.Click += async (sender, args) =>
                {
                    if (!CanEdit(scene, parameter)) return;
                    var name = new TextBox { Text = parameter.Name.Value, PlaceholderText = Strings.Name };
                    var dialog = new FAContentDialog
                    {
                        Title = Strings.Rename,
                        Content = name,
                        PrimaryButtonText = Strings.Save,
                        CloseButtonText = Strings.Cancel
                    };
                    dialog.PrimaryButtonClick += (dialogSender, click) =>
                    {
                        if (!CanEdit(scene, parameter)) return;
                        if (name.Text?.Trim() is not { Length: > 0 } value)
                        {
                            click.Cancel = true;
                            return;
                        }
                        parameter.Name.Value = value;
                        Commit(services);
                        QueueRefresh();
                    };
                    await dialog.ShowForViewAsync(this);
                };
                options.Items.Add(rename);

                var remove = new FAMenuFlyoutItem { Text = Strings.Remove };
                remove.Click += (_, _) =>
                {
                    if (CanEdit(scene, parameter) && scene.Parameters.Remove(parameter))
                    {
                        Commit(services);
                        QueueRefresh();
                    }
                };
                options.Items.Add(remove);

                var disconnectMenu = new FAMenuFlyoutSubItem { Text = Strings.SceneParams_Disconnect };
                var targets = parameter.Targets.Select(target => (Target: target,
                    Label: TargetLabel(scene, target.ObjectId.Value, target.PropertyName.Value))).ToArray();
                var duplicateLabels = targets.GroupBy(item => item.Label).Where(group => group.Skip(1).Any())
                    .Select(group => group.Key).ToHashSet();
                foreach (var (target, targetLabel) in targets)
                {
                    string label = duplicateLabels.Contains(targetLabel)
                        ? $"{targetLabel} · {target.ObjectId.Value.ToString("N")[..8]}"
                        : targetLabel;
                    row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(12, 0, 0, 0) });
                    var disconnect = new FAMenuFlyoutItem { Text = label };
                    disconnect.Click += (_, _) =>
                    {
                        if (CanEdit(scene, parameter) && scene.UnbindParameter(parameter, target.ObjectId.Value, target.PropertyName.Value))
                        {
                            Commit(services);
                            QueueRefresh();
                        }
                    };
                    disconnectMenu.Items.Add(disconnect);
                }
                if (disconnectMenu.Items.Count > 0)
                    options.Items.Add(disconnectMenu);
            }
            valueRow.Children.Add(input ?? new TextBlock { Text = parameter.Name.Value });
            Children.Add(row);
        }
    }

    private static string TargetLabel(Scene scene, Guid objectId, string propertyName)
    {
        if (scene.ResolveParameterTarget(objectId, propertyName)?.GetOwnerObject() is EngineObject owner)
        {
            string name = owner.Name.Value;
            if (string.IsNullOrWhiteSpace(name))
                name = TypeDisplayHelpers.GetLocalizedName(owner.GetType());
            string? elementName = owner.FindHierarchicalParent<Element>()?.Name.Value;
            return string.IsNullOrWhiteSpace(elementName)
                ? $"{name} · {propertyName}" : $"{elementName} · {name} · {propertyName}";
        }
        return propertyName;
    }

    private bool CanEdit(Scene scene, SceneParameter parameter)
        => _canEdit?.Invoke() == true && ReferenceEquals(_getScene?.Invoke(), scene) && scene.Parameters.Contains(parameter);

    private static async Task OpenSourceAsync(IServiceProvider services, Scene scene)
    {
        if (services.GetService<IEditorContext>() is not { } editor
            || editor.GetService<AgentTab.IAgentWorkspaceHost>() is not { } navigator
            || scene.FindHierarchicalParent<Project>()?.Uri is not { IsFile: true } projectUri)
            return;
        await navigator.TryOpenMarkdownLinkAsync(editor, projectUri.LocalPath,
            new AgentTab.AgentMarkdownLink(AgentTab.AgentMarkdownLinkKind.Scene, SceneId: scene.Id.Value), CancellationToken.None);
    }

    private static void Commit(IServiceProvider services)
        => services.GetService<HistoryManager>()?.Commit(Strings.SceneParams_Title);

    private sealed class ParameterBinding(SceneParametersPanel panel, IServiceProvider services, Scene scene, SceneParameter parameter)
        : IPropertyEditorContextVisitor, IServiceProvider
    {
        public SceneParameter Parameter => parameter;
        public bool IsReadOnly => !panel.CanEdit(scene, parameter);
        public IObservable<System.Reactive.Unit> Changes => panel._changed.StartWith(default(System.Reactive.Unit));
        public string Read(bool source = false)
            => source ? parameter.GetDefaultJson() : panel._placement?.GetEffectiveParameterJson(parameter) ?? parameter.GetDefaultJson();
        public void Set(Type type, object? value)
        {
            if (IsReadOnly)
                return;
            if (!SceneParameterValue.TryEncode(type, value, out string json)
                || !(panel._placement is { } placement
                    ? placement.TrySetParameterOverride(parameter, json)
                    : scene.TrySetParameterDefault(parameter, json)))
            {
                services.GetService<INotificationService>()?.ShowWarning(Strings.SceneParams_Title, Strings.SceneParams_Invalid);
            }
            panel.QueueRefresh();
        }
        public object? GetService(Type serviceType) => serviceType == typeof(IPropertyEditorControlHost) ? null : services.GetService(serviceType);
        public void Visit(IPropertyEditorContext context) { }
    }

    private sealed class ParameterAdapter<T>(ParameterBinding binding) : IPropertyAdapter<T>
    {
        public Type ImplementedType => typeof(SceneParameter);
        public Type PropertyType => typeof(T);
        public string DisplayName => binding.Parameter.Name.Value;
        public string? Description => null;
        public bool IsReadOnly => false;

        public object? GetDefaultValue() => Decode(binding.Read(source: true));
        public T? GetValue() => Decode(binding.Read());
        public IObservable<T?> GetObservable() => binding.Changes.Select(_ => binding.Read()).DistinctUntilChanged().Select(Decode);
        public void SetValue(T? value) => binding.Set(typeof(T), value);

        private static T? Decode(string json)
            => SceneParameterValue.TryDecode(typeof(T), json, out object? value) && value is T typed ? typed : default;
    }
}
