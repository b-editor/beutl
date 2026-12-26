using System.IO.Pipes;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.Transport;
using Microsoft.Extensions.Logging;

namespace Beutl.Html.Tests;

public class HtmlWorkerProcessTests
{
    private static string Exe(string stem) => stem + (OperatingSystem.IsWindows() ? ".exe" : "");

    private static HashSet<string> Deployment(string folder)
    {
        string stem = Path.Combine(folder, "Beutl.CefWorker");
        return [Exe(stem), stem + ".dll", stem + ".runtimeconfig.json", stem + ".deps.json"];
    }

    [Test]
    public void The_worker_is_found_in_its_own_folder_first()
    {
        string root = Path.Combine(Path.GetTempPath(), "app");
        var files = new HashSet<string>(Deployment(Path.Combine(root, "CefWorker")));
        files.UnionWith(Deployment(root));

        string? found = HtmlWorkerProcess.ResolveWorkerExecutable(root, files.Contains);

        Assert.That(found, Is.EqualTo(Exe(Path.Combine(root, "CefWorker", "Beutl.CefWorker"))));
    }

    [Test]
    public void A_flat_deployment_next_to_the_application_is_found()
    {
        string root = Path.Combine(Path.GetTempPath(), "app");

        string? found = HtmlWorkerProcess.ResolveWorkerExecutable(root, Deployment(root).Contains);

        Assert.That(found, Is.EqualTo(Exe(Path.Combine(root, "Beutl.CefWorker"))));
    }

    [TestCase(".dll")]
    [TestCase(".runtimeconfig.json")]
    [TestCase(".deps.json")]
    [TestCase("exe")]
    public void A_deployment_that_lacks_a_part_is_not_launchable(string missing)
    {
        string root = Path.Combine(Path.GetTempPath(), "app");
        HashSet<string> files = Deployment(root);
        string stem = Path.Combine(root, "Beutl.CefWorker");
        files.Remove(missing == "exe" ? Exe(stem) : stem + missing);

        Assert.That(HtmlWorkerProcess.ResolveWorkerExecutable(root, files.Contains), Is.Null);
    }

    [Test]
    public void Nothing_is_found_where_nothing_is_deployed() =>
        Assert.That(HtmlWorkerProcess.ResolveWorkerExecutable(Path.GetTempPath(), _ => false), Is.Null);

    [Test]
    public async Task Starting_without_cef_says_that_it_is_not_installed()
    {
        using var process = new HtmlWorkerProcess(() => null, AppContext.BaseDirectory);

        await Assert.ThrowsAsync<HtmlRuntimeMissingException>(() => process.EnsureStartedAsync());
        // Not being installed is not a failure to start, so there is no waiting before the next try.
        await Assert.ThrowsAsync<HtmlRuntimeMissingException>(() => process.EnsureStartedAsync());
        Assert.That(process.IsRunning, Is.False);
    }

    private static string MakeFolder()
    {
        string folder = Path.Combine(Path.GetTempPath(), "bt-link-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        return folder;
    }

    [Test]
    public void Each_deployed_worker_gets_a_launcher_link_of_its_own_and_keeps_it()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("The launcher link is only made on macOS.");
        }

