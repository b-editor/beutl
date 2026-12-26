extern alias CefWorker;

using CefWorker::Beutl.CefWorker.Hosting;

namespace Beutl.Html.Tests;

/// <summary>What the browser is started with that keeps a page off the network, besides the filter on its requests.</summary>
public class CefHostSwitchesTests
{
    [Test]
    public void No_host_name_resolves() =>
        Assert.That(CefHost.GetSwitches(), Does.Contain("host-resolver-rules=MAP * ~NOTFOUND"));

    [Test]
    public void What_needs_no_name_goes_to_a_proxy_that_nothing_listens_on_loopback_included()
    {
        string[] switches = CefHost.GetSwitches();

        Assert.That(switches, Does.Contain("proxy-server=socks5://127.0.0.1:1"));
        Assert.That(switches, Does.Contain("proxy-bypass-list=<-loopback>"));
        Assert.That(switches, Has.None.StartsWith("no-proxy-server"));
        Assert.That(switches, Has.None.StartsWith("proxy-auto-detect"));
    }

    [Test]
    public void On_Linux_Chromium_needs_no_display_server_and_no_zygote()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("These switches are only given on Linux.");
        }

        string[] switches = CefHost.GetSwitches();

        // Without the first Chromium does not start where there is no X server; without the second its processes are forked
        // from a zygote, which a .NET program cannot be.
        Assert.That(switches, Does.Contain("ozone-platform=headless"));
        Assert.That(switches, Does.Contain("no-zygote"));
        Assert.That(switches, Does.Contain("disable-gpu"));
    }

    [Test]
    public void On_Linux_with_the_sandbox_the_zygote_is_kept_and_nothing_else_changes()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("These switches are only given on Linux.");
        }

        string[] switches = CefHost.GetSwitches(sandbox: true);

        // Chromium builds its sandbox in the zygote, which the helper starts; everything else stays as without the sandbox.
        Assert.That(switches, Does.Not.Contain("no-zygote"));
        Assert.That(switches, Is.EquivalentTo(CefHost.GetSwitches().Where(s => s != "no-zygote")));
    }

    [Test]
    public void The_profile_folder_is_new_every_time_and_only_the_user_can_enter_it()
    {
        string first = CefHost.CreateProfileDirectory();
        string second = CefHost.CreateProfileDirectory();
        try
        {
            Assert.That(first, Is.Not.EqualTo(second));
            Assert.That(Path.GetFileName(first), Does.Match("^bc-[0-9a-f]{32}$"));
            Assert.That(Directory.Exists(first), Is.True);
            if (!OperatingSystem.IsWindows())
            {
                Assert.That(
                    File.GetUnixFileMode(first),
                    Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)
                );
            }
        }
        finally
        {
            Directory.Delete(first);
            Directory.Delete(second);
        }
    }
}
