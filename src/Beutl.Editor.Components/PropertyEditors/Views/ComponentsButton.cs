using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings;
using Path = Avalonia.Controls.Shapes.Path;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Shows while the pointer is over a field with several numbers, and opens a menu that separates them or gives all of them one
// value. It lies over free room of the field, or over the gap between two fields that are separated.
internal sealed class ComponentsButton : Button
{
    private static Geometry? s_joined;
    private static Geometry? s_same;
    private static Geometry? s_apart;

    private readonly PropertyEditorViewModel _owner;
    private readonly Control _hovered;
    private readonly bool _isApart;
    private readonly ReactivePropertySlim<bool>? _uniform;
    private readonly Path _icon;
    private readonly Border _fill;
    private readonly ReactivePropertySlim<string> _iconBrush = new("TextSecondaryBrush");
    private readonly ReactivePropertySlim<bool> _isFilled = new();
    private IDisposable? _subscription;

    private ComponentsButton(PropertyEditorViewModel owner, Control hovered, bool isApart, ReactivePropertySlim<bool>? uniform)
    {
        _owner = owner;
        _hovered = hovered;
        _isApart = isApart;
        _uniform = uniform;
        Name = "componentsButton";
        if (isApart)
        {
            // A little wider than the gap, so that it is easier to hit.
            Width = 14;
            Height = 22;
        }

        // Tab goes from value to value, and the field's own menu has the same commands.
        IsTabStop = false;
        Focusable = false;
        Cursor = new Cursor(StandardCursorType.Arrow);
        _icon = new Path
        {
            Width = 16,
            Height = 16,
            StrokeThickness = 1.5,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        _icon[!Path.StrokeProperty] = _iconBrush.Select(key => BrushOf(_icon, key)).Switch().ToBinding();
        _fill = new Border { CornerRadius = new CornerRadius(5), Child = _icon };
        _fill[!Border.BackgroundProperty] = _isFilled
            .Select(isFilled => isFilled ? BrushOf(_fill, "PropertyFieldNumberPointerOver") : Observable.ReturnThenNever<IBrush?>(Brushes.Transparent))
            .Switch()
            .ToBinding();
        Template = new FuncControlTemplate<ComponentsButton>((_, _) => _fill);
        string tip = uniform is null ? Strings.SeparateComponents : $"{Strings.SeparateComponents} / {Strings.SameValueForAll}";
        ToolTip.SetTip(this, tip);
        AutomationProperties.SetName(this, tip);
        Update();
    }

    protected override Type StyleKeyOverride => typeof(Button);

    // The menu that is open.
    internal FAMenuFlyout? Menu { get; private set; }

    private bool IsOne => !_isApart && _uniform?.Value == true;

    // Null for a field that offers neither.
    internal static ComponentsButton? Create(PropertyEditorViewModel owner, Control hovered, bool isApart)
    {
        ReactivePropertySlim<bool>? uniform = owner is IVectorNumbers and IConfigureUniformEditor configure ? configure.IsUniformEditorEnabled : null;
        return owner.CanSeparateComponents || uniform is not null ? new ComponentsButton(owner, hovered, isApart, uniform) : null;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_owner.IsDisposed) return;

        IObservable<bool> isOne = _uniform ?? Observable.ReturnThenNever(false);
        _subscription = _hovered.GetObservable(IsPointerOverProperty)
            .CombineLatest(_hovered.GetObservable(IsKeyboardFocusWithinProperty), _owner.CanEditProperty, isOne, (_, _, _, _) => 0)
            .Subscribe(_ => Update());
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _subscription?.Dispose();
        _subscription = null;
        Menu?.Hide();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsPointerOverProperty && _fill is not null) Update();
    }

    private static IObservable<IBrush?> BrushOf(Control control, string key)
        => control.GetResourceObservable(key).Select(brush => brush as IBrush);

    private void Update()
    {
        bool isActive = IsPointerOver || Menu is not null;
        _icon.Data = _isApart
            ? s_apart ??= Geometry.Parse("M6 6.5V5a2 2 0 0 1 4 0v1.5M6 9.5V11a2 2 0 0 0 4 0V9.5M3.5 8h1.2M11.3 8h1.2")
            : IsOne
                ? s_same ??= Geometry.Parse("M3.5 6h9M3.5 10h9")
                : s_joined ??= Geometry.Parse("M7 9a3 3 0 0 0 4 0l2.5-2.5a3 3 0 0 0-4-4L8.5 3.5M9 7a3 3 0 0 0-4 0L2.5 9.5a3 3 0 0 0 4 4l1-1");
        _iconBrush.Value = IsOne ? "AccentTextBrush" : isActive ? "TextPrimaryBrush" : "TextSecondaryBrush";
        _isFilled.Value = isActive;

        bool isEditing = _hovered.IsKeyboardFocusWithin
            && TopLevel.GetTopLevel(_hovered)?.FocusManager?.GetFocusedElement() is TextBox;
        bool shows = !_owner.IsDisposed && (Menu is not null || (_hovered.IsPointerOver && !isEditing && _owner.CanEditProperty.Value));
        Opacity = shows ? 1 : 0;
        IsHitTestVisible = shows;
    }

    // Raises no click of its own, which what holds the field could take for one on it.
    protected override void OnClick()
    {
        if (Menu is not null)
        {
            Menu.Hide();
            return;
        }

        if (_owner.IsDisposed) return;

        var menu = new FAMenuFlyout { Placement = PlacementMode.Bottom };
        bool canJoin = !_isApart || _owner.CanUnseparateComponents.Value;
        if (_owner.CanSeparateComponents)
        {
            FAToggleMenuFlyoutItem separate = Add(Strings.SeparateComponents, _isApart, _isApart ? canJoin : _owner.CanEditProperty.Value, () =>
            {
                if (_isApart) _owner.UnseparateComponents();
                else _owner.SeparateComponents();
            });
            if (_isApart)
            {
                ToolTip.SetTip(separate, _owner.UnseparateComponentsDescription);
                ToolTip.SetShowOnDisabled(separate, true);
            }
        }

        if (_uniform is { } uniform)
        {
            bool isOne = IsOne;
            Add(Strings.SameValueForAll, isOne, canJoin && _owner.CanEdit.Value, () =>
            {
                if (_isApart)
                {
                    _owner.UnseparateComponents();
                    if (_owner.IsSeparated) return;
                }

                uniform.Value = !isOne;
            });
        }

        Menu = menu;
        menu.Closed += (_, _) =>
        {
            Menu = null;
            Update();
        };
        Update();
        menu.ShowAt(this);

        FAToggleMenuFlyoutItem Add(string text, bool isChecked, bool isEnabled, Action choose)
        {
            var item = new FAToggleMenuFlyoutItem { Text = text, IsChecked = isChecked, IsEnabled = isEnabled };
            item.Click += (_, _) =>
            {
                if (!_owner.IsDisposed) choose();
            };
            menu.Items.Add(item);
            return item;
        }
    }
}
