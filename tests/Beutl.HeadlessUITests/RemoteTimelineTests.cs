using System.Collections.Concurrent;
using System.Text.Json;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Audio;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The timeline overview of the phone's preview screen (#5550).
[TestFixture]
[NonParallelizable] // uses the shared test shell
public sealed class RemoteTimelineTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp() =>
        _directory = Path.Combine(Path.GetTempPath(), "beutl-remote-timeline", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [AvaloniaTest]
    public async Task A_phone_gets_the_tracks_and_elements_of_the_scene_and_each_change_follows()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync(
            "remote-timeline",
            160,
            90,
            duration: MediaTime.FromSeconds(10)
        );
        try
        {
            var title = CreateElement(new TextBlock(), "Title", track: 0, start: 1, length: 2);
            title.AccentColor.Value = Color.FromRgb(0x12, 0x34, 0x56);
            var box = CreateElement(new RectShape(), "", track: 2, start: 0, length: 5);
            var music = CreateElement(new SourceSound(), "Music", track: 2, start: 6, length: 4);
            music.IsEnabled.Value = false;
            scene.Children.Add(title);
            scene.Children.Add(box);
            scene.Children.Add(music);
            scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, Name = { Value = "Shapes" } });
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);

            var overview = await harness.SubscribeAsync(id);

            Assert.Multiple(() =>
            {
                Assert.That(overview.ProjectId, Is.EqualTo(id));
                Assert.That(overview.Scene, Is.EqualTo(scene.Uri!.LocalPath));
                Assert.That(overview.Duration, Is.EqualTo(10.0).Within(1e-9));
                Assert.That(overview.FrameRate, Is.EqualTo("30/1"));
                Assert.That(overview.ElementCount, Is.EqualTo(3));
                Assert.That(overview.IsTruncated, Is.False);
                Assert.That(
                    overview.Tracks.Select(track => (track.Index, track.Name)),
                    Is.EqualTo(new[] { (0, ""), (2, "Shapes") })
                );
                Assert.That(
                    overview.Tracks[0].Elements.Single(),
                    Is.EqualTo(
                        new RemoteTimelineElement(
                            title.Id.Value.ToString(),
                            "Title",
                            1.0,
                            2.0,
                            RemoteTimelineElementKind.Text,
                            "#123456",
                            true
                        )
                    )
                );
                Assert.That(
                    overview
                        .Tracks[1]
                        .Elements.Select(element => (element.Id, element.Start, element.Kind, element.IsEnabled)),
                    Is.EqualTo(
                        new[]
                        {
                            (box.Id.Value.ToString(), 0.0, RemoteTimelineElementKind.Shape, true),
                            (music.Id.Value.ToString(), 6.0, RemoteTimelineElementKind.Audio, false),
                        }
                    )
                );
            });

            // A name is the editor's alone and raises no Edited, yet the phone hears of it.
            title.Name.Value = "Opening";
            await harness.WaitForChangeAsync(change => SentElement(change, title)?.Name == "Opening");

            box.Start.Value = MediaTime.FromSeconds(3);
            await harness.WaitForChangeAsync(change => SentElement(change, box)?.Start == 3.0);

            scene.Layers.Single(layer => layer.ZIndex.Value == 2).Name.Value = "Boxes";
            await harness.WaitForChangeAsync(change => change.Tracks.Any(track => track.Name == "Boxes"));

            scene.Children.Remove(title);
            var removed = await harness.WaitForChangeAsync(change => change.ElementCount == 2);
            Assert.That(removed.Tracks.Select(track => track.Index), Is.EqualTo(new[] { 2 }));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_burst_of_edits_reads_the_timeline_once_and_sends_one_change()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync(
            "remote-timeline-burst",
            160,
            90,
            duration: MediaTime.FromSeconds(10)
        );
        try
        {
            var box = CreateElement(new RectShape(), "Box", track: 0, start: 0, length: 1);
            scene.Children.Add(box);
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.SubscribeAsync(id);
            var watch = harness.Service.Timelines!.Active.Single();
            int builds = watch.Builds;

            // As an agent's edit does: many changes in one go.
            for (int frame = 1; frame <= 200; frame++)
                box.Start.Value = MediaTime.FromFrames(frame, new Rational(30));

            var change = await harness.WaitForChangeAsync(overview =>
                SentElement(overview, box)?.Start == MediaTime.FromFrames(200, new Rational(30)).ToSeconds()
            );
            await Task.Delay(800);
            Assert.Multiple(() =>
            {
                Assert.That(harness.Changes, Has.Count.EqualTo(1), "one change for the burst");
                Assert.That(
                    watch.Builds - builds,
                    Is.LessThanOrEqualTo(2),
                    "the scene is read once per burst, not per edit"
                );
                Assert.That(change.ElementCount, Is.EqualTo(1));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_steady_stream_of_edits_still_sends_changes_while_it_goes_on()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync(
            "remote-timeline-drag",
            160,
            90,
            duration: MediaTime.FromSeconds(30)
        );
        try
        {
            var box = CreateElement(new RectShape(), "Box", track: 0, start: 0, length: 1);
            scene.Children.Add(box);
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.SubscribeAsync(id);

            // As a drag does: an edit every few milliseconds, never a quiet spell as long as the settle time.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (int frame = 1; clock.Elapsed < TimeSpan.FromSeconds(1.5); frame++)
            {
                box.Start.Value = MediaTime.FromFrames(frame, new Rational(30));
                await Task.Delay(10);
            }
            int sentWhileDragging = harness.Changes.Count;

            Assert.That(sentWhileDragging, Is.GreaterThanOrEqualTo(2), "a debounce would wait for the drag to end");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_huge_scene_is_cut_to_the_elements_that_start_first_and_fits_one_message()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync(
            "remote-timeline-huge",
            160,
            90,
            duration: MediaTime.FromSeconds(3000)
        );
        try
        {
            const int count = 3000;
            string name = new('n', RemoteTimelineWatch.MaxNameLength + 50);
            scene.Children.AddRange(
                Enumerable
                    .Range(0, count)
                    .Reverse()
                    .Select(index => CreateElement(null, name, track: index % 7, start: index, length: 1))
            );
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);

            var overview = await harness.SubscribeAsync(id);

            var elements = overview
                .Tracks.SelectMany(track => track.Elements)
                .OrderBy(element => element.Start)
                .ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(overview.ElementCount, Is.EqualTo(count));
                Assert.That(overview.IsTruncated, Is.True);
                Assert.That(elements, Is.Not.Empty);
                Assert.That(
                    elements.Select(element => element.Start),
                    Is.EqualTo(Enumerable.Range(0, elements.Length).Select(index => (double)index)),
                    "the elements that start first"
                );
                Assert.That(
                    elements.All(element =>
                        element.Name.Length == RemoteTimelineWatch.MaxNameLength
                        && element.Kind == RemoteTimelineElementKind.Other
                    )
                );
                Assert.That(
                    JsonSerializer.SerializeToUtf8Bytes(overview, RemoteJson.Options).Length,
                    Is.LessThanOrEqualTo(RemoteTimelineWatch.MaxOverviewBytes)
                );
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [Test]
    public void Names_outside_ASCII_are_measured_as_sent()
    {
        // The protocol's options escape them, so a character can take six bytes.
        var elements = Enumerable
            .Range(0, 20_000)
            .Select(index => new RemoteTimelineElementSnapshot(
                Guid.NewGuid(),
                new string('字', RemoteTimelineWatch.MaxNameLength),
                MediaTime.FromSeconds(index),
                MediaTime.FromSeconds(1),
                index % 50,
                RemoteTimelineElementKind.Text,
                Colors.Teal,
                true
            ))
            .ToArray();
        var scene = new RemoteTimelineSnapshot(
            "/scene.scene",
            MediaTime.Zero,
            MediaTime.FromSeconds(20_000),
            new Rational(30),
            elements,
            new Dictionary<int, string> { [3] = new('層', RemoteTimelineWatch.MaxNameLength) }
        );

        var (overview, bytes) = RemoteTimelineWatch.Compose("p", scene, RemoteTimelineWatch.MaxOverviewBytes);

        Assert.Multiple(() =>
        {
            Assert.That(bytes, Has.Length.LessThanOrEqualTo(RemoteTimelineWatch.MaxOverviewBytes));
            Assert.That(overview.IsTruncated, Is.True);
            Assert.That(overview.ElementCount, Is.EqualTo(20_000));
            Assert.That(overview.Tracks.Sum(track => track.Elements.Count), Is.GreaterThan(0));
        });
    }

    [AvaloniaTest]
    public async Task Unsubscribing_or_closing_the_project_stops_the_changes()
    {
        var (project, scene, _) = await TestShell.OpenNewSceneAsync(
            "remote-timeline-stop",
            160,
            90,
            duration: MediaTime.FromSeconds(10)
        );
        try
        {
            var box = CreateElement(new RectShape(), "Box", track: 0, start: 0, length: 1);
            scene.Children.Add(box);
            await using var harness = await Harness.StartAsync(_directory);
            string id = (await harness.ListAsync()).Single(item => item.Path == project.Uri!.LocalPath).Id;
            await harness.OpenAsync(id);
            await harness.SubscribeAsync(id);

            await harness.RequestAsync<JsonElement?>(RemoteTimelineMethods.Unsubscribe, new RemoteTimelineParams(id));
            Assert.That(harness.Service.Timelines!.Active, Is.Empty);
            box.Start.Value = MediaTime.FromSeconds(2);
            await Task.Delay(800);
            Assert.That(harness.Changes, Is.Empty, "unsubscribed");

            await harness.SubscribeAsync(id);
            await harness.CloseAsync(id);
            Assert.That(harness.Service.Timelines!.Active, Is.Empty, "the phone left the project");
            box.Start.Value = MediaTime.FromSeconds(4);
            await Task.Delay(800);
            Assert.That(harness.Changes, Is.Empty, "closed");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    private static RemoteTimelineElement? SentElement(RemoteTimelineOverview overview, Element element) =>
        overview
            .Tracks.SelectMany(track => track.Elements)
            .FirstOrDefault(sent => sent.Id == element.Id.Value.ToString());

    private static Element CreateElement(
        Beutl.Engine.EngineObject? obj,
        string name,
        int track,
        double start,
        double length
    )
    {
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(length) },
            ZIndex = { Value = track },
            Name = { Value = name },
        };
        if (obj is not null)
            element.AddObject(obj);
        return element;
    }

    // A RemoteControlService over the test shell's window, and a phone with the projects, playback and timeline
    // capabilities.
    private sealed class Harness : IAsyncDisposable
    {
        private readonly List<IAsyncDisposable> _owned = [];
        private readonly ConcurrentQueue<RemoteTimelineOverview> _changes = new();

        public RemoteConnection Connection { get; private set; }

        public RemoteControlService Service { get; private set; } = null!;

        public IReadOnlyCollection<RemoteTimelineOverview> Changes => _changes;

        public static async Task<Harness> StartAsync(string directory)
        {
            var harness = new Harness();
            var runtime = new AgentRuntimeManager(
                new AgentTabTestBridge(),
                new AgentThreadStore(Path.Combine(directory, "agents")),
                new AgentBinaryLocator(probeVersions: false)
            );
            harness._owned.Add(runtime);
            var api = RemoteTestPhone.CreateApi();
            harness._owned.Add(api);
            var sources = new AppRemoteProjectSources(
                BeutlApplication.Current,
                TestShell.Configuration.ViewConfig,
                runtime,
                TestShell.Project.Sessions.Ledger,
                TestShell.CreateRenderServices(),
                TestShell.Configuration.EditorConfig,
                api,
                TestShell.Configuration
            );
            harness.Service = new RemoteControlService(
                api,
                TestShell.Notifications,
                Path.Combine(directory, "remote"),
                sources
            );
            harness._owned.Insert(0, harness.Service);
            var phone = RemoteIdentity.Create();
            await RemoteTestPhone.StartAsync(harness.Service, phone);
            var client = RemoteTestPhone.CreateClient(
                harness.Service,
                phone,
                [RemoteProjectMethods.Capability, RemotePlaybackMethods.Capability, RemoteTimelineMethods.Capability],
                harness.OnNotification
            );
            harness._owned.Insert(0, client);
            harness.Connection = await RemoteTestPhone.ConnectAsync(harness.Service, client);
            return harness;
        }

        private void OnNotification(RemoteSession session, string method, JsonElement? parameters)
        {
            if (method == RemoteTimelineMethods.Changed && parameters is { } element)
                _changes.Enqueue(element.Deserialize<RemoteTimelineOverview>(RemoteJson.Options)!);
        }

        public async Task<RemoteTimelineOverview> WaitForChangeAsync(Func<RemoteTimelineOverview, bool> match)
        {
            await HeadlessTestHelpers.WaitUntilAsync(
                () => _changes.Any(match),
                RemoteTestPhone.Timeout,
                "No such timeline/changed arrived."
            );
            return _changes.Last(match);
        }

        public async Task<IReadOnlyList<RemoteProject>> ListAsync() =>
            (await RequestAsync<RemoteProjectList>(RemoteProjectMethods.List, null)).Projects;

        public Task<RemoteProjectOpened> OpenAsync(string id) =>
            RequestAsync<RemoteProjectOpened>(RemoteProjectMethods.Open, new RemoteProjectOpenParams(id));

        public Task CloseAsync(string id) =>
            RequestAsync<JsonElement?>(RemoteProjectMethods.Close, new RemoteProjectCloseParams(id));

        public Task<RemoteTimelineOverview> SubscribeAsync(string id) =>
            RequestAsync<RemoteTimelineOverview>(RemoteTimelineMethods.Subscribe, new RemoteTimelineParams(id));

        public async Task<T> RequestAsync<T>(string method, object? parameters)
        {
            JsonElement? element = parameters is null
                ? null
                : JsonSerializer.SerializeToElement(parameters, RemoteJson.Options);
            JsonElement result = await Connection
                .Session.RequestAsync(method, element)
                .WaitAsync(RemoteTestPhone.Timeout);
            return result.Deserialize<T>(RemoteJson.Options)!;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (IAsyncDisposable owned in _owned)
                await owned.DisposeAsync();
        }
    }
}
