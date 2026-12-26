using System.Runtime.CompilerServices;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class RunningOutputsExitPromptTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);
    private MainViewModel _viewModel = null!;
    private ClassicDesktopStyleApplicationLifetime _lifetime = null!;
    private OutputProfileItem _output = null!;
    private Task _execution = null!;
    private Func<Task<FAContentDialogResult>> _answer = null!;
    private int _questions;
    private int _accepted;

    private async Task StartAsync()
    {
        await TestReset.ResetShellAsync();
        _questions = _accepted = 0;
        _viewModel = new MainViewModel(
            TestShell.MainViewModel.AppServices,
            TestShell.MainViewModel.SessionId,
            static _ => { }
        );
        _viewModel.ExitPrompt.ConfirmAsync = (_, _) =>
        {
            _questions++;
            return _answer();
        };
        _lifetime = new ClassicDesktopStyleApplicationLifetime();
        _viewModel.RegisterExitHandler(_lifetime);
        // Refused here, as an exit that goes through would end the dispatcher all tests share.
        _lifetime.ShutdownRequested += (_, e) =>
        {
            if (!e.Cancel)
                _accepted++;
            e.Cancel = true;
        };

        var scene = new Scene { Uri = new Uri("file:///intro.scene") };
        var context = new Mock<IOutputContext>();
        context.Setup(c => c.Object).Returns(scene);
        context.Setup(c => c.Name).Returns(new ReactivePropertySlim<string>("Default"));
        context
            .Setup(c => c.RunAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(token => Task.Delay(Timeout.Infinite, token));
        _output = new OutputProfileItem(
            context.Object,
            Mock.Of<IEditorContext>(),
            _viewModel.EditorService.ActiveWorkspace.Value
        );
        Assert.That(_output.TryStart(out Task? execution), Is.True);
        _execution = execution!;
    }

    private async Task EndAsync()
    {
        _output.Cancel();
        // Not Assert.ThatAsync or Throws, which would block the thread the export ends on.
        await _execution
            .WaitAsync(s_timeout)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        _viewModel.Dispose();
        await _viewModel.WaitForDisposalAsync();
        _viewModel.CompleteShutdown();
        _lifetime.Dispose();
    }

    [AvaloniaTest]
    public async Task Exit_asks_and_goes_on_only_when_the_user_agrees()
    {
        await StartAsync();
        try
        {
            _answer = () => Task.FromResult(FAContentDialogResult.None);
            _viewModel.RequestExit(_lifetime);
            await _viewModel.WaitForShutdownRequestAsync().WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(_questions, Is.EqualTo(1));
                Assert.That(_accepted, Is.Zero);
                Assert.That(_execution.IsCompleted, Is.False, "The export goes on.");
                Assert.That(_viewModel.EditorService.RunningOutputs.Value, Is.EqualTo(new[] { _output }));
            });

            _answer = () => Task.FromResult(FAContentDialogResult.Primary);
            _viewModel.RequestExit(_lifetime);
            await HeadlessTestHelpers.WaitUntilAsync(() => _accepted > 0, s_timeout, pump: false);

            Assert.That(_questions, Is.EqualTo(2));
            Assert.That(_execution.IsCanceled, Is.True, "The export has stopped before Beutl exits.");
        }
        finally
        {
            await EndAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_restart_and_an_update_ask_too()
    {
        await StartAsync();
        try
        {
            _answer = () => Task.FromResult(FAContentDialogResult.None);
            bool installed = false;

            Assert.That(await _viewModel.RestartAsync().WaitAsync(s_timeout), Is.False);
            Assert.That(
                await _viewModel.TryDisposeForUpdateAsync(() => installed = true).WaitAsync(s_timeout),
                Is.False
            );

            Assert.Multiple(() =>
            {
                Assert.That(_questions, Is.EqualTo(2));
                Assert.That(_viewModel.IsRestartRequested, Is.False);
                Assert.That(installed, Is.False);
                Assert.That(_viewModel.ExitPrompt.WasDeclined, Is.True);
                Assert.That(_execution.IsCompleted, Is.False);
            });
        }
        finally
        {
            await EndAsync();
        }
    }

    [AvaloniaTest]
    [Platform(Exclude = "MacOSX", Reason = "There the request says itself whether it is the system's.")]
    public async Task A_shutdown_of_the_system_stops_the_outputs_without_asking()
    {
        await StartAsync();
        try
        {
            // Not through RequestExit, as the platform raises it.
            _lifetime.TryShutdown();
            await HeadlessTestHelpers.WaitUntilAsync(() => _accepted > 0, s_timeout, pump: false);

            Assert.That(_questions, Is.Zero);
            Assert.That(_execution.IsCanceled, Is.True);
        }
        finally
        {
            await EndAsync();
        }
    }

    [AvaloniaTest]
    [Platform(Exclude = "MacOSX", Reason = "There the request says itself whether it is the system's.")]
    public async Task A_shutdown_of_the_system_does_not_wait_for_an_answer()
    {
        await StartAsync();
        try
        {
            var asked = new TaskCompletionSource();
            _answer = () =>
            {
                asked.SetResult();
                return new TaskCompletionSource<FAContentDialogResult>().Task;
            };
            _viewModel.RequestExit(_lifetime);
            await asked.Task.WaitAsync(s_timeout);

            _lifetime.TryShutdown();
            await HeadlessTestHelpers.WaitUntilAsync(() => _accepted > 0, s_timeout, pump: false);

            Assert.That(_questions, Is.EqualTo(1));
            Assert.That(_execution.IsCanceled, Is.True);
        }
        finally
        {
            await EndAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_forced_exit_does_not_wait_for_an_answer()
    {
        await StartAsync();
        try
        {
            _answer = () => new TaskCompletionSource<FAContentDialogResult>().Task;
            Task<bool> close = _viewModel.TryDisposeForWindowCloseAsync();
            Assert.That(_questions, Is.EqualTo(1));

            _viewModel.Dispose();

            Assert.That(await close.WaitAsync(s_timeout), Is.True);
            Assert.That(_execution.IsCanceled, Is.True);
        }
        finally
        {
            await EndAsync();
        }
    }

    // Reads an internal member of Avalonia, which an update can take away.
    [Test]
    public void The_request_tells_whether_it_is_the_systems()
    {
        var e = new ShutdownRequestedEventArgs();
        Assert.That(MainViewModel.GetIsOSShutdown(e), Is.False);

        SetIsOSShutdown(e, true);
        Assert.That(MainViewModel.GetIsOSShutdown(e), Is.True);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_IsOSShutdown")]
    private static extern void SetIsOSShutdown(ShutdownRequestedEventArgs e, bool value);
}
