extern alias CefWorker;

using CefWorker::Beutl.CefWorker.Hosting;

namespace Beutl.Html.Tests;

/// <summary>When the worker runs Chromium's sandbox on Windows, and what it says when it does not. No CEF is needed.</summary>
public class WindowsSandboxDecisionTests
{
    [Test]
    public void It_runs_when_the_bootstrap_started_the_worker()
    {
        SandboxDecision decision = WindowsSandbox.Decide(hasSandboxInfo: true, turnedOff: false, disabledByHost: false);

        Assert.That(decision.Enabled, Is.True);
        Assert.That(decision.Note, Is.Null);
    }

    [Test]
    public void It_does_not_run_and_says_so_for_a_worker_that_was_started_from_its_own_executable()
    {
        SandboxDecision decision = WindowsSandbox.Decide(
            hasSandboxInfo: false,
            turnedOff: false,
            disabledByHost: false
        );

        Assert.That(decision.Enabled, Is.False);
        Assert.That(decision.Note, Does.Contain("bootstrap"));
        Assert.That(decision.Note, Does.Contain("without the sandbox"));
    }

    [TestCase(true, false, "BEUTL_CEF_SANDBOX=0")]
    [TestCase(false, true, "without the sandbox")]
    public void What_turns_it_off_is_obeyed_also_behind_the_bootstrap(bool turnedOff, bool disabledByHost, string note)
    {
        SandboxDecision decision = WindowsSandbox.Decide(hasSandboxInfo: true, turnedOff, disabledByHost);

        Assert.That(decision.Enabled, Is.False);
        Assert.That(decision.Note, Does.Contain(note));
    }
}
