using System.Collections.Specialized;
using System.ComponentModel;
using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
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
    private bool _isField;

    public static readonly DirectProperty<PuppetPinItemEditor, Control?> ReorderHandleProperty =
        AvaloniaProperty.RegisterDirect<PuppetPinItemEditor, Control?>(nameof(ReorderHandle), editor =>
            editor.ReorderHandle
        );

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
        if (this.IsAttachedToVisualTree())
            Connect();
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
        if (
            position?.PropertyAdapter.GetEngineProperty()?.GetOwnerObject() is not PuppetPin pin
            || !PropertyEditorHost.TryCreateControl(position, PropertyEditorSurface.ListItem, out Control? control)
            || control is not PropertyEditor editor
        )
            return;

        editor.DataContext = position;
        _isField = PropertiesEditorViewModel.SurfaceOf(model) == PropertyEditorSurface.Field;
        if (!_isField)
            editor.MenuContent = new PropertyEditorMenu { DataContext = position, EditComponentsInFlyout = true };

        var row = new PropertyLinkRow(
            editor,
            position,
            position.GetService<IPropertyLinkSelection>(),
            PropertyEditorSurface.ListItem
        );
        EventHandler presentedChanged = (_, _) => AttachPresented(row.PresentedControl, model, pin);
        row.PresentedControlChanged += presentedChanged;
        Disposable.Create(() => row.PresentedControlChanged -= presentedChanged).DisposeWith(_rowSubscriptions);
        Content = row;
        AttachPresented(row.PresentedControl, model, pin);
    }

    internal void AttachPresented(Control presented, PuppetPinItemViewModel? model, PuppetPin? pin)
    {
        _presentedSubscriptions.Clear();
        ReorderHandle = null;
        if (presented is not IListItemEditor itemEditor)
        {
            return;
        }

        if (presented is PropertyEditor editor)
        {
            if (_isField)
                ShowAsField(editor);
            editor
                .GetObservable(PropertyEditor.ReorderHandleProperty)
                .Subscribe(handle => ReorderHandle = handle)
                .DisposeWith(_presentedSubscriptions);
        }
        else
        {
            ReorderHandle = itemEditor.ReorderHandle;
            PropertyChangedEventHandler reorderChanged = (_, args) =>
            {
                if (args.PropertyName is nameof(IListItemEditor.ReorderHandle) or null or "")
                {
                    ReorderHandle = itemEditor.ReorderHandle;
                }
            };
            itemEditor.PropertyChanged += reorderChanged;
            Disposable.Create(() => itemEditor.PropertyChanged -= reorderChanged).DisposeWith(_presentedSubscriptions);
        }
        itemEditor.DeleteRequested += DeletePin;
        Disposable.Create(() => itemEditor.DeleteRequested -= DeletePin).DisposeWith(_presentedSubscriptions);

        if (model is null || pin is null)
            return;

        var item = model.PropertyAdapter as IListItemAccessor;
        Puppet? effect = pin.FindHierarchicalParent<Puppet>();
        IPreviewPuppetPinEditor? preview = model.EditsSeveralElements
            ? null
            : model.GetService<IPreviewPuppetPinEditor>();
        presented.Classes.Set("numbered-list-item", true);
        UpdateNumber();

        if (item?.List is INotifyCollectionChanged list)
        {
            NotifyCollectionChangedEventHandler changed = (_, _) => UpdateNumber();
            list.CollectionChanged += changed;
            Disposable.Create(() => list.CollectionChanged -= changed).DisposeWith(_presentedSubscriptions);
        }
        if (preview is not null && effect is not null)
        {
            preview
                .SelectedPin.Subscribe(selected => presented.Classes.Set("selected", ReferenceEquals(pin, selected)))
                .DisposeWith(_presentedSubscriptions);
            presented.AddHandler(PointerPressedEvent, SelectOnPress, RoutingStrategies.Tunnel);
            Disposable
                .Create(() => presented.RemoveHandler(PointerPressedEvent, SelectOnPress))
                .DisposeWith(_presentedSubscriptions);
            presented
                .GetObservable(IsKeyboardFocusWithinProperty)
                .Skip(1)
                .Where(focused => focused)
                .Subscribe(_ => preview.SelectPin(effect, pin))
                .DisposeWith(_presentedSubscriptions);
        }
        Disposable
            .Create(() =>
            {
                presented.Classes.Set("numbered-list-item", false);
                presented.Classes.Set("selected", false);
                if (presented is IListItemEditorHeader headerOwner)
                {
                    headerOwner.Header = null;
                }
            })
            .DisposeWith(_presentedSubscriptions);

        void UpdateNumber()
        {
            int index = item?.Index ?? -1;
            string header = index < 0 ? GraphicsStrings.Puppet_Pin : (index + 1).ToString(CultureInfo.CurrentCulture);
            AutomationProperties.SetName(
                presented,
                index < 0 ? GraphicsStrings.Puppet_Pin : $"{GraphicsStrings.Puppet_Pin} {index + 1}"
            );
            if (presented is PropertyEditor shownEditor)
            {
                shownEditor.Header = header;
            }
            else if (presented is IListItemEditorHeader headerOwner)
            {
                headerOwner.Header = header;
            }
        }

        void SelectOnPress(object? sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(presented).Properties.IsLeftButtonPressed)
                preview!.SelectPin(effect!, pin);
        }
    }

    // Also the editor of the property that the pin's position is linked to, which takes the place of its own.
    private static void ShowAsField(PropertyEditor editor)
    {
        if (editor.EditorStyle == PropertyEditorStyle.Field)
            return;

        editor.EditorStyle = PropertyEditorStyle.Field;
        if (editor.DataContext is not PropertyEditorViewModel viewModel)
            return;

        var menu = new PropertyEditorMenu
        {
            DataContext = viewModel,
            EditComponentsInFlyout = true,
            IsField = true,
            ShowsAtRest = true,
        };
        editor.MenuContent = menu;
        menu.OpenFrom(editor);
        PropertyEditorControls.ShowMovement(editor, viewModel);
    }

    private void DeletePin(object? sender, EventArgs e)
    {
        DeleteRequested?.Invoke(this, e);
    }
}
