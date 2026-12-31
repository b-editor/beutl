using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Interactivity;
using Beutl.Extensibility;

namespace Beutl.Controls.PropertyEditors;

public class EnumItem(string? displayName, string? description, object value)
{
    public string DisplayName { get; } = displayName ?? string.Empty;

    public string? Description { get; } = description;

    public object Value { get; } = value;

    // False for what cannot be chosen here.
    public bool IsEnabled { get; init; } = true;
}

public partial class EnumEditor : PropertyEditor, IValueEditorControl<int>
{
    private IDisposable? _disposable;

    [GeneratedStyledProperty]
    public partial IReadOnlyList<EnumItem>? Items { get; set; }

    [GeneratedDirectProperty(AddOwnerFrom = typeof(SelectingItemsControl), DefaultBindingMode = BindingMode.TwoWay)]
    public partial int SelectedIndex { get; set; }

    internal override double? SharedValueWidth => ChoiceWidth;

    private ComboBox InnerComboBox { get; set; } = null!;

    public void Connect(IValueEditorContext<int> context) => ConnectConfirmedValue(context, SelectedIndexProperty);

    private int PrevSelectedIndex { get; set; }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _disposable?.Dispose();
        base.OnApplyTemplate(e);
        InnerComboBox = e.NameScope.Get<ComboBox>("PART_InnerComboBox");

        _disposable = InnerComboBox.AddDisposableHandler(SelectingItemsControl.SelectionChangedEvent, OnComboBoxSelectionChanged);
        InnerComboBox.ContainerPrepared += static (sender, e) =>
            e.Container.IsEnabled = (sender as ComboBox)?.Items[e.Index] is not EnumItem { IsEnabled: false };

        PrevSelectedIndex = SelectedIndex;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Size measured = base.MeasureOverride(availableSize);
        UpdateAutoCompact(availableSize);
        return measured;
    }

    protected virtual void OnComboBoxSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // A change that only clears the selection is ignored.
        if (e.AddedItems.Count > 0)
        {
            RaiseEvent(new PropertyEditorValueChangedEventArgs<int>(InnerComboBox.SelectedIndex, PrevSelectedIndex, ValueConfirmedEvent));
            PrevSelectedIndex = SelectedIndex;
        }
    }
}
