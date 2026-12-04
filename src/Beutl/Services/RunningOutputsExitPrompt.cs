using System.Reactive.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab;
using Beutl.Logging;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

/// <summary>
/// Asks before a main window closes while outputs of its projects run, and stops them if the user agrees. An exit of several
/// windows asks once for all of them. An output writes its files only once it is complete, so one that ends with the process
/// leaves nothing but its temporary files. Used on the UI thread only.
/// </summary>
internal sealed class RunningOutputsExitPrompt(EditorService editorService)
{
    private static readonly TimeSpan s_stopTimeout = TimeSpan.FromSeconds(10);
    private readonly ILogger _logger = Log.CreateLogger<RunningOutputsExitPrompt>();
    private CancellationTokenSource _skipped = new();

    // Tests answer here, in place of the dialog.
    internal Func<FAContentDialog, CancellationToken, Task<FAContentDialogResult>>? ConfirmAsync { get; set; }

    // Whether the last exit was given up because the user kept Beutl open.
    internal bool WasDeclined { get; private set; }

    internal void ForgetAnswer() => WasDeclined = false;

    // For an exit that does not wait for an answer, such as a shutdown of the system: the outputs are stopped without
    // asking, also while the question is on show.
    internal void SkipQuestion() => _skipped.Cancel();

    internal bool IsQuestionSkipped => _skipped.IsCancellationRequested;

    internal void AskAgain()
    {
        if (_skipped.IsCancellationRequested)
            _skipped = new CancellationTokenSource();
    }

    // False when the user keeps Beutl open, which leaves the outputs running.
    internal Task<bool> TryStopOutputsAsync() => TryStopOutputsAsync([editorService], editorService.Window);

    // The same for the outputs of several windows, asking in window.
    internal async Task<bool> TryStopOutputsAsync(EditorService[] editors, Window? window)
    {
        WasDeclined = false;
        if (Array.TrueForAll(editors, static service => service.RunningOutputs.Value.IsEmpty))
            return true;

        if (!_skipped.IsCancellationRequested && !await AskAsync(editors, window, _skipped.Token))
        {
            WasDeclined = true;
            return false;
        }

        await StopOutputsAsync(editors);
        return true;
    }

    private async Task<bool> AskAsync(EditorService[] editors, Window? window, CancellationToken skipped)
    {
        // The taskbar and the Dock can close a window while it is minimized, or while the user is in another one.
        if (window is not null)
            MainWindows.BringToFront(window);

        FAContentDialog dialog = CreateDialog(GetRunningOutputs(editors).Select(TitleBarStatusViewModel.DescribeOutput));
        try
        {
            Task<FAContentDialogResult> answer = ConfirmAsync?.Invoke(dialog, skipped) ?? ShowAsync(dialog, window, skipped);
            return await answer.WaitAsync(skipped) == FAContentDialogResult.Primary;
        }
        catch (OperationCanceledException) when (skipped.IsCancellationRequested)
        {
            return true;
        }
    }

    private static async Task<FAContentDialogResult> ShowAsync(FAContentDialog dialog, Window? window, CancellationToken skipped)
    {
        Task<FAContentDialogResult> shown = window is null ? dialog.ShowAsync() : dialog.ShowForAsync(window);
        using CancellationTokenRegistration registration = dialog.HideWhenCanceled(skipped);
        return await shown;
    }

    private static OutputProfileItem[] GetRunningOutputs(EditorService[] editors)
        => [.. editors.SelectMany(static service => service.RunningOutputs.Value)];

    private async Task StopOutputsAsync(EditorService[] editors)
    {
        foreach (OutputProfileItem output in GetRunningOutputs(editors))
        {
            output.StopWithItsRun();
        }

        try
        {
            await Task.WhenAll(editors.Select(static service
                    => service.RunningOutputs.Where(static outputs => outputs.IsEmpty).FirstAsync().ToTask()))
                .WaitAsync(s_stopTimeout);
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
