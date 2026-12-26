using System.Reactive.Subjects;
using Avalonia.Threading;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Services;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors;

// Links a property to another one by clicking it: the source gets the GetProperty<T> expression that reads the
// target (PropertyPaths). The edit commits once, so undo restores the old expression.
internal sealed class PropertyLinkSelectionService(INotificationService notifications)
    : IPropertyLinkSelection,
        IDisposable
{
    private readonly ReactivePropertySlim<bool> _isSelecting = new();
    private readonly Subject<PropertyLinkFailure> _failure = new();
    private PropertyLinkSource? _source;
    private IPropertyPicker? _picker;
    private int _viewsWithRows;
    private bool _disposed;

    public IReadOnlyReactiveProperty<bool> IsSelectingLinkTarget => _isSelecting;

    public IObservable<PropertyLinkFailure> Failure => _failure;

    public IPropertyPicker? Picker => _picker;

    public bool IsSource(PropertyEditorViewModel editor) => _source is { } source && source.Matches(editor);

    public void BeginLinkSelection(PropertyEditorViewModel source)
    {
        if (
            _disposed
            || source.IsDisposed
            || source.PropertyAdapter.GetEngineProperty() is not { } property
            || property.GetOwnerObject() is not { } owner
        )
        {
            CancelLinkSelection();
            return;
        }

        // The candidates are those of the new source, so tell the rows even when selection was already on.
        CancelLinkSelection();
        _source = new PropertyLinkSource(source, property, owner, source.CreateLinkExpressionWriter());
        // The panel can stop showing the source element; removing it from the scene ends the picking.
        if (_source.Hierarchy is { } hierarchy)
            hierarchy.DetachedFromHierarchy += OnSourceDetached;
        _isSelecting.Value = true;
    }

    public void BeginPicking(IPropertyPicker picker)
    {
        CancelLinkSelection();
        if (_disposed)
            return;

        _picker = picker;
        _isSelecting.Value = true;
    }

    public void CancelLinkSelection()
    {
        UnsubscribeSource();
        _picker = null;
        if (!_disposed)
            _isSelecting.Value = false;
    }

    public IDisposable ShowRows()
    {
        _viewsWithRows++;
        return Disposable.Create(() =>
        {
            _viewsWithRows--;
            // Another property tab can take the place of this one: selecting an element shows it in one after the other.
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (_viewsWithRows == 0)
                        CancelLinkSelection();
                },
                DispatcherPriority.Background
            );
        });
    }

    public void FinishLinkSelection()
    {
        IPropertyPicker? picker = _picker;
        CancelLinkSelection();
        picker?.OnFinished();
    }

    public bool CanLinkTo(PropertyEditorViewModel target)
    {
        if (_disposed || !_isSelecting.Value || target.IsDisposed)
            return false;
        if (_picker is not null)
            return _picker.CanPick(target);
        if (_source is not { } source)
            return false;
        if (target.EditsSeveralElements)
            return false;
        // Another editor of the same property, as its object's own panel shows, is the property itself too. An object that is
        // still outside the scene, as a transform that its element lacks is until its first edit, would not be found again.
        if (
            target.PropertyAdapter.GetEngineProperty() is not { } targetProperty
            || targetProperty.GetOwnerObject() is null or IHierarchical { HierarchicalParent: null }
            || PropertyLinkSource.IsSameProperty(source.Property, targetProperty)
        )
        {
            return false;
        }

        return targetProperty.ValueType == source.ValueType;
    }

    public bool TryChooseLinkTarget(PropertyEditorViewModel target)
    {
        if (!CanLinkTo(target))
            return false;

        if (_picker is { } picker)
        {
            picker.Pick(target);
            // Other rows can be taken after it, so tell them.
            _isSelecting.ForceNotify();
            return true;
        }

        // Without a picker, CanLinkTo holds only for a source and a target property that has an owner.
        PropertyLinkSource source = _source!;
        IProperty targetProperty = target.PropertyAdapter.GetEngineProperty()!;
        string expression = PropertyPaths.GetPropertyCode(targetProperty.GetOwnerObject()!, targetProperty);

        bool set;
        string? error;
        if (source.Editor is { IsDisposed: false } editor)
            set = editor.SetExpression(expression, out error);
        else if (source.Writer is { } writer)
            set = writer.TrySet(expression, out error);
        else
        {
            set = false;
            error = MessageStrings.OperationFailed;
        }

        CancelLinkSelection();
        if (!set)
        {
            string message = error ?? MessageStrings.OperationFailed;
            if (source.Editor is { IsDisposed: false })
                _failure.OnNext(new PropertyLinkFailure(source, message));
            else
                notifications.ShowError(Strings.LinkToAnotherProperty, message);
        }

        return set;
    }

    private void UnsubscribeSource()
    {
        if (_source?.Hierarchy is { } hierarchy)
            hierarchy.DetachedFromHierarchy -= OnSourceDetached;
        _source = null;
    }

    private void OnSourceDetached(object? sender, HierarchyAttachmentEventArgs e) => CancelLinkSelection();

    public void Dispose()
    {
        _disposed = true;
        UnsubscribeSource();
        _picker = null;
        _isSelecting.Dispose();
        // Completed, not disposed: a menu that asks late gets no error instead of an exception.
        _failure.OnCompleted();
    }
}
