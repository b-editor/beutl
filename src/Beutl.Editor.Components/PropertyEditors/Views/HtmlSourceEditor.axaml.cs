using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Media.Html;
using Beutl.Media.Source;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class HtmlSourceEditor : UserControl
{
    public HtmlSourceEditor()
    {
        InitializeComponent();

        // A folder is picked by its index.html.
        FileEditor.OpenOptions = new FilePickerOpenOptions
        {
            FileTypeFilter = [new FilePickerFileType("HTML File") { Patterns = ["*.html", "*.htm"] }],
        };
        FileEditor.ValueConfirmed += FileEditorOnValueConfirmed;
    }

    private void FileEditorOnValueConfirmed(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        if (DataContext is not HtmlSourceEditorViewModel { IsDisposed: false } vm)
            return;
        if (e.NewValue is not FileInfo fi)
            return;

        vm.SetPage(HtmlSource.Open(fi.FullName), HtmlVariableDeclaration.ReadFile(fi.FullName));
    }
}
