using System.Reactive.Subjects;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.ProjectSystem;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public sealed partial class SceneParametersPanel : UserControl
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
        InitializeComponent();
        ExpandTransitionHelper.Attach(expandToggle, content, ExpandTransitionHelper.ListItemDuration);
        IsVisible = false;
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
        rowsPanel.Children.Clear();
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
        {
            // The native editor connects additional observers to an actual engine property.
            // Rebind when its lazy backing is materialized or removed, not for ordinary value edits.
            IProperty? backing = _placement?.FindParameterInputProperty(parameter);
            int backingIdentity = backing is null ? 0 : RuntimeHelpers.GetHashCode(backing);
            return $"{parameter.Id.Value:D}:{parameter.Name.Value}:{parameter.ValueKind.Value}:{backingIdentity}:" + string.Join("|",
                parameter.Targets.Select(target => $"{target.ObjectId.Value:D}:{target.PropertyName.Value}"));
        }));
        if (_schema == schema)
        {
            _changed.OnNext(default);
            return;
        }

        _schema = schema;
        _rows.Clear();
        rowsPanel.Children.Clear();
        IsVisible = false;
        if (scene is null || _services is not { } services)
            return;

        if (scene.Parameters.Count == 0)
            return;
        IsVisible = true;
        foreach (SceneParameter parameter in scene.Parameters)
        {
            if (!scene.TryGetParameterType(parameter, out Type? type) || type is null)
                continue;
            var row = new StackPanel();
            Control? input = null;
            var binding = new ParameterBinding(this, services, scene, parameter);
            Type adapterType = _placement is null ? typeof(ParameterAdapter<>)
                : type == typeof(string) ? typeof(PlacementExpressionAdapter<>)
                : typeof(PlacementAnimationAdapter<>);
            var adapter = (IPropertyAdapter)Activator.CreateInstance(adapterType.MakeGenericType(type), binding)!;
            if (services.GetService<IPropertyEditorFactory>()?.CreateEditor(adapter) is { } editor)
            {
                editor.Accept(binding);
                _rows.Add(editor);
                if (PropertyEditorContextToViewConverter.Instance.Build(editor) is { } control)
                {
                    // A data template normally supplies this. This panel materializes its editor
                    // directly, so provide the native menu and any child controls their editor context.
                    control.DataContext = editor;
                    input = control;
                }
            }
            row.Children.Add(input ?? new TextBlock { Text = parameter.Name.Value });
            rowsPanel.Children.Add(row);
        }
    }

    private static (SceneParameterTarget Target, string Label)[] SourceTargets(Scene scene, SceneParameter parameter)
    {
        var targets = parameter.Targets.Select(target => (Target: target,
            Label: TargetLabel(scene, target.ObjectId.Value, target.PropertyName.Value))).ToArray();
        var duplicateLabels = targets.GroupBy(item => item.Label).Where(group => group.Skip(1).Any())
            .Select(group => group.Key).ToHashSet();
        return targets.Select(item => duplicateLabels.Contains(item.Label)
            ? (item.Target, item.Label + " · " + item.Target.ObjectId.Value.ToString("N")[..8])
            : item).ToArray();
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

    private static void Commit(IServiceProvider services)
        => services.GetService<HistoryManager>()?.Commit(Strings.SceneParams_Title);

    internal sealed class ParameterBinding(SceneParametersPanel panel, IServiceProvider services, Scene scene, SceneParameter parameter)
        : IPropertyEditorContextVisitor, IServiceProvider
    {
        public SceneParameter Parameter => parameter;
        public bool IsReadOnly => !panel.CanEdit(scene, parameter);
        public bool IsSource => panel._placement is null;
        public IExpressionProperty? FindBacking() => panel._placement?.FindParameterInputProperty(parameter);
        public IExpressionProperty? GetBacking()
            => IsReadOnly ? null : panel._placement?.GetParameterInputProperty(parameter);

        public bool TryResetToDefault()
        {
            if (panel._placement is not { } placement) return false;
            if (!IsReadOnly && placement.ResetParameterOverride(parameter.Id.Value))
            {
                Commit(services);
                panel.QueueRefresh();
            }
            return true;
        }

        public FAMenuFlyoutSubItem? CreateSourceNavigation()
        {
            if (services.GetService<ISceneLocator>() is not { } locator) return null;

            var submenu = new FAMenuFlyoutSubItem { Text = Strings.SceneParams_GoToConnection };
            foreach (var (target, label) in SourceTargets(scene, parameter))
            {
                if (LocateTarget(target) is null) continue;

                var item = new FAMenuFlyoutItem { Text = label };
                item.Click += (_, _) =>
                {
                    if (LocateTarget(target) is { } location)
                        locator.Locate(location, SceneLocateOptions.RevealProperties);
                };
                submenu.Items.Add(item);
            }

            return submenu.Items.Count > 0 ? submenu : null;
        }

        private SceneLocation? LocateTarget(SceneParameterTarget target)
        {
            if (!ReferenceEquals(panel._getScene?.Invoke(), scene) || !scene.Parameters.Contains(parameter)
                || !parameter.Targets.Contains(target)
                || scene.ResolveParameterTarget(target.ObjectId.Value, target.PropertyName.Value) is not { } property
                || property.GetOwnerObject() is not EngineObject owner
                || owner.FindHierarchicalParent<Element>() is not { } element)
                return null;

            return new SceneLocation
            {
                Scene = scene,
                Element = element,
                PropertyOwner = owner,
                PropertyName = property.Name,
            };
        }

        public IEnumerable<object> CreateSourceActions(Control anchor)
        {
            var rename = new FAMenuFlyoutItem { Text = Strings.RenameMenu };
            rename.Click += async (_, _) =>
            {
                if (IsReadOnly) return;
                var name = new TextBox { Text = parameter.Name.Value, PlaceholderText = Strings.Name };
                var dialog = new FAContentDialog
                {
                    Title = Strings.Rename,
                    Content = name,
                    PrimaryButtonText = Strings.Save,
                    CloseButtonText = Strings.Cancel
                };
                dialog.PrimaryButtonClick += (_, click) =>
                {
                    if (IsReadOnly || name.Text?.Trim() is not { Length: > 0 } value)
                    {
                        click.Cancel = true;
                        return;
                    }
                    parameter.Name.Value = value;
                    Commit(services);
                    panel.QueueRefresh();
                };
                await dialog.ShowForViewAsync(anchor);
            };
            yield return rename;

            var targets = SourceTargets(scene, parameter);
            if (targets.Length == 1)
            {
                yield return CreateDisconnectItem(targets[0].Target, Strings.SceneParams_Disconnect);
            }
            else if (targets.Length > 1)
            {
                var disconnectMenu = new FAMenuFlyoutSubItem { Text = Strings.SceneParams_Disconnect };
                foreach (var (target, label) in targets)
                    disconnectMenu.Items.Add(CreateDisconnectItem(target, label));
                yield return disconnectMenu;
            }

            var remove = new FAMenuFlyoutItem { Text = Strings.Remove };
            remove.Click += (_, _) =>
            {
                if (!IsReadOnly && scene.Parameters.Remove(parameter))
                {
                    Commit(services);
                    panel.QueueRefresh();
                }
            };
            yield return remove;
        }

        private FAMenuFlyoutItem CreateDisconnectItem(SceneParameterTarget target, string text)
        {
            var disconnect = new FAMenuFlyoutItem { Text = text };
            disconnect.Click += (_, _) =>
            {
                if (!IsReadOnly && scene.UnbindParameter(parameter, target.ObjectId.Value, target.PropertyName.Value))
                {
                    Commit(services);
                    panel.QueueRefresh();
                }
            };
            return disconnect;
        }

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
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(ParameterBinding)) return this;
            if (serviceType == typeof(IPropertyEditorControlHost)) return null;
            return services.GetService(serviceType);
        }
        public void Visit(IPropertyEditorContext context) { }
    }

    private class ParameterAdapter<T>(ParameterBinding binding) : IPropertyAdapter<T>
    {
        protected ParameterBinding Binding { get; } = binding;

        public Type ImplementedType => typeof(SceneParameter);
        public Type PropertyType => typeof(T);
        public string DisplayName => Binding.Parameter.Name.Value;
        public string? Description => null;
        public bool IsReadOnly => false;
        public virtual IProperty? GetEngineProperty() => null;

        public object? GetDefaultValue() => Decode(Binding.Read(source: true));
        public T? GetValue() => Decode(Binding.Read());
        public IObservable<T?> GetObservable() => Binding.Changes.Select(_ => Binding.Read()).DistinctUntilChanged().Select(Decode);
        public void SetValue(T? value) => Binding.Set(typeof(T), value);

        private static T? Decode(string json)
            => SceneParameterValue.TryDecode(typeof(T), json, out object? value) && value is T typed ? typed : default;
    }

    // Merely opening the inspector must not create a placement override. The normal editor
    // asks for an animation/expression only on a write, which materializes the owned property.
    private class PlacementExpressionAdapter<T>(ParameterBinding binding)
        : ParameterAdapter<T>(binding), IExpressionPropertyAdapter<T>, IPropertyEditorResetHandler
    {
        public override IProperty? GetEngineProperty() => Binding.FindBacking();

        public bool TryResetToDefault() => Binding.TryResetToDefault();

        public IExpression<T>? Expression
        {
            get => Binding.FindBacking() is IExpressionProperty<T> { HasExpression: true } property ? property.Expression : null;
            set
            {
                if (Binding.IsReadOnly) return;
                if ((value is null ? Binding.FindBacking() : Binding.GetBacking()) is IExpressionProperty<T> property)
                    property.Expression = value;
            }
        }

        public bool HasExpression => Expression is not null;

        public IObservable<IExpression<T>?> ObserveExpression => Binding.Changes.Select(_ => Expression).DistinctUntilChanged();
    }

    private sealed class PlacementAnimationAdapter<T>(ParameterBinding binding)
        : PlacementExpressionAdapter<T>(binding), IAnimatablePropertyAdapter<T>
    {
        public KeyFrameAnimation<T>? Animation
        {
            get => (Binding.FindBacking() as IExpressionProperty<T>)?.GetKeyFrameAnimation();
            set
            {
                if (Binding.IsReadOnly) return;
                var property = (value is null ? Binding.FindBacking() : Binding.GetBacking()) as IExpressionProperty<T>;
                property?.SetKeyFrameAnimation(value);
            }
        }

        public IObservable<KeyFrameAnimation<T>?> ObserveAnimation => Binding.Changes.Select(_ => Animation).DistinctUntilChanged();
    }
}
