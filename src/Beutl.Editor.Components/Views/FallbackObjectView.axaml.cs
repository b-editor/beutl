using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Serialization;
using Beutl.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.Views;

public partial class FallbackObjectView : UserControl
{
    private INotificationService Notifications => ControlNotifications.FromDataContextOrDefault(this);

    private readonly ILogger _logger = Log.CreateLogger<FallbackObjectView>();

    private readonly SerialDisposable _explanation = new();
    private readonly SerialDisposable _fallback = new();
    private IDisposable? _textBindingRevoker;

    public FallbackObjectView()
    {
        InitializeComponent();
        // The JSON editor opens and closes like the editors in the property tab, and starts closed without any motion.
        ExpandTransitionHelper.Attach(detailsToggle, details);
        ExpandTransitionHelper.Attach(editJsonToggle, jsonSaveButton);
        ExpandTransitionHelper.Attach(editJsonToggle, jsonTextBox);
        editJsonToggle.GetObservable(ToggleButton.IsCheckedProperty)
            .Where(v => v == true)
            .Subscribe(_ => BindJsonText());

        jsonSaveButton.Click += OnSaveClick;
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IFallbackObjectViewModel viewModel)
        {
            try
            {
                viewModel.SetJsonString(jsonTextBox.Text);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An exception has occurred.");
                Notifications.ShowError(MessageStrings.OperationFailed, ex.Message);
            }
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        jsonTextBox.Text = null;
        _textBindingRevoker?.Dispose();
        _textBindingRevoker = null;
        // Among fields it keeps to their edges.
        rows.Margin = DataContext is IServiceProvider services && PropertiesEditorViewModel.SurfaceOf(services).ShowsFields() ? default : new Thickness(8);
        Explain();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Explain();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _fallback.Disposable = null;
        _explanation.Disposable = null;
        base.OnDetachedFromVisualTree(e);
    }

    // Only while it is on the screen, as the store is asked for the name of the extension.
    private void Explain()
    {
        _fallback.Disposable = this.IsAttachedToVisualTree() && DataContext is IFallbackObjectViewModel viewModel
            ? viewModel.GetFallback().Subscribe(Explain)
            : null;
    }

    private void Explain(IFallback? fallback)
    {
        MissingContentViewModel? content = fallback is null ? null
            : new(MissingContent.Of(fallback), (DataContext as IServiceProvider)?.GetService(typeof(IExtensionFinder)) as IExtensionFinder);
        explanation.DataContext = content;
        _explanation.Disposable = content;
        errorText.Text = fallback?.ErrorMessage;
        errorRow.IsVisible = !string.IsNullOrEmpty(fallback?.ErrorMessage);
    }

    private void OnActionClick(object? sender, RoutedEventArgs e) => (explanation.DataContext as MissingContentViewModel)?.Act();

    private void BindJsonText()
    {
        if (DataContext is IFallbackObjectViewModel viewModel
            && _textBindingRevoker == null)
        {
            _textBindingRevoker = jsonTextBox.Bind(TextBox.TextProperty, viewModel.GetJsonString().ToBinding());
        }
    }
}
