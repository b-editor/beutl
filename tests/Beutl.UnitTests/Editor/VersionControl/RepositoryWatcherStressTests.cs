using Beutl.Editor.VersionControl;
using Microsoft.Extensions.Time.Testing;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
[Parallelizable(ParallelScope.Self)]
public class RepositoryWatcherStressTests : RealGitTestRepository
{
    [Test]
    public async Task External_index_and_commit_updates_raise_changes()
    {
        string projectPath = Path.Combine(Root, "project.bep");
        await CommitFileAsync("project.bep", "{\"value\":0}\n", "baseline");
        await File.WriteAllTextAsync(projectPath, "{\"value\":1}\n");

        using (var indexWatcher = new RepositoryWatcher(Repository))
        {
            await AssertChangedDuringAsync(
                indexWatcher,
                () => RunGitAsync("add", "--", "project.bep"));
        }

        using (var commitWatcher = new RepositoryWatcher(Repository))
        {
            await AssertChangedDuringAsync(
                commitWatcher,
                () => RunGitAsync("commit", "-m", "external commit"));
        }
    }

    [Test]
    public async Task Linked_worktree_watches_its_index_and_the_common_ref_store()
    {
        await CommitFileAsync("project.bep", "{\"value\":0}\n", "baseline");
        string linkedRoot = CreateTemporaryDirectory();
        Directory.Delete(linkedRoot);
        await RunGitAsync(
            "worktree",
            "add",
            "-b",
            "linked",
            linkedRoot);
        var linkedRepository = new RepositoryInfo(linkedRoot, linkedRoot);
        await File.WriteAllTextAsync(
            Path.Combine(linkedRoot, "project.bep"),
            "{\"value\":1}\n");

        using (var indexWatcher = new RepositoryWatcher(linkedRepository))
        {
            await AssertChangedDuringAsync(
                indexWatcher,
                () => Runner.RunAsync(
                    linkedRepository,
                    ["add", "--", "project.bep"],
                    GitCommandOptions.Local,
                    CancellationToken.None));
        }

        using (var commonRefsWatcher = new RepositoryWatcher(linkedRepository))
        {
            await AssertChangedDuringAsync(
                commonRefsWatcher,
                () => RunGitAsync(
                    "update-ref",
                    "refs/heads/external-update",
                    "HEAD"));
        }
    }

    [Test]
    public async Task Nested_project_refreshes_only_for_project_worktree_changes()
    {
        const string relativeProjectPath = "nested/project";
        string projectRoot = Path.Combine(Root, relativeProjectPath);
        string projectFile = Path.Combine(projectRoot, "project.bep");
        string siblingFile = Path.Combine(Root, "sibling.txt");
        string siblingRuleFile = Path.Combine(Root, "sibling", ".gitignore");
        await CommitFileAsync(
            $"{relativeProjectPath}/project.bep",
            "{\"value\":0}\n",
            "baseline");
        Directory.CreateDirectory(Path.GetDirectoryName(siblingRuleFile)!);

        var nestedRepository = new RepositoryInfo(Root, projectRoot);
        var countingRunner = new StatusCountingRunner(CreateRunner(TimeSpan.FromSeconds(30)));
        using var watcher = new RepositoryWatcher(nestedRepository);
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            nestedRepository,
            watcher,
            _ => countingRunner);

        // Windows can report what the commit wrote only after the watcher has started.
        if (OperatingSystem.IsWindows())
            await Task.Delay(RepositoryWatcher.DebounceInterval + TimeSpan.FromSeconds(1));
        int callsBefore = countingRunner.StatusCallCount;
        await File.WriteAllTextAsync(siblingFile, "sibling change\n");
        await File.WriteAllTextAsync(siblingRuleFile, "*.tmp\n");
        await Task.Delay(RepositoryWatcher.DebounceInterval + TimeSpan.FromSeconds(1));
        int callsAfterSiblingChange = countingRunner.StatusCallCount;

