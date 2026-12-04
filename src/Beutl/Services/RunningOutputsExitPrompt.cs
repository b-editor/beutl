using System.Reactive.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab;
using Beutl.Logging;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

/// <summary>
/// Asks before Beutl exits while outputs of any project run, and stops them if the user agrees. An output writes its
/// files only once it is complete, so one that ends with the process leaves nothing but its temporary files.
/// Used on the UI thread only.
/// </summary>
internal sealed class RunningOutputsExitPrompt(EditorService editorService)
{
    private static readonly TimeSpan s_stopTimeout = TimeSpan.FromSeconds(10);
    private readonly ILogger _logger = Log.CreateLogger<RunningOutputsExitPrompt>();
    private CancellationTokenSource _skipped = new();

    internal Func<FAContentDialog, CancellationToken, Task<FAContentDialogResult>> ConfirmAsync { get; set; } =
        static async (dialog, token) =>
        {
            Task<FAContentDialogResult> shown = dialog.ShowAsync();
            using CancellationTokenRegistration registration = dialog.HideWhenCanceled(token);
            return await shown;
        };

    // Whether the last exit was given up because the user kept Beutl open.
    internal bool WasDeclined { get; private set; }

    // For an exit that does not wait for an answer, such as a shutdown of the system: the outputs are stopped without
    // asking, also while the question is on show.
    internal void SkipQuestion() => _skipped.Cancel();

    internal void AskAgain()
    {
        if (_skipped.IsCancellationRequested)
            _skipped = new CancellationTokenSource();
    }

    // False when the user keeps Beutl open, which leaves the outputs running.
    internal async Task<bool> TryStopOutputsAsync()
    {
        WasDeclined = false;
        if (editorService.RunningOutputs.Value.IsEmpty)
            return true;

        if (!_skipped.IsCancellationRequested && !await AskAsync(_skipped.Token))
        {
            WasDeclined = true;
            return false;
        }

        await StopOutputsAsync();
        return true;
    }

    private async Task<bool> AskAsync(CancellationToken skipped)
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } window })
        {
            // The taskbar and the Dock can close Beutl while its window is minimized.
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Activate();
        }

        FAContentDialog dialog = CreateDialog(editorService.RunningOutputs.Value.Select(TitleBarStatusViewModel.DescribeOutput));
        try
        {
            return await ConfirmAsync(dialog, skipped).WaitAsync(skipped) == FAContentDialogResult.Primary;
        }
        catch (OperationCanceledException) when (skipped.IsCancellationRequested)
        {
            return true;
        }
    }

    private async Task StopOutputsAsync()
    {
        foreach (OutputProfileItem output in editorService.RunningOutputs.Value)
        {
            output.StopWithItsRun();
        }

        try
        {
            await editorService.RunningOutputs.Where(outputs => outputs.IsEmpty).FirstAsync().ToTask().WaitAsync(s_stopTimeout);
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(ex, "The running outputs did not stop in time, so Beutl exits with them.");
        }
    }

    internal static FAContentDialog CreateDialog(IEnumerable<string> outputs)
    {
        return new FAContentDialog
        {
            Title = Strings.ExitWhileExporting,
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = MessageStrings.ExitWhileExporting, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = string.Join('\n', outputs), TextWrapping = TextWrapping.Wrap },
                },
            },
            PrimaryButtonText = Strings.ExitWhileExporting_StopAndExit,
            CloseButtonText = Strings.Cancel,
            // Enter must not stop an export.
            DefaultButton = FAContentDialogButton.Close,
        };
    }
}
