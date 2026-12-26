using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class CoreObjectListItemEditor : PresenterListItemEditor, IFieldView
{
    public CoreObjectListItemEditor()
    {
        InitializeComponent();
        AttachParts(reorderHandle, content, presenterEditor);
    }

    // In the element panel the heading says what the item is.
    void IFieldView.ShowAsField()
    {
        FieldLayout.FitHeading(reorderHandle, deleteButton, count: 2);
        properties.Margin = FieldLayout.Content;
        presenterEditor.EditorStyle = PropertyEditorStyle.Field;
        presenterEditor.Classes.Add("list-row");
        FieldLayout.FitGrip(presenterEditor);
        presenterEditor.Margin = default;
        presenterDeleteButton.Margin = new Thickness(0, 0, 5, 0);
        IObservable<string> name = this.GetObservable(DataContextProperty)
            .Select(context =>
                (context as ICoreObjectEditorViewModel)?.Value ?? Observable.ReturnThenNever<CoreObject?>(null)
            )
            .Switch()
            .Select(NameOf)
            .Switch();
        reorderHandle[!ContentControl.ContentProperty] = name.ToBinding();
        presenterEditor[!PropertyEditor.HeaderProperty] = name.ToBinding();
    }

    private static IObservable<string> NameOf(CoreObject? item) =>
        item?.Name.GetObservable()
            .Select(name =>
                string.IsNullOrWhiteSpace(name) ? TypeDisplayHelpers.GetLocalizedName(item.GetType()) : name
            )
        ?? Observable.ReturnThenNever(Strings.Item);

    private async void NewClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ICoreObjectEditorViewModel { IsDisposed: false } viewModel)
            return;

        await CoreObjectPickerHelper.NewInstanceOrPickAsync(this, sender as Button, viewModel);
    }
}
