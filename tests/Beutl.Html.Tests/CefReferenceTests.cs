using System.Diagnostics;

namespace Beutl.Html.Tests;

/// <summary>
/// CEF adds a reference to each object it hands to a callback of the worker, and the callback has to give it back. One that is
/// not given back keeps the browser alive after its page is closed, and so every frame and every request leaks one.
/// </summary>
[TestFixture]
[NonParallelizable]
public class CefReferenceTests
{
    [Test]
    public async Task A_closed_page_leaves_no_reference_to_its_browser_with_the_worker()
    {
        CefTestEnvironment.RequireRenderer();
        string root = CefTestEnvironment.Root!;
        string worker = HtmlWorkerProcess.ResolveWorkerExecutable(AppContext.BaseDirectory, File.Exists)!;
        string launcher = worker;
        bool sandbox = true;
        if (OperatingSystem.IsMacOS())
        {
            // As the host starts it: through the link in the CEF folder, which is what lets the sandbox run.
            if (HtmlWorkerProcess.TryLinkLauncher(root, worker, out string link))
            {
                launcher = link;
            }
            else
            {
                sandbox = false;
            }
        }

        string output = Path.Combine(Path.GetTempPath(), "bt-refs-" + Guid.NewGuid().ToString("N")[..8]);
        var info = new ProcessStartInfo(launcher)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(worker)!,
        };
        info.ArgumentList.Add("--self-test");
        info.ArgumentList.Add(CefTestEnvironment.PageFolder("seek-box"));
        info.ArgumentList.Add("--cef-dir");
        info.ArgumentList.Add(root);
        if (!sandbox)
        {
            info.ArgumentList.Add("--no-sandbox");
        }

        // The self test draws the page at these times, and closes it.
        info.Environment["BEUTL_CEF_CHECK_REFS"] = "1";
        info.Environment["BEUTL_CEF_SELFTEST"] = $"w=320;h=180;times=0,0.25,0.5,0.75,1,1.5;out={output}";
        try
        {
            using Process process = Process.Start(info)!;
            Task<string> standardOutput = process.StandardOutput.ReadToEndAsync();
            Task<string> standardError = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
            }
            catch (TimeoutException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }

            string log = await standardOutput;
            TestContext.Out.WriteLine(log);
            Assert.That(process.ExitCode, Is.EqualTo(0), await standardError);
            Assert.That(log, Does.Contain("t=1.5:"), "the page was not drawn");
            Assert.That(
                log,
                Does.Contain("browser released by CEF: True"),
                "something kept a reference to the browser"
            );
        }
        finally
        {
            if (Directory.Exists(output))
            {
                Directory.Delete(output, recursive: true);
            }
        }
    }
}
