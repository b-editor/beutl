using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Controls.Styling.Themes;
using Beutl.Services.StartupTasks;
using Beutl.Testing.Headless;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// Produces PNG captures of the prompt after a crash (#5307) for the pull request, in English: with the projects of two
// windows, and with one project as before.
[TestFixture, NonParallelizable]
[Explicit("Produces PNG captures for manual design review; not a regression test.")]
public sealed class CrashRecoveryCaptureTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);
    private CultureInfo? _culture;
    private CultureInfo? _uiCulture;

    [SetUp]
    public void UseEnglish()
    {
        (_culture, _uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Dark, BeutlDarkBorderTheme.AccentColor);
    }

    [TearDown]
    public void PutTheCultureBack() =>
        (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (_culture!, _uiCulture!);

    [AvaloniaTest]
    [TestCase("crash-recovery-two-projects.png", "Summer trailer.bep", "Interview cut.bep")]
    [TestCase("crash-recovery-one-project.png", "Summer trailer.bep")]
    public async Task Capture_the_prompt(string name, params string[] projects)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true);
        Window window = windows.WindowOf(windows[0]);
        // Without the notices of the start, such as the question about telemetry, which have nothing to do with the prompt.
        if (MainWindows.FindMainView(window) is { } view)
            view.NotificationPanel.IsVisible = false;
        (window.Width, window.Height) = (1000, 640);
        // The prompt is made in a job that a task of the startup posts to the UI thread, which runs it with the culture of the
        // thread and not with that of the test. So is this.
        CultureInfo old = await SetCultureOfPostedJobsAsync(CultureInfo.GetCultureInfo("en-US"));
        try
        {
            await CaptureAsync(window, name, projects);
        }
        finally
        {
            await SetCultureOfPostedJobsAsync(old);
        }
    }

    private static Task<CultureInfo> SetCultureOfPostedJobsAsync(CultureInfo culture) =>
        Task.Run(() =>
            Dispatcher
                .UIThread.InvokeAsync(() =>
                {
                    CultureInfo old = CultureInfo.CurrentUICulture;
                    CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = culture;
                    return old;
                })
                .GetTask()
        );

    private static async Task CaptureAsync(Window window, string name, string[] projects)
    {
        var configuration = new ViewConfig();
        configuration.WindowProjectFiles.Replace([.. projects.Select(CrashRecoveryTests.WriteFile)]);

        var prompt = new CrashRecoveryPromptTask(
            configuration,
            () => true,
            async dialog =>
            {
                Task<FAContentDialogResult> shown = dialog.ShowAsync(window);
                // The dialog fades in over real time.
                await Task.Delay(1000);
                HeadlessTestHelpers.Render(3);
                ThemeCaptureTests.Capture(window, name);
                dialog.Hide(FAContentDialogResult.Primary);
                await shown;
            }
        );
        await prompt.Task.WaitAsync(s_timeout);
    }
}