        string cef = MakeFolder();
        string apps = MakeFolder();
        try
        {
            string first = Path.Combine(apps, "first", "Beutl.CefWorker");
            string second = Path.Combine(apps, "second", "Beutl.CefWorker");
            foreach (string worker in new[] { first, second })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(worker)!);
                File.WriteAllText(worker, "x");
            }

            Assert.That(HtmlWorkerProcess.TryLinkLauncher(cef, first, out string firstLink), Is.True);
            Assert.That(HtmlWorkerProcess.TryLinkLauncher(cef, second, out string secondLink), Is.True);

            Assert.That(secondLink, Is.Not.EqualTo(firstLink), "two workers took the same link");
            Assert.That(Path.GetDirectoryName(firstLink), Is.EqualTo(cef), "the link is inside the CEF folder");
            Assert.That(
                new FileInfo(firstLink).LinkTarget,
                Is.EqualTo(first),
                "the second worker took over the first one's link"
            );
            Assert.That(new FileInfo(secondLink).LinkTarget, Is.EqualTo(second));

            Assert.That(HtmlWorkerProcess.TryLinkLauncher(cef, first, out string again), Is.True);
            Assert.That(again, Is.EqualTo(firstLink), "the same worker gets the same link");
        }
        finally
        {
            Directory.Delete(cef, recursive: true);
            Directory.Delete(apps, recursive: true);
        }
    }

    [Test]
    public void A_launcher_link_whose_worker_is_gone_is_removed_and_the_others_are_left()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("The launcher link is only made on macOS.");
        }

        string cef = MakeFolder();
        string apps = MakeFolder();
        try
        {
            string gone = Path.Combine(apps, "gone", "Beutl.CefWorker");
            string kept = Path.Combine(apps, "kept", "Beutl.CefWorker");
            string current = Path.Combine(apps, "current", "Beutl.CefWorker");
            foreach (string worker in new[] { gone, kept, current })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(worker)!);
                File.WriteAllText(worker, "x");
            }

            string unrelated = Path.Combine(cef, "Beutl.CefWorker.notes.txt");
            File.WriteAllText(unrelated, "not a link");
            Assert.That(HtmlWorkerProcess.TryLinkLauncher(cef, gone, out string goneLink), Is.True);
            Assert.That(HtmlWorkerProcess.TryLinkLauncher(cef, kept, out string keptLink), Is.True);
            File.Delete(gone);

            Assert.That(HtmlWorkerProcess.TryLinkLauncher(cef, current, out string currentLink), Is.True);

            Assert.That(new FileInfo(goneLink).LinkTarget, Is.Null, "the link of a worker that is gone was left");
            Assert.That(File.Exists(goneLink), Is.False);
            Assert.That(
                new FileInfo(keptLink).LinkTarget,
                Is.EqualTo(kept),
                "the link of a worker that is there was taken away"
            );
            Assert.That(new FileInfo(currentLink).LinkTarget, Is.EqualTo(current));
            Assert.That(File.ReadAllText(unrelated), Is.EqualTo("not a link"), "a file that is not a link was touched");
        }
        finally
        {
            Directory.Delete(cef, recursive: true);
            Directory.Delete(apps, recursive: true);
        }
    }

    // ---- Windows: the bootstrap that the worker is started through. The deploy is file work, so it runs anywhere. ----

    private static string MakeCefWithBootstrap()
    {
        string cef = MakeFolder();
        Directory.CreateDirectory(Path.Combine(cef, "Release"));
        File.WriteAllText(Path.Combine(cef, "Release", "bootstrapc.exe"), "bootstrap");
        return cef;
    }

    private static string MakeHostLibrary(string folder, string content)
    {
        string path = Path.Combine(folder, "Beutl.CefWorker.Host.dll");
        File.WriteAllText(path, content);
        return path;
    }

    [Test]
    public void The_bootstrap_and_the_hosts_dll_are_copied_into_the_cef_folder_under_one_name_without_a_dot()
    {
        string cef = MakeCefWithBootstrap();
        string app = MakeFolder();
        try
        {
            Assert.That(
                HtmlWorkerProcess.TryDeployBootstrap(cef, MakeHostLibrary(app, "host dll"), out string host),
                Is.True
            );

            string release = Path.Combine(cef, "Release");
            string stem = Path.GetFileNameWithoutExtension(host);
            Assert.That(Path.GetDirectoryName(host), Is.EqualTo(release), "next to chrome_elf.dll");
            Assert.That(
                stem,
                Does.Match("^BeutlCefHost-[0-9a-f]{12}$"),
                "no dot, which the bootstrap cuts the module's name at"
            );
            Assert.That(File.ReadAllText(host), Is.EqualTo("bootstrap"));
            Assert.That(
                File.ReadAllText(Path.Combine(release, stem + ".dll")),
                Is.EqualTo("host dll"),
                "the DLL has the executable's name"
            );
            Assert.That(
                Directory.GetFiles(release, "*.tmp"),
                Is.Empty,
                "what was written beside the file was moved or removed"
            );
        }
        finally
        {
            Directory.Delete(cef, recursive: true);
            Directory.Delete(app, recursive: true);
        }
    }

    [Test]
    public void A_deployed_bootstrap_is_used_again_and_another_version_of_the_dll_gets_a_name_of_its_own()
    {
        string cef = MakeCefWithBootstrap();
        string app = MakeFolder();
        try
        {
            string library = MakeHostLibrary(app, "version 1");
            Assert.That(HtmlWorkerProcess.TryDeployBootstrap(cef, library, out string first), Is.True);
            Assert.That(HtmlWorkerProcess.TryDeployBootstrap(cef, library, out string again), Is.True);
            Assert.That(again, Is.EqualTo(first), "the same DLL gets the same copy");

            MakeHostLibrary(app, "version 2");
            Assert.That(HtmlWorkerProcess.TryDeployBootstrap(cef, library, out string second), Is.True);

            Assert.That(second, Is.Not.EqualTo(first), "a new version took over the old one's name");
            Assert.That(File.Exists(first), Is.True, "a copy that was wanted a moment ago was taken away");
            Assert.That(File.ReadAllText(Path.ChangeExtension(first, ".dll")), Is.EqualTo("version 1"));
            Assert.That(File.ReadAllText(Path.ChangeExtension(second, ".dll")), Is.EqualTo("version 2"));
        }
        finally
        {
            Directory.Delete(cef, recursive: true);
            Directory.Delete(app, recursive: true);
        }
    }

    [Test]
    public void Copies_that_nothing_has_asked_for_in_a_while_are_removed_and_the_other_files_are_left()
    {
        string cef = MakeCefWithBootstrap();
        string app = MakeFolder();
        try
        {
            string release = Path.Combine(cef, "Release");
            Assert.That(
                HtmlWorkerProcess.TryDeployBootstrap(cef, MakeHostLibrary(app, "version 1"), out string old),
                Is.True
            );
            Assert.That(
                HtmlWorkerProcess.TryDeployBootstrap(cef, MakeHostLibrary(app, "version 2"), out string recent),
                Is.True
            );
            string unrelated = Path.Combine(release, "BeutlCefHost-notes.txt");
            File.WriteAllText(unrelated, "not a copy");
            foreach (string path in new[] { old, Path.ChangeExtension(old, ".dll"), unrelated })
            {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
            }

            Assert.That(
                HtmlWorkerProcess.TryDeployBootstrap(cef, MakeHostLibrary(app, "version 3"), out string current),
                Is.True
            );

            Assert.That(File.Exists(old), Is.False, "an old copy was left");
            Assert.That(File.Exists(Path.ChangeExtension(old, ".dll")), Is.False);
            Assert.That(File.Exists(recent), Is.True, "a copy that was wanted a moment ago was taken away");
            Assert.That(File.Exists(current), Is.True);
            Assert.That(File.ReadAllText(unrelated), Is.EqualTo("not a copy"), "a file that is not a copy was touched");
            Assert.That(File.Exists(Path.Combine(release, "bootstrapc.exe")), Is.True);
        }
        finally
        {
            Directory.Delete(cef, recursive: true);
            Directory.Delete(app, recursive: true);
        }
    }

    [Test]
    public void Nothing_is_deployed_without_the_bootstrap_or_without_the_dll()
    {
        string cef = MakeFolder();
        string app = MakeFolder();
        try
        {
            string library = MakeHostLibrary(app, "host dll");
            Assert.That(
                HtmlWorkerProcess.TryDeployBootstrap(cef, library, out _),
                Is.False,
                "there is no bootstrap in the CEF folder"
            );

            string withBootstrap = MakeCefWithBootstrap();
            try
            {
                Assert.That(
                    HtmlWorkerProcess.TryDeployBootstrap(withBootstrap, Path.Combine(app, "missing.dll"), out _),
                    Is.False
                );
                Assert.That(
                    Directory.GetFiles(Path.Combine(withBootstrap, "Release")),
                    Has.Length.EqualTo(1),
                    "something was left behind"
                );
            }
            finally
            {
                Directory.Delete(withBootstrap, recursive: true);
            }
        }
        finally
        {
            Directory.Delete(cef, recursive: true);
            Directory.Delete(app, recursive: true);
        }
    }

    [Test]
    public void A_copy_that_a_running_worker_holds_is_no_obstacle_to_the_next_one()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("Only Windows keeps a running executable from being replaced.");
        }

        string cef = MakeCefWithBootstrap();
        string app = MakeFolder();
        try
        {
            string library = MakeHostLibrary(app, "host dll");
            Assert.That(HtmlWorkerProcess.TryDeployBootstrap(cef, library, out string host), Is.True);

            // A process that runs a file holds it open for reading, with sharing that lets nothing write or delete it.
            using var executable = new FileStream(host, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var dll = new FileStream(
                Path.ChangeExtension(host, ".dll"),
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read
            );

            Assert.That(
                HtmlWorkerProcess.TryDeployBootstrap(cef, library, out string again),
                Is.True,
                "a second editor could not start its worker"
            );
            Assert.That(again, Is.EqualTo(host));

            // A copy of another version that is old and in use is left, and does not fail the deploy of this one.
            File.SetLastWriteTimeUtc(host, DateTime.UtcNow.AddHours(-1));
            File.SetLastWriteTimeUtc(Path.ChangeExtension(host, ".dll"), DateTime.UtcNow.AddHours(-1));
            MakeHostLibrary(app, "another version");
            Assert.That(HtmlWorkerProcess.TryDeployBootstrap(cef, library, out string other), Is.True);
            Assert.That(other, Is.Not.EqualTo(host));
            Assert.That(File.Exists(host), Is.True, "a copy that is running was removed");
        }
        finally
        {
            Directory.Delete(cef, recursive: true);
            Directory.Delete(app, recursive: true);
        }
    }

    private static (NamedPipeServerStream Host, NamedPipeClientStream Worker) ConnectPair()
    {
        string name = "bt-html-test-" + Guid.NewGuid().ToString("N")[..8];
        var server = new NamedPipeServerStream(
            name,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous
        );
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        Task accepted = server.WaitForConnectionAsync();
        client.Connect(TimeSpan.FromSeconds(5));
        accepted.GetAwaiter().GetResult();
        return (server, client);
    }

    [Test]
    public async Task The_page_of_an_open_that_nobody_waits_for_any_more_is_closed_in_the_worker()
    {
        // The answer to a cancelled open arrives with the id of a page that the caller will never see.
        (NamedPipeServerStream hostPipe, NamedPipeClientStream workerPipe) = ConnectPair();
        using var host = new IpcConnection(hostPipe);
        using var worker = new IpcConnection(workerPipe);
        host.StartMultiplexedReceive();
        using var process = new HtmlWorkerProcess(() => null, AppContext.BaseDirectory);
        var closed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.AbandonedPageClosed += closed.SetResult;

        process.OnDroppedResponse(
            host,
            IpcMessage.Create(5, MessageType.OpenHtmlPageResult, new HtmlOpenPageResponse { PageId = 7 })
        );

        IpcMessage? request = await worker.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(request, Is.Not.Null);
        Assert.That(request!.Type, Is.EqualTo(MessageType.CloseHtmlPage));
        Assert.That(request.GetPayload<HtmlClosePageRequest>()!.PageId, Is.EqualTo(7));
        await worker.SendAsync(IpcMessage.CreateSimple(request.Id, MessageType.CloseHtmlPageResult));
        Assert.That(await closed.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(7));
    }

    [Test]
    public async Task An_answer_that_names_no_page_closes_nothing()
    {
        (NamedPipeServerStream hostPipe, NamedPipeClientStream workerPipe) = ConnectPair();
        using var host = new IpcConnection(hostPipe);
        using var worker = new IpcConnection(workerPipe);
        host.StartMultiplexedReceive();
        using var process = new HtmlWorkerProcess(() => null, AppContext.BaseDirectory);

        process.OnDroppedResponse(host, IpcMessage.CreateError(5, "The page could not be loaded."));
        process.OnDroppedResponse(
            host,
            IpcMessage.Create(6, MessageType.RenderHtmlFrameResult, new HtmlRenderFrameResponse { PageId = 3 })
        );
        process.OnDroppedResponse(
            host,
            IpcMessage.Create(7, MessageType.OpenHtmlPageResult, new HtmlOpenPageResponse { PageId = 0 })
        );

        await Assert.ThrowsAsync<TimeoutException>(() =>
            worker.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromMilliseconds(400))
        );
    }

    [TestCase("[cef:Information] CEF started", LogLevel.Information, "CEF started")]
    [TestCase("[cef:Warning] a\\nb\\\\c", LogLevel.Warning, "a\nb\\c")]
    [TestCase("[cef:Error] failed", LogLevel.Error, "failed")]
    public void A_line_of_the_worker_log_is_read_back_as_the_event_it_was(string line, LogLevel level, string message)
    {
        Assert.That(HtmlWorkerLogPump.TryParse(line, out LogLevel parsedLevel, out string parsedMessage), Is.True);
        Assert.That(parsedLevel, Is.EqualTo(level));
        Assert.That(parsedMessage, Is.EqualTo(message));
    }

    [Test]
    public void Output_that_is_not_the_worker_log_is_passed_through() =>
        Assert.That(
            HtmlWorkerLogPump.TryParse("[1219/153825.125023:WARNING:cef/x.cc:83] something", out _, out _),
            Is.False
        );
}
