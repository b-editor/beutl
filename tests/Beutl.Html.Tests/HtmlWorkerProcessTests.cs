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
    public void Nothing_is_found_where_nothing_is_deployed()
        => Assert.That(HtmlWorkerProcess.ResolveWorkerExecutable(Path.GetTempPath(), _ => false), Is.Null);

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
            Assert.That(new FileInfo(firstLink).LinkTarget, Is.EqualTo(first), "the second worker took over the first one's link");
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
            Assert.That(new FileInfo(keptLink).LinkTarget, Is.EqualTo(kept), "the link of a worker that is there was taken away");
            Assert.That(new FileInfo(currentLink).LinkTarget, Is.EqualTo(current));
            Assert.That(File.ReadAllText(unrelated), Is.EqualTo("not a link"), "a file that is not a link was touched");
        }
        finally
        {
            Directory.Delete(cef, recursive: true);
            Directory.Delete(apps, recursive: true);
        }
    }

    private static (NamedPipeServerStream Host, NamedPipeClientStream Worker) ConnectPair()
    {
        string name = "bt-html-test-" + Guid.NewGuid().ToString("N")[..8];
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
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

        process.OnDroppedResponse(host, IpcMessage.Create(5, MessageType.OpenHtmlPageResult, new HtmlOpenPageResponse { PageId = 7 }));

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
        process.OnDroppedResponse(host, IpcMessage.Create(6, MessageType.RenderHtmlFrameResult, new HtmlRenderFrameResponse { PageId = 3 }));
        process.OnDroppedResponse(host, IpcMessage.Create(7, MessageType.OpenHtmlPageResult, new HtmlOpenPageResponse { PageId = 0 }));

        await Assert.ThrowsAsync<TimeoutException>(() => worker.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromMilliseconds(400)));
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
    public void Output_that_is_not_the_worker_log_is_passed_through()
        => Assert.That(HtmlWorkerLogPump.TryParse("[1219/153825.125023:WARNING:cef/x.cc:83] something", out _, out _), Is.False);
}
