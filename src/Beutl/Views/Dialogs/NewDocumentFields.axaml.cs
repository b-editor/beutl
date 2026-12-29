using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Controls.PropertyEditors;
using Beutl.ViewModels.Dialogs;
using Reactive.Bindings.Extensions;

namespace Beutl.Views.Dialogs;

/// <summary>
/// The name, the folder and the format of a <see cref="NewDocumentViewModel"/>, as the new project and new scene dialogs
/// ask for them.
/// </summary>
public sealed partial class NewDocumentFields : UserControl
{
    private readonly CompositeDisposable _bindings = [];

    public NewDocumentFields()
    {
        InitializeComponent();
    }

    /// <summary>Gets or sets whether the size, frame rate and audio can be changed, or are only shown.</summary>
    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool CanEditFormat { get; set; }

    private NewDocumentViewModel? ViewModel => DataContext as NewDocumentViewModel;

    /// <summary>Focuses the name with all of it selected, so typing replaces it straight away.</summary>
    public void FocusName()
    {
        // The dialog gives its default button the focus as it opens, which this comes after.
        Dispatcher.UIThread.Post(() =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        });
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _bindings.Clear();
        if (ViewModel is { } viewModel)
        {
            // The generic editor's values take no XAML binding, so they are bound here.
            SizeEditor.Bind(Vector2Editor<int>.FirstValueProperty, viewModel.Width.ToPropertyBinding(BindingMode.TwoWay))
                .DisposeWith(_bindings);
            SizeEditor.Bind(Vector2Editor<int>.SecondValueProperty, viewModel.Height.ToPropertyBinding(BindingMode.TwoWay))
                .DisposeWith(_bindings);
            _bindings.Add(ProposedNameSelection.Keep(viewModel, NameBox));
            SizeEditor.GetObservable(DataValidationErrors.HasErrorsProperty)
                .CombineLatest(
                    SampleRateBox.GetObservable(DataValidationErrors.HasErrorsProperty),
                    (size, sampleRate) => size || sampleRate)
                .Subscribe(unreadable => viewModel.HasUnreadableText.Value = unreadable)
                .DisposeWith(_bindings);
        }
    }

    private void SwapSize_Click(object? sender, RoutedEventArgs e)
    {
        ViewModel?.SwapSize();
    }

    private async void PickLocation(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel
            && await LocationPicker.PickFolderAsync(this) is { } localPath)
        {
            viewModel.Location.Value = localPath;
        }
    }
}
