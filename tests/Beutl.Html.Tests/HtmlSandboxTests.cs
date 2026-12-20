extern alias CefWorker;

using System.Diagnostics;
using CefWorker::Beutl.CefWorker.Hosting;

namespace Beutl.Html.Tests;

/// <summary>
/// Whether Chromium's sandbox runs the processes that draw a page. On Linux it is the zygote's user namespaces and a seccomp
/// filter, which only the processes of a page that the helper started have; the checks read them from /proc.
/// </summary>
[TestFixture]
[NonParallelizable]
public class HtmlSandboxTests
{
    [OneTimeSetUp]
    public void RequireCef() => CefTestEnvironment.RequireRenderer();

    [Test]
    public async Task On_Linux_the_processes_that_draw_a_page_run_in_the_sandbox()
    {
        RequireLinux();
        RequireNotRoot();
        Assert.That(File.Exists(LinuxSandbox.HelperPath), Is.True, "the helper is deployed with the worker");
        LinuxSandbox.Probe probe = LinuxSandbox.RunProbe(LinuxSandbox.HelperPath);
        if (!probe.Usable)
        {
            // The check below is of the sandbox itself, which a system that refuses its namespaces cannot run.
            Assert.Ignore($"This system does not let a program without privileges make the namespaces of Chromium's sandbox: {probe.Reason}");
        }

        using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        var client = new HtmlWorkerClient(process);
        await using HtmlPage page = await OpenPage(client);

        Beutl.FFmpegIpc.Protocol.Messages.HtmlWorkerInfoResponse info = await client.QueryAsync();
        Assert.That(info.SandboxEnabled, Is.True, info.SandboxNote);

        LinuxProcess worker = LinuxProcess.Read(process.ProcessId);
        LinuxProcess[] renderers = LinuxProcess.DescendantsOf(process.ProcessId, "--type=renderer");
        Assert.That(renderers, Is.Not.Empty, "a renderer process of the page");
        foreach (LinuxProcess renderer in renderers)
        {
            Assert.That(renderer.IsSandboxedFrom(worker), Is.True, renderer.Describe(worker));
        }

        // The zygote is the helper's: no .NET program is started for a process of the page.
        LinuxProcess[] zygotes = LinuxProcess.DescendantsOf(process.ProcessId, "--type=zygote");
        Assert.That(
            zygotes.Any(zygote => zygote.CommandLine.Contains(LinuxSandbox.HelperName, StringComparison.Ordinal)),
            Is.True,
            string.Join(Environment.NewLine, zygotes.Select(zygote => zygote.CommandLine)));
    }

    // The proof that the check above can fail: the same page in a worker that runs without the sandbox, which is what a worker
    // does that is not started through the helper.
    [Test]
    public async Task Without_the_sandbox_the_same_check_finds_the_renderers_unsandboxed()
    {
        RequireLinux();
        string? previous = Environment.GetEnvironmentVariable("BEUTL_CEF_SANDBOX");
        Environment.SetEnvironmentVariable("BEUTL_CEF_SANDBOX", "0");
        try
        {
            using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
            var client = new HtmlWorkerClient(process);
            await using HtmlPage page = await OpenPage(client);

            Beutl.FFmpegIpc.Protocol.Messages.HtmlWorkerInfoResponse info = await client.QueryAsync();
            Assert.That(info.SandboxEnabled, Is.False);
            Assert.That(info.SandboxNote, Is.EqualTo("BEUTL_CEF_SANDBOX=0"));

            LinuxProcess worker = LinuxProcess.Read(process.ProcessId);
            LinuxProcess[] renderers = LinuxProcess.DescendantsOf(process.ProcessId, "--type=renderer");
            Assert.That(renderers, Is.Not.Empty, "a renderer process of the page");
            foreach (LinuxProcess renderer in renderers)
            {
                Assert.That(renderer.IsSandboxedFrom(worker), Is.False, renderer.Describe(worker));
                // A container's own seccomp profile filters every process in it, the worker included: what the renderer lacks is a
                // filter of its own.
                Assert.That(renderer.Seccomp, Is.EqualTo(worker.Seccomp), "no filter of its own");
                Assert.That(renderer.SeccompFilters, Is.EqualTo(worker.SeccompFilters), "no filter of its own");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("BEUTL_CEF_SANDBOX", previous);
        }
    }

    [Test]
    public async Task On_Linux_the_worker_says_whether_the_sandbox_is_on_and_why_not()
    {
        RequireLinux();
        bool root = Environment.IsPrivilegedProcess;
        bool possible = !root && LinuxSandbox.RunProbe(LinuxSandbox.HelperPath).Usable;

        using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        Beutl.FFmpegIpc.Protocol.Messages.HtmlWorkerInfoResponse info = await new HtmlWorkerClient(process).QueryAsync();

        Assert.That(info.SandboxEnabled, Is.EqualTo(possible), info.SandboxNote);
        if (!possible)
        {
            Assert.That(info.SandboxNote, Does.Contain(root ? "root user" : "user namespaces"), "a missing sandbox is explained");
        }
    }

    // A page that is drawn and read back: how long a worker takes from nothing to the first frame, with the sandbox and without.
    [Test]
    [Explicit("Measures start-up; run it by name, on a quiet machine.")]
    public async Task Start_up_with_and_without_the_sandbox()
    {
        RequireLinux();
        RequireNotRoot();
        const int Runs = 5;
        var times = new Dictionary<string, List<double>> { ["sandbox"] = [], ["no sandbox"] = [] };
        string? previous = Environment.GetEnvironmentVariable("BEUTL_CEF_SANDBOX");
        try
        {
            for (int run = 0; run < Runs; run++)
            {
                foreach (string mode in times.Keys.ToArray())
                {
                    Environment.SetEnvironmentVariable("BEUTL_CEF_SANDBOX", mode == "sandbox" ? null : "0");
                    var clock = Stopwatch.StartNew();
                    using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
                    var client = new HtmlWorkerClient(process);
                    await using HtmlPage page = await OpenPage(client);
                    using HtmlPageFrame frame = await page.RenderAsync(0.5);
                    times[mode].Add(clock.Elapsed.TotalMilliseconds);
                    Beutl.FFmpegIpc.Protocol.Messages.HtmlWorkerInfoResponse info = await client.QueryAsync();
                    Assert.That(info.SandboxEnabled, Is.EqualTo(mode == "sandbox"), info.SandboxNote);
                }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("BEUTL_CEF_SANDBOX", previous);
        }

        foreach ((string mode, List<double> list) in times)
        {
            list.Sort();
            TestContext.Out.WriteLine($"{mode}: median {list[list.Count / 2]:0} ms over {Runs} starts (min {list[0]:0}, max {list[^1]:0})");
        }
    }

    // Chromium does not run its sandbox for the root user, and the worker does not ask for it there.
    private static void RequireNotRoot()
    {
        if (Environment.IsPrivilegedProcess)
        {
            Assert.Ignore("Chromium does not run its sandbox for the root user.");
        }
    }

    private static void RequireLinux()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("This checks the Linux sandbox.");
        }
    }

