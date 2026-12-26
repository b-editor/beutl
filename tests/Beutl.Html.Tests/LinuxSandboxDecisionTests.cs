extern alias CefWorker;

using CefWorker::Beutl.CefWorker.Hosting;

namespace Beutl.Html.Tests;

/// <summary>When the worker runs Chromium's sandbox on Linux, and what it says when it does not. No CEF is needed.</summary>
public class LinuxSandboxDecisionTests
{
    private static readonly LinuxSandbox.Probe s_usable = new(true, null);

    [Test]
    public void It_runs_when_the_helper_is_there_and_the_system_gives_the_namespaces()
    {
        string helper = CreateHelper();
        try
        {
            SandboxDecision decision = LinuxSandbox.Decide(
                helper,
                _ => s_usable,
                turnedOff: false,
                disabledByHost: false,
                root: false
            );

            Assert.That(decision.Enabled, Is.True);
            Assert.That(decision.Note, Is.Null);
        }
        finally
        {
            File.Delete(helper);
        }
    }

    [Test]
    public void It_does_not_run_and_says_why_where_the_system_refuses_the_namespaces()
    {
        string helper = CreateHelper();
        try
        {
            SandboxDecision decision = LinuxSandbox.Decide(
                helper,
                _ => new LinuxSandbox.Probe(false, "creating a user namespace: Operation not permitted\n"),
                turnedOff: false,
                disabledByHost: false,
                root: false
            );

            Assert.That(decision.Enabled, Is.False);
            Assert.That(decision.Note, Does.Contain("user namespaces"));
            Assert.That(
                decision.Note,
                Does.Contain("creating a user namespace: Operation not permitted"),
                "the system's own reason"
            );
            Assert.That(decision.Note, Does.Contain("without it"));
        }
        finally
        {
            File.Delete(helper);
        }
    }

    [Test]
    public void It_does_not_run_and_says_so_without_the_helper_and_does_not_ask_the_system()
    {
        string missing = Path.Combine(Path.GetTempPath(), "bt-no-helper-" + Guid.NewGuid().ToString("N"));
        bool asked = false;

        SandboxDecision decision = LinuxSandbox.Decide(
            missing,
            _ =>
            {
                asked = true;
                return s_usable;
            },
            turnedOff: false,
            disabledByHost: false,
            root: false
        );

        Assert.That(decision.Enabled, Is.False);
        Assert.That(decision.Note, Does.Contain(LinuxSandbox.HelperName));
        Assert.That(asked, Is.False);
    }

    // Chromium stops at start-up when the root user asks for its sandbox, so that must never be asked for.
    [TestCase(true, false, false, "BEUTL_CEF_SANDBOX=0")]
    [TestCase(false, true, false, "without the sandbox")]
    [TestCase(false, false, true, "root user")]
    public void What_turns_it_off_is_obeyed_before_the_system_is_asked(
        bool turnedOff,
        bool disabledByHost,
        bool root,
        string note
    )
    {
        string helper = CreateHelper();
        bool asked = false;
        try
        {
            SandboxDecision decision = LinuxSandbox.Decide(
                helper,
                _ =>
                {
                    asked = true;
                    return s_usable;
                },
                turnedOff,
                disabledByHost,
                root
            );

            Assert.That(decision.Enabled, Is.False);
            Assert.That(decision.Note, Does.Contain(note));
            Assert.That(asked, Is.False);
        }
        finally
        {
            File.Delete(helper);
        }
    }

    // The decision only looks for the file.
    private static string CreateHelper()
    {
        string path = Path.Combine(Path.GetTempPath(), "bt-helper-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(path, [0]);
        return path;
    }
}
