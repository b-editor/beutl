using System.Collections.Specialized;
using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The row of a Puppet pin: its number, drag handle, delete button and selection follow the editor shown, whether it is
// the pin's own Position editor or the one of the property its link ends at.
internal sealed class PuppetPinItemEditor : ContentControl, IListItemEditor
{
    private readonly CompositeDisposable _subscriptions = [];
    private readonly CompositeDisposable _rowSubscriptions = [];
    private readonly CompositeDisposable _presentedSubscriptions = [];

    public static readonly DirectProperty<PuppetPinItemEditor, Control?> ReorderHandleProperty =
        AvaloniaProperty.RegisterDirect<PuppetPinItemEditor, Control?>(nameof(ReorderHandle), editor => editor.ReorderHandle);

    public Control? ReorderHandle
    {
        get;
        private set => SetAndRaise(ReorderHandleProperty, ref field, value);
    }

    public event EventHandler? DeleteRequested;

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

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree()) Connect();
    }

    private void Connect()
    {
        Disconnect();
        if (DataContext is PuppetPinItemViewModel model)
            model.Position.Subscribe(position => SetPositionEditor(model, position)).DisposeWith(_subscriptions);
    }

    private void Disconnect()
    {
        _subscriptions.Clear();
        _rowSubscriptions.Clear();
        _presentedSubscriptions.Clear();
        ReorderHandle = null;
        Content = null;
    }

    private void SetPositionEditor(PuppetPinItemViewModel model, PropertyEditorViewModel? position)
    {
        _rowSubscriptions.Clear();
        _presentedSubscriptions.Clear();
        ReorderHandle = null;
        Content = null;
        if (position?.PropertyAdapter.GetEngineProperty()?.GetOwnerObject() is not PuppetPin pin
            || !PropertyEditorHost.TryCreateControl(position, PropertyEditorSurface.ListItem, out Control? control)
            || control is not PropertyEditor editor)
            return;

        editor.DataContext = position;
        editor.MenuContent = new PropertyEditorMenu { DataContext = position, EditComponentsInFlyout = true };

        var row = new PropertyLinkRow(
            editor,
            position,
            position.GetService<IPropertyLinkSelection>(),
            PropertyEditorSurface.ListItem);
        EventHandler presentedChanged = (_, _) => AttachPresented(row.PresentedControl);
        row.PresentedControlChanged += presentedChanged;
        Disposable.Create(() => row.PresentedControlChanged -= presentedChanged).DisposeWith(_rowSubscriptions);
        Content = row;
        AttachPresented(row.PresentedControl);

        void AttachPresented(Control presented)
        {
            _presentedSubscriptions.Clear();
            ReorderHandle = null;
            if (presented is not PropertyEditor shown)
            {
                if (presented is IListItemEditor host)
                {
                    ReorderHandle = host.ReorderHandle;
                    host.DeleteRequested += DeletePin;
                    Disposable.Create(() => host.DeleteRequested -= DeletePin).DisposeWith(_presentedSubscriptions);
                }
                return;
            }

            var item = model.PropertyAdapter as IListItemAccessor;
            Puppet? effect = pin.FindHierarchicalParent<Puppet>();
            IPreviewPuppetPinEditor? preview = model.EditsSeveralElements ? null : model.GetService<IPreviewPuppetPinEditor>();
            shown.Classes.Set("numbered-list-item", true);
            UpdateNumber();
            shown.GetObservable(PropertyEditor.ReorderHandleProperty)
                .Subscribe(handle => ReorderHandle = handle).DisposeWith(_presentedSubscriptions);
            shown.DeleteRequested += DeletePin;
            Disposable.Create(() => shown.DeleteRequested -= DeletePin).DisposeWith(_presentedSubscriptions);

            if (item?.List is INotifyCollectionChanged list)
            {
                NotifyCollectionChangedEventHandler changed = (_, _) => UpdateNumber();
                list.CollectionChanged += changed;
                Disposable.Create(() => list.CollectionChanged -= changed).DisposeWith(_presentedSubscriptions);
            }
            if (preview is not null && effect is not null)
            {
                preview.SelectedPin.Subscribe(selected => shown.Classes.Set("selected", ReferenceEquals(pin, selected)))
                    .DisposeWith(_presentedSubscriptions);
                shown.AddHandler(PointerPressedEvent, SelectOnPress, RoutingStrategies.Tunnel);
                Disposable.Create(() => shown.RemoveHandler(PointerPressedEvent, SelectOnPress)).DisposeWith(_presentedSubscriptions);
                shown.GetObservable(IsKeyboardFocusWithinProperty).Skip(1).Where(focused => focused)
                    .Subscribe(_ => preview.SelectPin(effect, pin)).DisposeWith(_presentedSubscriptions);
            }
            Disposable.Create(() =>
            {
                shown.Classes.Set("numbered-list-item", false);
                shown.Classes.Set("selected", false);
            }).DisposeWith(_presentedSubscriptions);

            void UpdateNumber()
            {
                int index = item?.Index ?? -1;
                shown.Header = index < 0 ? GraphicsStrings.Puppet_Pin : (index + 1).ToString(CultureInfo.CurrentCulture);
                AutomationProperties.SetName(shown, index < 0 ? GraphicsStrings.Puppet_Pin : $"{GraphicsStrings.Puppet_Pin} {index + 1}");
            }

            void SelectOnPress(object? sender, PointerPressedEventArgs e)
            {
                if (e.GetCurrentPoint(shown).Properties.IsLeftButtonPressed)
                    preview!.SelectPin(effect!, pin);
            }
        }

        void DeletePin(object? sender, EventArgs e)
        {
            DeleteRequested?.Invoke(this, e);
        }
    }
}
