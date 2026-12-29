using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.OutputTab;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests.ComputerExports;

// An export for another computer belongs to no window: all of them list it, and it lasts for as long as Beutl runs.
[TestFixture, NonParallelizable]
public sealed class ComputerExportWindowsTests
{
    [AvaloniaTest]
    public async Task Every_window_lists_it_until_it_ends()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        var output = new Output();
        IDisposable shown = windows.Runtime.ShowOutput(output);
        HeadlessTestHelpers.Settle();
        MainViewModel third = windows.Open();

        foreach (MainViewModel window in new[] { windows[0], windows[1], third })
            Assert.That(window.EditorService.RunningOutputs.Value, Is.EqualTo(new[] { output }));

        shown.Dispose();
        HeadlessTestHelpers.Settle();
        foreach (MainViewModel window in new[] { windows[0], windows[1], third, windows.Open() })
            Assert.That(window.EditorService.RunningOutputs.Value, Is.Empty);
    }

    [AvaloniaTest]
    public async Task Only_the_exit_of_Beutl_asks_about_it()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        MainViewModel left = windows[1];
        var output = new Output();
        IDisposable shown = windows.Runtime.ShowOutput(output);
        output.Stopped = shown.Dispose;
        HeadlessTestHelpers.Settle();
        int questions = 0;
        var answer = FAContentDialogResult.None;
        foreach (MainViewModel window in new[] { windows[0], left })
        {
            window.ExitPrompt.ConfirmAsync = (_, _) =>
            {
                questions++;
                return Task.FromResult(answer);
            };
        }

        await windows.CloseAsync(windows[0]);
        Assert.That((questions, output.IsStopped), Is.EqualTo((0, false)), "it goes on with the other window");

        left.RequestExit(windows.Lifetime);
        await left.WaitForShutdownRequestAsync().WaitAsync(TestLimits.Hang);
        Assert.That((questions, output.IsStopped), Is.EqualTo((1, false)));

        answer = FAContentDialogResult.Primary;
        left.RequestExit(windows.Lifetime);
        await windows.WaitForAsync("exit");
        Assert.That((questions, output.IsStopped), Is.EqualTo((2, true)));
    }

    // One that another computer makes for this one. The next start gets what came of it.
    [AvaloniaTest]
    public async Task Nothing_is_asked_about_an_export_that_goes_on_elsewhere()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        var output = new Output { GoesOnElsewhere = true };
        using IDisposable shown = windows.Runtime.ShowOutput(output);
        HeadlessTestHelpers.Settle();
        foreach (MainViewModel window in new[] { windows[0], windows[1] })
            window.ExitPrompt.ConfirmAsync = static (_, _) => throw new InvalidOperationException("Nothing is to be asked.");

        windows[1].RequestExit(windows.Lifetime);

        await windows.WaitForAsync("exit");
        Assert.That(output.IsStopped, Is.False);
    }

    private sealed class Output : IRunningOutput
    {
        public string Name => "trip.mp4";

        public string Title => Name;

        public string? DestinationFile => null;

        public bool IsByAgent => false;

        public bool IsOfApp => true;

        public bool GoesOnElsewhere { get; init; }

        public Guid? AgentThreadId => null;

        public IReadOnlyReactiveProperty<OutputProgress> Progress { get; } =
            new ReactivePropertySlim<OutputProgress>(new OutputProgress(OutputStage.Running));

        public bool IsStopped { get; private set; }

        public Action? Stopped { get; set; }

        public void Stop()
        {
            IsStopped = true;
            Stopped?.Invoke();
        }

        public void StopWithItsQueue() => Stop();
    }
}
