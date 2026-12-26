using Avalonia.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class ScriptEditor : UserControl
{
    public ScriptEditor()
    {
        InitializeComponent();
        ScriptStringEditor.AddHandler(PropertyEditor.ValueConfirmedEvent, OnValueConfirmed);
        ScriptStringEditor.AddHandler(PropertyEditor.ValueChangedEvent, OnValueChanged);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (
            DataContext is ScriptEditorViewModel { IsDisposed: false } viewModel
            && PropertiesEditorViewModel.SurfaceOf(viewModel) == PropertyEditorSurface.Field
            && ScriptStringEditor.EditorStyle != PropertyEditorStyle.Field
        )
        {
            PropertyEditorControls.FitField(viewModel, this, isInPlace: true);
        }
    }

    private void OnValueConfirmed(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        if (DataContext is not ScriptEditorViewModel { IsDisposed: false } vm)
            return;
        if (e.Expect<string?>(sender) is not { } args)
            return;

        vm.SetValue(args.OldValue, args.NewValue);
    }

    private void OnValueChanged(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        if (DataContext is not ScriptEditorViewModel { IsDisposed: false } vm)
            return;

        if (sender is StringEditor editor)
        {
            editor.Text = vm.SetCurrentValueAndGetCoerced(editor.Text);
        }
    }
}
