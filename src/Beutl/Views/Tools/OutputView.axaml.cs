using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.Services;
using Beutl.ViewModels.Tools;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Views.Tools;

public partial class OutputView : UserControl
{
    private INotificationService Notifications => (DataContext as OutputViewModel)?.Notifications
        ?? Beutl.Controls.ControlNotifications.GetOrDefault(this);

    private static readonly IReadOnlyReactiveProperty<bool> s_notRunning = new ReactivePropertySlim<bool>();
    private readonly IOutputExecutionController? _execution;

    public OutputView()
    {
        InitializeComponent();
    }

    public OutputView(IOutputExecutionController execution)
    {
        _execution = execution ?? throw new ArgumentNullException(nameof(execution));
        InitializeComponent();
    }

    public IReadOnlyReactiveProperty<bool> IsRunning => _execution?.IsRunning ?? s_notRunning;

    private async void SelectDestinationFileClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is OutputViewModel viewModel
            && TopLevel.GetTopLevel(this) is TopLevel topLevel)
        {
            var options = new FilePickerSaveOptions()
            {
                FileTypeChoices = viewModel.GetFilePickerFileTypes()
            };
            IStorageFile? file = await topLevel.StorageProvider.SaveFilePickerAsync(options);

            if (file != null && file.TryGetLocalPath() is string localPath)
            {
                viewModel.DestinationFile.Value = localPath;
                file.Dispose();
            }
        }
    }

    private async void StartOutputClick(object? sender, RoutedEventArgs e)
    {
        Task? execution = null;
        try
        {
            IOutputExecutionController outputExecution = _execution
                ?? throw new InvalidOperationException("The output execution controller was not provided.");
            if (outputExecution.TryStart(out execution))
            {
                await execution;
            }
        }
        catch (OperationCanceledException) when (execution?.IsCanceled == true)
        {
        }
        catch (Exception ex)
        {
            // A run of the checked profiles may be waiting for this export too; the failure is shown once.
            await OutputFailureReporting.ReportUnreportedFailureAsync(ex, Notifications);
        }
    }

    private void CancelOutputClick(object? sender, RoutedEventArgs e)
    {
        _execution?.Cancel();
    }
}
