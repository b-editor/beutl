using System.Reactive.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab;
using Beutl.Logging;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

/// <summary>
/// Asks before a main window closes while outputs of its projects run, and stops them if the user agrees. An exit of several
/// windows asks once for all of them. A window that closes while others stay open asks about closing it, and not about an
/// exit. An output writes its files only once it is complete, so one that ends with the process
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

    // False when the user keeps Beutl open, which leaves the outputs running. closesWindowOnly asks about closing the window,
    // which leaves Beutl running.
    internal Task<bool> TryStopOutputsAsync(bool closesWindowOnly = false)
        => TryStopOutputsAsync([editorService], editorService.Window, closesWindowOnly);

    // The same for the outputs of several windows, asking in window.
    internal async Task<bool> TryStopOutputsAsync(EditorService[] editors, Window? window, bool closesWindowOnly = false)
    {
        WasDeclined = false;
        if (GetEndingOutputs(editors, closesWindowOnly).Length == 0)
            return true;

        if (!_skipped.IsCancellationRequested && !await AskAsync(editors, window, closesWindowOnly, _skipped.Token))
        {
            WasDeclined = true;
            return false;
        }

        await StopOutputsAsync(editors, closesWindowOnly);
        return true;
    }

    // Whether an exit would end an output of the window.
    internal static bool HasEndingOutputs(EditorService editors) => editors.RunningOutputs.Value.Any(output => IsEnding(output, false));

    private static bool IsEnding(IRunningOutput output, bool closesWindowOnly)
        => !output.GoesOnElsewhere && !(closesWindowOnly && output.IsOfApp);

    private async Task<bool> AskAsync(EditorService[] editors, Window? window, bool closesWindowOnly, CancellationToken skipped)
    {
        // The taskbar and the Dock can close a window while it is minimized, or while the user is in another one.
        if (window is not null)
            MainWindows.BringToFront(window);

        FAContentDialog dialog = CreateDialog(GetEndingOutputs(editors, closesWindowOnly).Select(static output => output.Title), closesWindowOnly);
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

    // Every window has those of the application.
    private static IRunningOutput[] GetEndingOutputs(EditorService[] editors, bool closesWindowOnly)
        => [.. editors.SelectMany(static service => service.RunningOutputs.Value).Distinct().Where(output => IsEnding(output, closesWindowOnly))];

    private async Task StopOutputsAsync(EditorService[] editors, bool closesWindowOnly)
    {
        foreach (IRunningOutput output in GetEndingOutputs(editors, closesWindowOnly))
        {
            output.StopWithItsQueue();
        }

        try
        {
            await Task.WhenAll(editors.Select(service => service.RunningOutputs
                    .Where(outputs => !outputs.Any(output => IsEnding(output, closesWindowOnly))).FirstAsync().ToTask()))
                .WaitAsync(s_stopTimeout);
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(ex, "The running outputs did not stop in time, so Beutl exits with them.");
        }
    }

    internal static FAContentDialog CreateDialog(IEnumerable<string> outputs, bool closesWindowOnly = false)
    {
        return new FAContentDialog
        {
            Title = closesWindowOnly ? Strings.CloseWindowWhileExporting : Strings.ExitWhileExporting,
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = MessageStrings.ExitWhileExporting, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = string.Join('\n', outputs), TextWrapping = TextWrapping.Wrap },
                },
            },
            PrimaryButtonText = closesWindowOnly
                ? Strings.CloseWindowWhileExporting_StopAndClose
                : Strings.ExitWhileExporting_StopAndExit,
            CloseButtonText = Strings.Cancel,
            // Enter must not stop an export.
            DefaultButton = FAContentDialogButton.Close,
        };
    }
}
