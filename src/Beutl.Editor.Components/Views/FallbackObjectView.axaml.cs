using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Beutl.Controls;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.Views;

public partial class FallbackObjectView : UserControl
{
    private INotificationService Notifications => ControlNotifications.FromDataContextOrDefault(this);

    private readonly ILogger _logger = Log.CreateLogger<FallbackObjectView>();

    private IDisposable? _textBindingRevoker;

    public FallbackObjectView()
    {
        InitializeComponent();
        // The JSON editor opens and closes like the editors in the property tab, and starts closed without any motion.
        ExpandTransitionHelper.Attach(editJsonToggle, jsonSaveButton);
        ExpandTransitionHelper.Attach(editJsonToggle, jsonTextBox);
        editJsonToggle
            .GetObservable(ToggleButton.IsCheckedProperty)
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
    }

    private void BindJsonText()
    {
        if (DataContext is IFallbackObjectViewModel viewModel && _textBindingRevoker == null)
        {
            _textBindingRevoker = jsonTextBox.Bind(TextBox.TextProperty, viewModel.GetJsonString().ToBinding());
        }
    }
}
