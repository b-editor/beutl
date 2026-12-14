using Beutl.PackageTools.UI;

namespace Beutl.UnitTests.PackageTools;

public sealed class RelaunchModeTests
{
    [Test]
    public void TryRun_returns_false_without_relaunch_flag()
    {
        bool started = false;
        bool handled = RelaunchMode.TryRun(["--restart"], _ => true, () => started = true);

        Assert.Multiple(() =>
        {
            Assert.That(handled, Is.False);
            Assert.That(started, Is.False);
        });
    }

    [Test]
    public void TryRun_waits_for_pid_and_starts_beutl()
    {
        int? waitedPid = null;
        bool started = false;

        bool handled = RelaunchMode.TryRun(
            ["--relaunch", "--wait-pid", "4242"],
            pid =>
            {
                waitedPid = pid;
                return true;
            },
            () => started = true);

        Assert.Multiple(() =>
        {
            Assert.That(handled, Is.True);
            Assert.That(waitedPid, Is.EqualTo(4242));
            Assert.That(started, Is.True);
        });
    }

    [Test]
    public void TryRun_does_not_start_beutl_when_wait_times_out()
    {
        bool started = false;

        bool handled = RelaunchMode.TryRun(
            ["--relaunch", "--wait-pid", "4242"],
            _ => false,
            () => started = true);

        Assert.Multiple(() =>
        {
            Assert.That(handled, Is.True);
            Assert.That(started, Is.False);
        });
    }

    [Test]
    public void TryRun_starts_beutl_immediately_without_wait_pid()
    {
        bool waited = false;
        bool started = false;

        bool handled = RelaunchMode.TryRun(
            ["--relaunch"],
            _ =>
            {
                waited = true;
                return true;
            },
            () => started = true);

        Assert.Multiple(() =>
        {
            Assert.That(handled, Is.True);
            Assert.That(waited, Is.False);
            Assert.That(started, Is.True);
        });
    }
}
