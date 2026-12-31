using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reactive.Disposables;
using System.Reactive.Subjects;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.OutputTab;
using Beutl.Services.SleepPrevention;
using Beutl.Testing.Headless;
using Beutl.Views;
using Microsoft.Extensions.Time.Testing;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture, FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class OutputSleepBlockerTests : IDisposable
{
    private static readonly TimeSpan s_timeout = TestLimits.Hang;
    private static readonly TimeSpan s_releaseDelay = TimeSpan.FromSeconds(10);
    private static readonly ImmutableArray<IRunningOutput> s_none = [];
    // The blocker only looks at whether there are any.
    private static readonly ImmutableArray<IRunningOutput> s_one = [null!];
    private static readonly ImmutableArray<IRunningOutput> s_two = [null!, null!];

    private readonly BehaviorSubject<ImmutableArray<IRunningOutput>> _outputs = new(s_none);
    private readonly BlockingCollection<string> _calls = [];
    private readonly FakeTimeProvider _time = new();

    public void Dispose()
    {
        _outputs.Dispose();
        _calls.Dispose();
    }

    [Test]
    public void Sleep_is_blocked_once_while_any_output_runs()
    {
        using OutputSleepBlocker blocker = Create(TimeSpan.Zero);
        AssertNoCall();

        _outputs.OnNext(s_one);
        Assert.That(NextCall(), Is.EqualTo("acquire"));
        _outputs.OnNext(s_two);
        _outputs.OnNext(s_one);
        AssertNoCall();

        _outputs.OnNext(s_none);
        Assert.That(NextCall(), Is.EqualTo("release"));

        _outputs.OnNext(s_one);
        Assert.That(NextCall(), Is.EqualTo("acquire"));
    }

    [Test]
    public void Sleep_stays_blocked_between_the_profiles_of_a_run()
    {
        using OutputSleepBlocker blocker = Create(s_releaseDelay);
        _outputs.OnNext(s_one);
        Assert.That(NextCall(), Is.EqualTo("acquire"));

        _outputs.OnNext(s_none);
        _outputs.OnNext(s_one);
        _time.Advance(s_releaseDelay * 2);
        AssertNoCall();

        _outputs.OnNext(s_none);
        AssertNoCall();
        _time.Advance(s_releaseDelay);
        Assert.That(NextCall(), Is.EqualTo("release"));
    }

    [Test]
    public void The_delay_starts_over_with_each_output_that_ends()
    {
        using OutputSleepBlocker blocker = Create(s_releaseDelay);
        _outputs.OnNext(s_one);
        Assert.That(NextCall(), Is.EqualTo("acquire"));
        _outputs.OnNext(s_none);
        AssertNoCall();
        _time.Advance(s_releaseDelay * 0.8);

        _outputs.OnNext(s_one);
        _outputs.OnNext(s_none);
        _time.Advance(s_releaseDelay * 0.8);
        AssertNoCall();

        _time.Advance(s_releaseDelay * 0.2);
        Assert.That(NextCall(), Is.EqualTo("release"));
    }

    [Test]
    public void An_output_that_ends_before_the_system_has_answered_still_lets_go()
    {
        var answer = new TaskCompletionSource<IDisposable>();
        using var blocker = new OutputSleepBlocker(_outputs, () =>
        {
            _calls.Add("acquire");
            return answer.Task;
        }, TimeSpan.Zero);

        _outputs.OnNext(s_one);
        Assert.That(NextCall(), Is.EqualTo("acquire"));
        _outputs.OnNext(s_none);
        answer.SetResult(Disposable.Create(() => _calls.Add("release")));

        Assert.That(NextCall(), Is.EqualTo("release"));
    }

    [Test]
    public void Disposing_lets_go_at_once()
    {
        OutputSleepBlocker blocker = Create(s_releaseDelay);
        _outputs.OnNext(s_one);
        Assert.That(NextCall(), Is.EqualTo("acquire"));

        blocker.Dispose();
        Assert.That(NextCall(), Is.EqualTo("release"));

        _outputs.OnNext(s_one);
        AssertNoCall();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_system_that_refuses_does_not_reach_the_output_and_is_asked_again(bool throwsAtOnce)
    {
        using var blocker = new OutputSleepBlocker(_outputs, () =>
        {
            _calls.Add("acquire");
            var refused = new InvalidOperationException("refused");
            return throwsAtOnce ? throw refused : Task.FromException<IDisposable>(refused);
        }, s_releaseDelay, _time);

        for (int i = 0; i < 2; i++)
        {
            Assert.DoesNotThrow(() => _outputs.OnNext(s_one));
            Assert.That(NextCall(), Is.EqualTo("acquire"));
            await blocker.WaitForWorkerAsync().WaitAsync(s_timeout);
            Assert.DoesNotThrow(() => _outputs.OnNext(s_none));
            await blocker.WaitForWorkerAsync().WaitAsync(s_timeout);
            Assert.That(_calls, Is.Empty);
        }
    }

    // Another computer that is away can stay away for days.
    [AvaloniaTest]
    public async Task An_output_that_waits_for_another_computer_lets_the_system_sleep()
    {
        var output = new Output();
        ReactivePropertySlim<OutputProgress> progress = output.Reported;
        var counts = new List<int>();
        using IDisposable subscription = MainWindows.FindAtWork(_outputs).Subscribe(running => counts.Add(running.Length));

        _outputs.OnNext([output]);
        await HeadlessTestHelpers.WaitUntilAsync(() => counts is [.., 1]);
        progress.Value = new OutputProgress(OutputStage.Running, 0.2, null, new OutputStepProgress(OutputStep.Exporting) { IsCutOff = true });
        Assert.That(counts[^1], Is.Zero);
        progress.Value = new OutputProgress(OutputStage.Running, 0.3, null, new OutputStepProgress(OutputStep.Exporting));
        Assert.That(counts[^1], Is.EqualTo(1));
        _outputs.OnNext(s_none);
        await HeadlessTestHelpers.WaitUntilAsync(() => counts is [.., 0]);
    }

    private OutputSleepBlocker Create(TimeSpan releaseDelay) => new(_outputs, () =>
    {
        _calls.Add("acquire");
        return Task.FromResult(Disposable.Create(() => _calls.Add("release")));
    }, releaseDelay, _time);

    private string? NextCall() => _calls.TryTake(out string? call, s_timeout) ? call : null;

    private void AssertNoCall()
        => Assert.That(_calls.TryTake(out string? call, TimeSpan.FromMilliseconds(200)), Is.False, call);

    private sealed class Output : IRunningOutput
    {
        public ReactivePropertySlim<OutputProgress> Reported { get; } = new(new OutputProgress(OutputStage.Running, 0.2));

        public string Name => "trip.mp4";

        public string Title => Name;

        public string? DestinationFile => null;

        public bool IsByAgent => false;

        public Guid? AgentThreadId => null;

        public IReadOnlyReactiveProperty<OutputProgress> Progress => Reported;

        public void Stop()
        {
        }

        public void StopWithItsQueue()
        {
        }
    }
}