        var projectRefresh = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.StatusChanged += (_, _) => projectRefresh.TrySetResult();
        await File.WriteAllTextAsync(projectFile, "{\"value\":1}\n");
        await projectRefresh.Task.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Multiple(() =>
        {
            Assert.That(
                callsAfterSiblingChange,
                Is.EqualTo(callsBefore),
                "Sibling writes and sibling rule files outside ProjectRoot must not refresh project status.");
            Assert.That(
                countingRunner.StatusCallCount,
                Is.GreaterThan(callsAfterSiblingChange),
                "A write inside ProjectRoot must refresh project status.");
        });
    }

    [Test]
    public async Task Rapid_write_burst_has_bounded_status_refreshes()
    {
        const int writeCount = 1000;
        const int maximumStatusCalls = 25;
        string projectPath = Path.Combine(Root, "project.bep");
        await CommitFileAsync("project.bep", "{\"value\":0}\n", "baseline");

        var gitRunner = CreateRunner(TimeSpan.FromSeconds(30));
        var countingRunner = new StatusCountingRunner(gitRunner);
        using var watcher = new RepositoryWatcher(Repository);
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            Repository,
            watcher,
            _ => countingRunner);
        var firstRefresh = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.StatusChanged += (_, _) => firstRefresh.TrySetResult();

        for (int index = 1; index <= writeCount; index++)
        {
            File.WriteAllText(projectPath, $"{{\"value\":{index}}}\n");
        }

        await firstRefresh.Task.WaitAsync(TimeSpan.FromSeconds(15));
        int settledStatusCalls = await WaitForStatusCallsToSettleAsync(
            countingRunner,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(15));
        TestContext.Progress.WriteLine(
            $"Watcher burst: {writeCount} writes produced {settledStatusCalls} git status call(s).");

        Assert.Multiple(() =>
        {
            Assert.That(settledStatusCalls, Is.GreaterThanOrEqualTo(1));
            Assert.That(
                settledStatusCalls,
                Is.LessThanOrEqualTo(maximumStatusCalls),
                $"{writeCount} writes must be coalesced to at most {maximumStatusCalls} status calls.");
        });
    }

    [Test]
    public async Task Status_refresh_after_a_write_burst_schedules_no_further_refresh()
    {
        const int writeCount = 1000;
        const string committedContents = "{\"value\":0}\n";
        string projectPath = Path.Combine(Root, "project.bep");
        await CommitFileAsync("project.bep", committedContents, "baseline");

        var time = new FakeTimeProvider();
        var debounce = new ArmCountingTimeProvider(time);
        var events = new WatcherEventBarrier();
        var countingRunner = new StatusCountingRunner(CreateRunner(TimeSpan.FromSeconds(30)));
        using var watcher = new RepositoryWatcher(
            Repository,
            debounce,
            startWatching: true,
            events.Create,
            events.Enable);
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            Repository,
            watcher,
            _ => countingRunner);
        var refreshed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.StatusChanged += (_, _) => refreshed.TrySetResult();

        for (int index = 1; index <= writeCount; index++)
        {
            File.WriteAllText(projectPath, $"{{\"value\":{index}}}\n");
        }

        // Committed bytes with newer stat data make Git rewrite the index whenever it may lock it.
        File.WriteAllText(projectPath, committedContents);
        await events.WaitForDeliveryAsync(TimeSpan.FromSeconds(30));
        int burstArmCount = debounce.ArmCount;
        Assert.That(burstArmCount, Is.GreaterThan(0), "The write burst must schedule a status refresh.");

        time.Advance(RepositoryWatcher.MaximumDebounceDelay);
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await events.WaitForDeliveryAsync(TimeSpan.FromSeconds(30));

        Assert.Multiple(() =>
        {
            Assert.That(
                countingRunner.StatusCallCount,
                Is.EqualTo(1),
                $"{writeCount} writes inside one debounce window must be read with one status call.");
            Assert.That(
                debounce.ArmCount,
                Is.EqualTo(burstArmCount),
                "Reading status must not generate a watcher event that schedules another status call.");
        });
    }

    private static async Task AssertChangedDuringAsync(
        RepositoryWatcher watcher,
        Func<Task> operation)
    {
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Changed += OnChanged;
        try
        {
            await operation();
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            watcher.Changed -= OnChanged;
        }

        void OnChanged(object? sender, EventArgs args)
        {
            completion.TrySetResult();
        }
    }

    private static async Task<int> WaitForStatusCallsToSettleAsync(
        StatusCountingRunner runner,
        TimeSpan quietPeriod,
        TimeSpan timeout)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        int previousCount = runner.StatusCallCount;
        DateTime quietSince = DateTime.UtcNow;

        while (DateTime.UtcNow - quietSince < quietPeriod)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), timeoutCts.Token);
            int currentCount = runner.StatusCallCount;
            if (currentCount != previousCount)
            {
                previousCount = currentCount;
                quietSince = DateTime.UtcNow;
            }
        }

        return previousCount;
    }

    // Counts how often the watcher schedules a refresh: each change it accepts arms the debounce timer.
    private sealed class ArmCountingTimeProvider(TimeProvider inner) : TimeProvider
    {
        private int _armCount;

        public int ArmCount => Volatile.Read(ref _armCount);

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override long GetTimestamp() => inner.GetTimestamp();

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            return new ArmCountingTimer(this, inner.CreateTimer(callback, state, dueTime, period));
        }

        private sealed class ArmCountingTimer(ArmCountingTimeProvider owner, ITimer timer) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    Interlocked.Increment(ref owner._armCount);
                }

                return timer.Change(dueTime, period);
            }

            public void Dispose() => timer.Dispose();

            public ValueTask DisposeAsync() => timer.DisposeAsync();
        }
    }

    // A watcher raises its events in order and runs this handler after the repository watcher's,
    // so once it sees a marker made after a change, the repository watcher has handled that change.
    private sealed class WatcherEventBarrier
    {
        private readonly Lock _gate = new();
        private readonly List<FileSystemWatcher> _watchers = [];
        private readonly Dictionary<string, (FileSystemWatcher Watcher, TaskCompletionSource Seen)> _markers = new();

        public FileSystemWatcher Create(string path)
        {
            var watcher = new FileSystemWatcher(path);
            watcher.Disposed += (_, _) =>
            {
                lock (_gate)
                {
                    _watchers.Remove(watcher);
                }
            };
            lock (_gate)
            {
                _watchers.Add(watcher);
            }

            return watcher;
        }

        public void Enable(FileSystemWatcher watcher)
        {
            watcher.Created += OnCreated;
            watcher.EnableRaisingEvents = true;
        }

        // A write burst can overflow the buffer of a watcher on Windows, which then drops events, so a marker that does not
        // arrive is sent again.
        public async Task WaitForDeliveryAsync(TimeSpan timeout)
        {
            FileSystemWatcher[] watchers;
            lock (_gate)
            {
                watchers = [.. _watchers];
            }

            using var limit = new CancellationTokenSource(timeout);
            await Task.WhenAll(watchers.Select(watcher => SendMarkersAsync(watcher, limit.Token)));
        }

        // The repository watcher ignores .tmp names, and Git ignores empty directories.
        private async Task SendMarkersAsync(FileSystemWatcher watcher, CancellationToken cancellationToken)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            while (!seen.Task.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string name = $"barrier-{Guid.NewGuid():N}.tmp";
                lock (_gate)
                {
                    _markers[name] = (watcher, seen);
                }

                Directory.CreateDirectory(Path.Combine(watcher.Path, name));
                await Task.WhenAny(seen.Task, Task.Delay(TimeSpan.FromSeconds(2), cancellationToken));
            }
        }

        private void OnCreated(object sender, FileSystemEventArgs e)
        {
            lock (_gate)
            {
                if (_markers.TryGetValue(Path.GetFileName(e.FullPath), out var marker)
                    && ReferenceEquals(marker.Watcher, sender))
                {
                    marker.Seen.TrySetResult();
                }
            }
        }
    }

    private sealed class StatusCountingRunner(GitCliRunner inner) : DelegatingGitCliRunner(inner)
    {
        private int _statusCallCount;

        public int StatusCallCount => Volatile.Read(ref _statusCallCount);

        public override Task<GitCommandResult> RunAsync(
            RepositoryInfo repository,
            IReadOnlyList<string> arguments,
            GitCommandOptions options,
            CancellationToken cancellationToken,
            IProgress<string>? stderrProgress = null)
        {
            if (arguments.FirstOrDefault() == "status")
            {
                Interlocked.Increment(ref _statusCallCount);
            }

            return base.RunAsync(
                repository,
                arguments,
                options,
                cancellationToken,
                stderrProgress);
        }
    }
}
