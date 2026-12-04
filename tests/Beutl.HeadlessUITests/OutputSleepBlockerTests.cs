using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reactive.Disposables;
using System.Reactive.Subjects;
using Beutl.Editor.Components.OutputTab;
using Beutl.Services.SleepPrevention;

namespace Beutl.HeadlessUITests;

[TestFixture, FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class OutputSleepBlockerTests : IDisposable
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_never = TimeSpan.FromHours(1);
    private static readonly ImmutableArray<OutputProfileItem> s_none = [];
    // The blocker only looks at whether there are any.
    private static readonly ImmutableArray<OutputProfileItem> s_one = [null!];
    private static readonly ImmutableArray<OutputProfileItem> s_two = [null!, null!];

    private readonly BehaviorSubject<ImmutableArray<OutputProfileItem>> _outputs = new(s_none);
    private readonly BlockingCollection<string> _calls = [];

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
        using OutputSleepBlocker blocker = Create(TimeSpan.FromMilliseconds(500));
        _outputs.OnNext(s_one);
        Assert.That(NextCall(), Is.EqualTo("acquire"));

        _outputs.OnNext(s_none);
        _outputs.OnNext(s_one);
        Assert.That(_calls.TryTake(out string? call, TimeSpan.FromSeconds(1)), Is.False, call);

        _outputs.OnNext(s_none);
        Assert.That(NextCall(), Is.EqualTo("release"));
    }

    [Test]
    public void The_delay_starts_over_with_each_output_that_ends()
    {
        using OutputSleepBlocker blocker = Create(TimeSpan.FromSeconds(2));
        _outputs.OnNext(s_one);
        Assert.That(NextCall(), Is.EqualTo("acquire"));
        _outputs.OnNext(s_none);
        Thread.Sleep(1500);

        _outputs.OnNext(s_one);
        _outputs.OnNext(s_none);
        Assert.That(_calls.TryTake(out string? call, TimeSpan.FromSeconds(1)), Is.False, call);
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
        OutputSleepBlocker blocker = Create(s_never);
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
        }, s_never);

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

    private OutputSleepBlocker Create(TimeSpan releaseDelay) => new(_outputs, () =>
    {
        _calls.Add("acquire");
        return Task.FromResult(Disposable.Create(() => _calls.Add("release")));
    }, releaseDelay);

    private string? NextCall() => _calls.TryTake(out string? call, s_timeout) ? call : null;

    private void AssertNoCall()
        => Assert.That(_calls.TryTake(out string? call, TimeSpan.FromMilliseconds(200)), Is.False, call);
}
