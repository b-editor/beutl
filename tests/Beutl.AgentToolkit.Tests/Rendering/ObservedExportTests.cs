using System.Collections.Concurrent;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Extensibility;
using Beutl.Media.Encoding;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Rendering;

// What the host hears of an agent's export, and what the agent hears when the host's user stops it.
[TestFixture]
public sealed class ObservedExportTests
{
    private const string FileName = "movie.observed";
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);
    private ConcurrentQueue<string> _events = null!;
    private string _output = null!;
    private AgentToolkitTestSession _session = null!;
    private RenderJobManager _jobs = null!;
    private RecordingObserver _observer = null!;

    [SetUp]
    public void SetUp()
    {
        _events = [];
        _output = Path.Combine(TestWorkspace.CreateDirectory(), FileName);
        _session = new AgentToolkitTestSession(
            new Scene(64, 64, "observed") { Duration = { Value = MediaTime.FromSeconds(0.1) } }
        );
        _jobs = new RenderJobManager();
        _observer = new RecordingObserver(_events);
    }

    [TearDown]
    public void TearDown()
    {
        _jobs.Dispose();
        _session.Dispose();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task An_export_is_shown_until_its_output_operation_ends(bool background)
    {
        RenderTools tools = CreateTools(WriteAsync);

        await ExportAsync(tools, background);

        Assert.That(
            _events,
            Is.EqualTo(new[] { $"begin {FileName}", "start", "100 of 100", "complete", "end", "release" })
        );
        Assert.That(_observer.FileWasInPlaceAtTheEnd, Is.True);
    }

    [Test]
    public async Task An_agent_learns_that_the_user_stopped_its_export()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RenderTools tools = CreateTools((_, token) => WaitForCancellationAsync(started, token));

        Task<ToolResult<ExportVideoResult>> export = tools.ExportVideo(_output).AsTask();
        await started.Task.WaitAsync(s_timeout);
        _observer.Stop();

        AssertStoppedByUser((await export.WaitAsync(s_timeout)).Error);
        Assert.That(_events, Is.EqualTo(new[] { $"begin {FileName}", "start", "end", "release" }));
        Assert.That(File.Exists(_output), Is.False);
    }

    [TestCase(false, new[] { "begin " + FileName, "start", "end", "release" })]
    [TestCase(true, new[] { "begin " + FileName, "end", "release" })]
    public async Task A_job_the_user_stopped_says_so_even_before_its_turn(bool queued, string[] expected)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RenderTools tools = CreateTools((_, token) => WaitForCancellationAsync(started, token));
        if (queued)
        {
            _jobs.Enqueue(
                "blocker",
                async (_, _) =>
                {
                    blocking.SetResult();
                    await releaseBlocker.Task;
                    return true;
                },
                new CountingLease()
            );
            await blocking.Task.WaitAsync(s_timeout);
        }

        ToolResult<ExportVideoResult> export = await tools.ExportVideo(_output, background: true);
        if (!queued)
            await started.Task.WaitAsync(s_timeout);
        _observer.Stop();
        RenderJobSnapshot job = await WaitForEndAsync(export.Value!.JobId!);
        releaseBlocker.SetResult();

        Assert.That(job.State, Is.EqualTo("cancelled"));
        AssertStoppedByUser(job.Error);
        Assert.That(_events, Is.EqualTo(expected));
    }

    // The export is done once its file is in place, though its audio is still measured.
    [Test]
    public async Task A_stop_after_the_file_is_in_place_comes_too_late()
    {
        RenderTools tools = CreateTools(WriteAsync);
        _observer.OnComplete = _observer.Stop;

        ToolResult<ExportVideoResult> export = await tools.ExportVideo(_output, background: true);
        RenderJobSnapshot job = await WaitForEndAsync(export.Value!.JobId!);

        Assert.That(job.State, Is.EqualTo("completed"));
        Assert.That(job.Result, Is.Not.Null);
        Assert.That(
            _events,
            Is.EqualTo(new[] { $"begin {FileName}", "start", "100 of 100", "complete", "end", "release" })
        );
    }

    [Test]
    public async Task A_job_the_agent_cancels_blames_nobody()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RenderTools tools = CreateTools((_, token) => WaitForCancellationAsync(started, token));

        ToolResult<ExportVideoResult> export = await tools.ExportVideo(_output, background: true);
        await started.Task.WaitAsync(s_timeout);
        tools.CancelRenderJob(export.Value!.JobId!);
        RenderJobSnapshot job = await WaitForEndAsync(export.Value.JobId!);

        Assert.That(job.State, Is.EqualTo("cancelled"));
        Assert.That(job.Error, Is.Null);
        Assert.That(_events, Is.EqualTo(new[] { $"begin {FileName}", "start", "end", "release" }));
    }

    // A call that waits for its export returns the failure to the agent. A job can fail after the turn that started it.
    [TestCase(false, new[] { "begin " + FileName, "start", "end", "release" })]
    [TestCase(true, new[] { "begin " + FileName, "start", "fail disk full", "end", "release" })]
    public async Task The_host_hears_of_a_failure_only_where_no_agent_may_wait_for_it(
        bool background,
        string[] expected
    )
    {
        RenderTools tools = CreateTools((_, _) => throw new IOException("disk full"));

        await ExportAsync(tools, background);

        Assert.That(_events, Is.EqualTo(expected));
    }

    [Test]
    public async Task A_failure_at_the_moment_of_a_stop_is_still_a_failure()
    {
        RenderTools tools = CreateTools(
            (_, _) =>
            {
                _observer.Stop();
                throw new IOException("disk full");
            }
        );

        ToolResult<ExportVideoResult> export = await tools.ExportVideo(_output, background: true);
        RenderJobSnapshot job = await WaitForEndAsync(export.Value!.JobId!);

        Assert.That(job.State, Is.EqualTo("failed"));
        Assert.That(_events, Is.EqualTo(new[] { $"begin {FileName}", "start", "fail disk full", "end", "release" }));
    }

    [Test]
    public async Task A_rejected_request_is_never_shown()
    {
        File.WriteAllText(_output, "previous output");
        RenderTools tools = CreateTools(WriteAsync);

        ToolResult<ExportVideoResult> result = await tools.ExportVideo(_output);

        Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.DestructiveIntent));
        Assert.That(_events, Is.EqualTo(new[] { "release" }));
    }

    private static Task WriteAsync(EncodingController controller, CancellationToken token) =>
        File.WriteAllTextAsync(controller.OutputFile, "encoded", token);

    private static async Task WaitForCancellationAsync(TaskCompletionSource started, CancellationToken token)
    {
        started.SetResult();
        await Task.Delay(Timeout.Infinite, token);
    }

    private static void AssertStoppedByUser(ToolError? error)
    {
        Assert.That(error, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(error!.Code, Is.EqualTo(ErrorCode.StoppedByUser));
            Assert.That(error.Target, Does.EndWith(FileName));
            Assert.That(error.Hint, Does.Contain("unless the user asks"));
        });
    }

    private RenderTools CreateTools(Func<EncodingController, CancellationToken, Task> encode)
    {
        // Without video the export needs no renderer.
        var encoder = new DelegateEncoder(
            Path.GetExtension(FileName),
            (controller, _, _, token) => encode(controller, token),
            videoEnabled: false
        );
        return TestRenderTools.Create(
            _session.CreateManager(),
            new EncoderRegistration(encoder),
            _jobs,
            new RecordingLeaseProvider(_events),
            exports: _observer
        );
    }

    private async Task ExportAsync(RenderTools tools, bool background)
    {
        ToolResult<ExportVideoResult> result = await tools.ExportVideo(_output, background: background);
        if (background)
            await WaitForEndAsync(result.Value!.JobId!);
    }

    private async Task<RenderJobSnapshot> WaitForEndAsync(string jobId)
    {
        using var timeout = new CancellationTokenSource(s_timeout);
        while (true)
        {
            RenderJobSnapshot job = _jobs.Get(jobId)!;
            if (job.State != "running")
                return job;
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class RecordingLeaseProvider(ConcurrentQueue<string> events) : IOutputOperationLeaseProvider
    {
        public IDisposable? TryBeginOutputOperation() => new CountingLease(() => events.Enqueue("release"));
    }

    private sealed class RecordingObserver(ConcurrentQueue<string> events) : IExportObserver, IObservedExport
    {
        private readonly CancellationTokenSource _stop = new();
        private string? _outputPath;

        public CancellationToken StopRequested => _stop.Token;

        public bool FileWasInPlaceAtTheEnd { get; private set; }

        public Action? OnComplete { get; set; }

        public void Stop() => _stop.Cancel();

        public IObservedExport Begin(Scene scene, string outputPath)
        {
            _outputPath = outputPath;
            events.Enqueue($"begin {Path.GetFileName(outputPath)}");
            return this;
        }

        public void Start() => events.Enqueue("start");

        public void Report(long done, long total)
        {
            FileWasInPlaceAtTheEnd = File.Exists(_outputPath);
            events.Enqueue($"{done} of {total}");
        }

        public void Complete()
        {
            events.Enqueue("complete");
            OnComplete?.Invoke();
        }

        public void Fail(Exception exception) => events.Enqueue($"fail {exception.Message}");

        public void Dispose() => events.Enqueue("end");
    }
}