    private static Task<HtmlPage> OpenPage(HtmlWorkerClient client)
        => client.OpenPageAsync(new HtmlPageOptions
        {
            RootDirectory = CefTestEnvironment.PageFolder("seek-box"),
            Width = 320,
            Height = 180,
            ReadyTimeout = TimeSpan.FromSeconds(30),
            FrameTimeout = TimeSpan.FromSeconds(30),
        });

    /// <summary>What /proc says about a process: the filter on its system calls, its privileges and its namespaces.</summary>
    private sealed record LinuxProcess(
        int Pid, string CommandLine, string Seccomp, string SeccompFilters, string NoNewPrivs, string CapEff,
        string UserNamespace, string PidNamespace, string NetworkNamespace)
    {
        // Chromium's sandbox: a seccomp filter of its own on the process, no capabilities, privileges it can no longer gain, and a
        // user, a pid and a network namespace of its own.
        public bool IsSandboxedFrom(LinuxProcess worker)
            => Seccomp == "2" && NoNewPrivs == "1" && CapEff.All(c => c == '0') && HasMoreFiltersThan(worker)
                && UserNamespace != worker.UserNamespace && PidNamespace != worker.PidNamespace && NetworkNamespace != worker.NetworkNamespace;

        // The kernel counts the filters of a process from version 5.9 (a container's own profile is one of them).
        private bool HasMoreFiltersThan(LinuxProcess worker)
            => !int.TryParse(SeccompFilters, out int mine) || !int.TryParse(worker.SeccompFilters, out int theirs) || mine > theirs;

        public string Describe(LinuxProcess worker)
            => $"pid {Pid} ({CommandLine.Split(' ')[0]} {CommandLine.Split(' ').FirstOrDefault(a => a.StartsWith("--type="))}): " +
               $"Seccomp {Seccomp} ({SeccompFilters} filters), NoNewPrivs {NoNewPrivs}, CapEff {CapEff}, " +
               $"namespaces user {UserNamespace} pid {PidNamespace} net {NetworkNamespace}; " +
               $"the worker's: Seccomp {worker.Seccomp} ({worker.SeccompFilters} filters), user {worker.UserNamespace} pid {worker.PidNamespace} net {worker.NetworkNamespace}";

        public static LinuxProcess Read(int pid)
        {
            string Field(string name)
            {
                foreach (string line in File.ReadLines($"/proc/{pid}/status"))
                {
                    if (line.StartsWith(name + ":", StringComparison.Ordinal))
                    {
                        return line[(name.Length + 1)..].Trim();
                    }
                }

                return "";
            }

            string Namespace(string name) => new FileInfo($"/proc/{pid}/ns/{name}").LinkTarget ?? "";
            string commandLine = File.ReadAllText($"/proc/{pid}/cmdline").Replace('\0', ' ').Trim();
            return new LinuxProcess(
                pid, commandLine, Field("Seccomp"), Field("Seccomp_filters"), Field("NoNewPrivs"), Field("CapEff"),
                Namespace("user"), Namespace("pid"), Namespace("net"));
        }

        // The processes below one, at any depth (the renderers are the zygote's children, which are the worker's grandchildren).
        public static LinuxProcess[] DescendantsOf(int root, string commandLineContains)
        {
            var children = new Dictionary<int, List<int>>();
            foreach (string directory in Directory.GetDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(directory), out int pid))
                {
                    continue;
                }

                try
                {
                    string? line = File.ReadLines(Path.Combine(directory, "status")).FirstOrDefault(l => l.StartsWith("PPid:", StringComparison.Ordinal));
                    if (line is not null && int.TryParse(line[5..].Trim(), out int parent))
                    {
                        if (!children.TryGetValue(parent, out List<int>? list))
                        {
                            children[parent] = list = [];
                        }

                        list.Add(pid);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The process ended meanwhile.
                }
            }

            var found = new List<LinuxProcess>();
            var pending = new Stack<int>([root]);
            while (pending.Count > 0)
            {
                foreach (int child in children.GetValueOrDefault(pending.Pop(), []))
                {
                    pending.Push(child);
                    try
                    {
                        LinuxProcess process = Read(child);
                        if (process.CommandLine.Contains(commandLineContains, StringComparison.Ordinal))
                        {
                            found.Add(process);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }

            return [.. found];
        }
    }
}
