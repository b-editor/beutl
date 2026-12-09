using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.StartupTasks;

public sealed class CrashRecoveryPromptTask : StartupTask
{
    private readonly ILogger<CrashRecoveryPromptTask> _logger = Log.CreateLogger<CrashRecoveryPromptTask>();

    public CrashRecoveryPromptTask(ViewConfig configuration)
        : this(
            configuration,
            UnhandledExceptionHandler.LastExecutionExceptionWasThrown,
            static dialog => dialog.ShowForLastUsedWindowAsync())
    {
    }

    // crashed says whether the last run ended with an unhandled exception, and ask shows the prompt until the user has
    // answered it. A test gives its own, as the first reads a file of the home and the second needs a window.
    internal CrashRecoveryPromptTask(ViewConfig configuration, Func<bool> crashed, Func<FAContentDialog, Task> ask)
    {
        // Read now, as the application starts, before a window opens a project and they are written again.
        string[] windowProjectFiles = [.. configuration.WindowProjectFiles];
        string? lastProjectFile = configuration.LastOpenedProjectFile.Value;
        Task = Task.Run(async () =>
        {
            using Activity? activity = Telemetry.StartActivity("CrashRecoveryPromptTask");

            if (!crashed())
            {
                return;
            }

            string[] offered = FindProjectsToOffer(windowProjectFiles, lastProjectFile);
            LastProjectFile = offered.FirstOrDefault();

            await App.WaitWindowOpened();

            (bool restrictedMode, string[] restore) = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                var restrictedModeCheckBox = new CheckBox
                {
                    Content = MessageStrings.CrashRecoveryRestrictedModeOption,
                    IsChecked = false,
                };

                var stack = new StackPanel
                {
                    Orientation = Orientation.Vertical,
                    Spacing = 8,
                };
                stack.Children.Add(new TextBlock
                {
                    Text = MessageStrings.CrashRecoveryDescription,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                });

                // One box for each project, so that the user can leave out one that made Beutl crash.
                CheckBox[] restoreCheckBoxes =
                [
                    .. offered.Select(static file => new CheckBox
                    {
                        Content = string.Format(
                            MessageStrings.CrashRecoveryRestoreOption,
                            Path.GetFileName(file)),
                        IsChecked = true,
                    }),
                ];
                stack.Children.AddRange(restoreCheckBoxes);
                stack.Children.Add(restrictedModeCheckBox);

                var dialog = new FAContentDialog
                {
                    Title = MessageStrings.PreviousSessionErrorTitle,
                    Content = stack,
                    PrimaryButtonText = Strings.OK,
                };

                // Closing the window that shows it answers with what the boxes say, as Escape does.
                await ask(dialog);

                string[] chosen = [.. offered.Where((_, index) => restoreCheckBoxes[index].IsChecked == true)];
                ForgetDeclined(configuration, offered.Except(chosen, StringComparer.Ordinal));
                return (restrictedModeCheckBox.IsChecked == true, chosen);
            });

            IsRestrictedMode = restrictedMode;
            ProjectFilesToRestore = restore;
            RestoreLastProject = restore.Length > 0;

            if (restrictedMode)
            {
                _logger.LogInformation("User opted to start in restricted mode.");
            }
        });
    }

    public override Task Task { get; }

    public bool IsRestrictedMode { get; private set; }

    public bool RestoreLastProject { get; private set; }

    // The first project offered, which opens in the window that is there at the start.
    public string? LastProjectFile { get; private set; }

    // The projects the user chose to open again, the first in the window that is there at the start and each other one in a
    // window of its own, in this order.
    internal IReadOnlyList<string> ProjectFilesToRestore { get; private set; } = [];

    // The projects that the windows showed, in the order the windows were used, those whose files are gone left out. When
    // none of them is left, the one project of LastOpenedProjectFile, as with a single window. That can be a project in the
    // background of a window that showed none.
    internal static string[] FindProjectsToOffer(IEnumerable<string> windowProjectFiles, string? lastProjectFile)
    {
        string[] offered = [.. windowProjectFiles.Where(Exists).Distinct(StringComparer.Ordinal)];
        if (offered.Length == 0 && Exists(lastProjectFile))
            offered = [lastProjectFile!];

        return offered;

        static bool Exists(string? file) => !string.IsNullOrEmpty(file) && File.Exists(file);
    }

    // A project the user does not want back is not offered again after the next crash, if Beutl crashes before a window
    // shows a project.
    private static void ForgetDeclined(ViewConfig configuration, IEnumerable<string> declined)
    {
        foreach (string file in declined)
        {
            configuration.WindowProjectFiles.Remove(file);
            if (string.Equals(configuration.LastOpenedProjectFile.Value, file, StringComparison.Ordinal))
                configuration.LastOpenedProjectFile.Value = null;
        }
    }
}
