using System.Text.Json;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NAudio.Wave;

namespace Beutl.AgentToolkit.Tests.Rendering;

[TestFixture]
public sealed class CheckSceneRhythmTests
{
    private const double Bpm = 128.25;
    private const double BeatInterval = 60.0 / Bpm;

    private string _directory = null!;
    private DecoderRegistry _decoders = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = TestWorkspace.CreateDirectory();
        _decoders = new DecoderRegistry(new());
        _decoders.Register(new WaveDecoderInfo());
    }

    [Test]
    public async Task Element_source_at_128_25_bpm_aligns_exact_cuts_and_reports_late_cuts_across_sections()
    {
        string path = Path.Combine(_directory, "clicks.wav");
        CheckSceneTestHelpers.WriteClickTrack(path, Bpm, 60);
        const double soundStart = 2;
        const double soundLength = 55;
        const double offset = 0.25;
        double[] clicks = ElementClickTimes(Bpm, offset, 100, soundStart, soundLength, 60, 60);

        Scene exactScene = CreateScene(duration: 60, startSeconds: 10);
        Element sound = AddClickSound(exactScene, path, soundStart, soundLength, offset, 100);
        foreach (double click in clicks)
        {
            AddCut(exactScene, click, 0.2);
        }

        CheckSceneResponse exact = await AnalyzeAsync(exactScene, RhythmOptions(rhythmElementId: sound.Id.Value));

        Scene lateScene = CreateScene(duration: 60, startSeconds: 10);
        Element lateSound = AddClickSound(lateScene, path, soundStart, soundLength, offset, 100);
        foreach (double click in clicks)
        {
            AddCut(lateScene, click + 0.12, 0.2);
        }

        CheckSceneResponse late = await AnalyzeAsync(lateScene, RhythmOptions(rhythmElementId: lateSound.Id.Value));

        SceneCheckFinding[] lateFindings = [.. late.Findings.Where(f => f.Code == SceneCheckCodes.CutOffBeat)];
        SceneCheckFinding[] lateFindingsAfter45 = [.. lateFindings.Where(f => f.TimeRange.StartSeconds > 45)];
        int expectedAfter45 = clicks.Count(time => time > 45);
        Assert.Multiple(() =>
        {
            SceneCheckRhythmAlignment exactSummary = exact.RhythmAlignment!;
            Assert.That(exactSummary.Sections.Count, Is.EqualTo(4));
            Assert.That(exactSummary.Sections.All(section => section.EstimatedBpm > 120), Is.True);
            Assert.That(exactSummary.MomentCount, Is.EqualTo(clicks.Length));
            Assert.That(exactSummary.AlignedMomentCount, Is.EqualTo(clicks.Length));
            Assert.That(exact.Findings.Any(f => f.Code == SceneCheckCodes.CutOffBeat), Is.False);
            Assert.That(clicks.Count(time => time > 45), Is.GreaterThan(0));

            SceneCheckRhythmAlignment lateSummary = late.RhythmAlignment!;
            Assert.That(lateSummary.MomentCount, Is.EqualTo(clicks.Length));
            Assert.That(lateSummary.AlignedMomentCount, Is.Zero);
            Assert.That(lateFindings, Has.Length.EqualTo(clicks.Length));
            Assert.That(lateFindings.Select(f => f.DeltaMilliseconds!.Value), Is.All.InRange(95, 145));
            for (int index = 0; index < clicks.Length; index++)
            {
                Assert.That(lateFindings[index].TimeRange.StartSeconds, Is.EqualTo(clicks[index] + 0.12).Within(0.002));
            }

            Assert.That(lateFindingsAfter45, Has.Length.EqualTo(expectedAfter45));
            Assert.That(lateFindingsAfter45.Select(f => f.DeltaMilliseconds!.Value), Is.All.InRange(95, 145));
        });
    }

    [Test]
    public async Task Element_source_with_speed_125_aligns_cuts_and_file_source_ignores_element_speed()
    {
        string path = Path.Combine(_directory, "clicks.wav");
        CheckSceneTestHelpers.WriteClickTrack(path, Bpm, 60);
        const double soundStart = 2;
        const double soundLength = 47;
        const double offset = 0.25;
        double[] clicks = ElementClickTimes(Bpm, offset, 125, soundStart, soundLength, 60, 60);

        Scene speedScene = CreateScene(duration: 55, startSeconds: 20);
        Element sound = AddClickSound(speedScene, path, soundStart, soundLength, offset, 125);
        foreach (double click in clicks)
        {
            AddCut(speedScene, click, 0.2);
        }

        CheckSceneResponse speedResponse = await AnalyzeAsync(
            speedScene,
            RhythmOptions(rhythmElementId: sound.Id.Value)
        );

        double[] fileClicks = FileClickTimes(Bpm, 60, 1, 4);
        Scene fileScene = CreateScene(duration: 60, startSeconds: 5);
        foreach (double click in fileClicks)
        {
            AddCut(fileScene, click, 0.2);
        }

        CheckSceneResponse fileResponse = await AnalyzeAsync(fileScene, RhythmOptions(rhythmAudioPath: path));

        Assert.Multiple(() =>
        {
            SceneCheckRhythmAlignment speedSummary = speedResponse.RhythmAlignment!;
            Assert.That(speedSummary.Sections.Count, Is.EqualTo(3));
            Assert.That(speedSummary.Sections.All(section => section.EstimatedBpm > 150), Is.True);
            Assert.That(speedSummary.MomentCount, Is.EqualTo(clicks.Length));
            Assert.That(speedSummary.AlignedMomentCount, Is.EqualTo(clicks.Length));
            Assert.That(speedResponse.Findings.Any(f => f.Code == SceneCheckCodes.CutOffBeat), Is.False);

            SceneCheckRhythmAlignment fileSummary = fileResponse.RhythmAlignment!;
            Assert.That(fileSummary.Sections.Count, Is.EqualTo(4));
            Assert.That(fileSummary.MomentCount, Is.EqualTo(fileClicks.Length));
            Assert.That(fileSummary.AlignedMomentCount, Is.EqualTo(fileClicks.Length));
            Assert.That(fileResponse.Findings.Any(f => f.Code == SceneCheckCodes.CutOffBeat), Is.False);
        });
    }

    [Test]
    public async Task Transition_start_uses_the_region_start_not_the_incoming_element_start()
    {
        string path = Path.Combine(_directory, "clicks-120.wav");
        CheckSceneTestHelpers.WriteClickTrack(path, 120, 10);
        Scene scene = CreateScene(duration: 8);
        Element outgoing = CheckSceneTestHelpers.AddElement(scene, 0, 5);
        outgoing.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.Red));
        outgoing.ExitTransition.Value = new CrossDissolveTransition
        {
            Duration = { Value = MediaTime.FromSeconds(0.3) },
        };
        Element incoming = CheckSceneTestHelpers.AddElement(scene, 5, 3);
        incoming.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.Blue));

        CheckSceneResponse response = await AnalyzeAsync(scene, RhythmOptions(rhythmAudioPath: path));

        Assert.Multiple(() =>
        {
            Assert.That(response.RhythmAlignment!.MomentCount, Is.EqualTo(1));
            SceneCheckFinding finding = response.Findings.Single(f => f.Code == SceneCheckCodes.CutOffBeat);
            Assert.That(finding.ElementId, Is.EqualTo(incoming.Id.Value.ToString()));
            Assert.That(finding.TimeRange, Is.EqualTo(new SceneCheckTimeRange(4.7, 4.7)));
            Assert.That(finding.DeltaMilliseconds, Is.EqualTo(200).Within(25));
            Assert.That(finding.Detail, Is.EqualTo("transition start"));
        });
    }

    [Test]
    public async Task An_exit_transition_counts_when_the_next_element_is_hidden()
    {
        string path = Path.Combine(_directory, "clicks-120.wav");
        CheckSceneTestHelpers.WriteClickTrack(path, 120, 10);
        Scene scene = CreateScene(duration: 8);
        Element outgoing = AddCut(scene, 0, 5);
        outgoing.ExitTransition.Value = new CrossDissolveTransition
        {
            Duration = { Value = MediaTime.FromSeconds(0.3) },
        };
        Element incoming = AddCut(scene, 5, 3);
        incoming.IsVisibleInOutput.Value = false;

        CheckSceneResponse response = await AnalyzeAsync(scene, RhythmOptions(rhythmAudioPath: path));

        SceneCheckFinding finding = response.Findings.Single(f => f.Code == SceneCheckCodes.CutOffBeat);
        Assert.Multiple(() =>
        {
            Assert.That(response.RhythmAlignment!.MomentCount, Is.EqualTo(1));
            Assert.That(finding.ElementId, Is.EqualTo(outgoing.Id.Value.ToString()));
            Assert.That(finding.TimeRange, Is.EqualTo(new SceneCheckTimeRange(4.7, 4.7)));
        });
    }

    [Test]
    public async Task A_cut_where_the_source_ends_is_left_out()
    {
        string path = Path.Combine(_directory, "clicks-120.wav");
        CheckSceneTestHelpers.WriteClickTrack(path, 120, 4);
        Scene scene = CreateScene(duration: 8);
        AddCut(scene, 2, 2);
        AddCut(scene, 4, 2);

        CheckSceneResponse response = await AnalyzeAsync(scene, RhythmOptions(rhythmAudioPath: path));

        Assert.That(response.RhythmAlignment!.MomentCount, Is.EqualTo(1));
    }

    [Test]
    public async Task Elements_that_start_on_the_same_frame_are_one_moment_and_the_first_frame_is_left_out()
    {
        string path = Path.Combine(_directory, "clicks-120.wav");
        CheckSceneTestHelpers.WriteClickTrack(path, 120, 10);
        Scene scene = CreateScene(duration: 8);
        AddCut(scene, 0, 0.5);
        AddCut(scene, 2.1, 0.5, layer: 1);
        Element lowest = AddCut(scene, 2.1, 0.5, layer: 0);

        CheckSceneResponse response = await AnalyzeAsync(scene, RhythmOptions(rhythmAudioPath: path));

        Assert.Multiple(() =>
        {
            Assert.That(response.RhythmAlignment!.MomentCount, Is.EqualTo(1));
            Assert.That(response.RhythmAlignment.AlignedMomentCount, Is.Zero);
            SceneCheckFinding finding = response.Findings.Single(f => f.Code == SceneCheckCodes.CutOffBeat);
            Assert.That(finding.ElementId, Is.EqualTo(lowest.Id.Value.ToString()));
            Assert.That(finding.Detail, Is.EqualTo("cut, 2 elements start there"));
            Assert.That(finding.DeltaMilliseconds, Is.EqualTo(100).Within(25));
        });
    }

    [Test]
    public async Task A_click_on_a_section_boundary_is_found_once_in_place()
    {
        string path = Path.Combine(_directory, "clicks-120.wav");
        // Ends between two beats, so that the count does not depend on a beat at the very end.
        CheckSceneTestHelpers.WriteClickTrack(path, 120, 29.75);
        Scene scene = CreateScene(duration: 30, startSeconds: 7);
        AddCut(scene, 15.0, 0.5);

        CheckSceneResponse response = await AnalyzeAsync(scene, RhythmOptions(rhythmAudioPath: path));

        Assert.Multiple(() =>
        {
            SceneCheckRhythmAlignment summary = response.RhythmAlignment!;
            Assert.That(
                summary.Sections.Select(section => (section.StartSeconds, section.EndSeconds)),
                Is.EqualTo(new[] { (0d, 15d), (15d, 29.75d) })
            );
            Assert.That(summary.BeatCount, Is.EqualTo(60));
            Assert.That(summary.OnsetCount, Is.EqualTo(59).Within(2));
            Assert.That(summary.MomentCount, Is.EqualTo(1));
            Assert.That(summary.AlignedMomentCount, Is.EqualTo(1));
            Assert.That(response.Findings.Any(f => f.Code == SceneCheckCodes.CutOffBeat), Is.False);
        });
    }

    [Test]
    public async Task A_steady_tone_introduces_no_false_onsets_at_section_boundaries()
    {
        string path = Path.Combine(_directory, "tone-click.wav");
        // The start of the tone and the click make a grid that has no line near the cut at 15 s.
        WriteToneWithClick(path, seconds: 45, clickSeconds: 0.77);
        Scene scene = CreateScene(duration: 40);
        Element onBoundary = AddCut(scene, 15.0, 0.5);
        Element late = AddCut(scene, 30.0, 0.5);

        CheckSceneResponse response = await AnalyzeAsync(scene, RhythmOptions(rhythmAudioPath: path));

        Assert.Multiple(() =>
        {
            SceneCheckRhythmAlignment summary = response.RhythmAlignment!;
            Assert.That(summary.Sections.Count, Is.EqualTo(3));
            Assert.That(summary.MomentCount, Is.EqualTo(2));
            Assert.That(summary.AlignedMomentCount, Is.Zero);
            SceneCheckFinding[] findings = [.. response.Findings.Where(f => f.Code == SceneCheckCodes.CutOffBeat)];
            Assert.That(
                findings.Select(f => f.ElementId),
                Is.EquivalentTo(new[] { onBoundary.Id.Value.ToString(), late.Id.Value.ToString() })
            );
        });
    }

    [Test]
    public async Task Silence_warns_with_zero_counts()
    {
        string path = Path.Combine(_directory, "silence.wav");
        CheckSceneTestHelpers.WriteWave(path, levelDb: null, seconds: 10);
        Scene scene = CreateScene(duration: 10);

        CheckSceneResponse response = await AnalyzeAsync(scene, RhythmOptions(rhythmAudioPath: path));

        Assert.Multiple(() =>
        {
            Assert.That(response.ChecksRun, Does.Contain(SceneCheckCategories.RhythmAlignment));
            SceneCheckRhythmAlignment summary = response.RhythmAlignment!;
            Assert.That(
                (summary.BeatCount, summary.OnsetCount, summary.MomentCount, summary.AlignedMomentCount),
                Is.EqualTo((0, 0, 0, 0))
            );
            Assert.That(response.Findings.Any(f => f.Code == SceneCheckCodes.CutOffBeat), Is.False);
            Assert.That(response.Warnings, Has.Some.Contains("no beats or onsets"));
        });
    }

    [Test]
    public async Task Rhythm_source_arguments_are_rejected_by_target_name_and_unreadable_audio_is_warned()
    {
        string path = Path.Combine(_directory, "clicks-120.wav");
        CheckSceneTestHelpers.WriteClickTrack(path, 120, 4);
        Scene scene = CreateScene(duration: 4);
        Element sound = AddClickSound(scene, path, 0, 4);
        Element visual = CheckSceneTestHelpers.AddElement(scene, 0, 4);
        visual.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(160, 90, Colors.White));
        Element disabled = AddClickSound(scene, path, 0, 4);
        disabled.IsEnabled.Value = false;
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), decoders: _decoders);

        await AssertRejected(tools.CheckScene(rhythmElementId: Guid.NewGuid().ToString()), "rhythmElementId");
        await AssertRejected(tools.CheckScene(rhythmElementId: visual.Id.Value.ToString()), "rhythmElementId");
        await AssertRejected(tools.CheckScene(rhythmElementId: disabled.Id.Value.ToString()), "rhythmElementId");
        await AssertRejected(
            tools.CheckScene(rhythmElementId: sound.Id.Value.ToString(), rhythmAudioPath: path),
            "rhythmAudioPath"
        );

        string missing = Path.Combine(_directory, "missing.wav");
        ToolResult<CheckSceneResponse> missingResult = await tools.CheckScene(
            rhythmAudioPath: missing,
            checks: [SceneCheckCategories.RhythmAlignment]
        );
        Assert.That(
            (missingResult.Error?.Code, missingResult.Error?.Target),
            Is.EqualTo((ErrorCode.MediaNotFound, Path.GetFullPath(missing)))
        );

        string unreadable = Path.Combine(_directory, "unreadable.wav");
        await File.WriteAllTextAsync(unreadable, "not audio");
        ToolResult<CheckSceneResponse> unreadableResult = await tools.CheckScene(
            rhythmAudioPath: unreadable,
            checks: [SceneCheckCategories.RhythmAlignment]
        );
        Assert.That(unreadableResult.Error?.Code, Is.EqualTo(ErrorCode.CodecUnavailable));

        string broken = Path.Combine(_directory, "broken.wav");
        Scene brokenScene = CreateScene(duration: 4);
        Element brokenSound = AddClickSound(brokenScene, broken, 0, 4);
        using var brokenSession = new AgentToolkitTestSession(brokenScene);
        RenderTools brokenTools = TestRenderTools.Create(brokenSession.CreateManager(), decoders: _decoders);
        ToolResult<CheckSceneResponse> brokenResult = await brokenTools.CheckScene(
            rhythmElementId: brokenSound.Id.Value.ToString(),
            checks: [SceneCheckCategories.RhythmAlignment]
        );
        Assert.Multiple(() =>
        {
            Assert.That(brokenResult.IsSuccess, Is.True, brokenResult.Error?.Message);
            Assert.That(brokenResult.Value!.ChecksRun, Does.Not.Contain(SceneCheckCategories.RhythmAlignment));
            Assert.That(brokenResult.Value.RhythmAlignment, Is.Null);
            Assert.That(brokenResult.Value.Warnings, Has.Some.Contains("could not read the source Element's audio"));
        });

        static async Task AssertRejected(ValueTask<ToolResult<CheckSceneResponse>> call, string target)
        {
            ToolError? error = (await call).Error;
            Assert.That((error?.Code, error?.Target), Is.EqualTo((ErrorCode.ValidationRejected, target)));
        }
    }

    [Test]
    public async Task Default_check_scene_with_no_rhythm_source_omits_rhythm_alignment_without_a_warning()
    {
        Scene scene = CreateScene(duration: 1);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), decoders: _decoders);

        ToolResult<CheckSceneResponse> result = await tools.CheckScene(sampleIntervalSeconds: 0.5, maxSamples: 2);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(result.Value!.ChecksRun, Does.Not.Contain(SceneCheckCategories.RhythmAlignment));
            Assert.That(result.Value.RhythmAlignment, Is.Null);
            Assert.That(result.Value.Warnings, Has.None.Contains("rhythm"));
        });
    }

    [Test]
    public async Task Mcp_server_round_trips_motion_opening_and_rhythm_summaries()
    {
        string directory = TestWorkspace.CreateDirectory();
        string path = Path.Combine(directory, "clicks-120.wav");
        CheckSceneTestHelpers.WriteClickTrack(path, 120, 4);
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        McpClient client = server.Client;
        CallToolResult create = await client.CallToolAsync(
            "create_project",
            new Dictionary<string, object?>
            {
                ["path"] = Path.Combine(directory, "check.bep"),
                ["width"] = 32,
                ["height"] = 18,
                ["frameRate"] = 30,
                ["duration"] = "00:00:04",
            }
        );
        Assert.That(ToolResultReader.Read<object>(create).IsSuccess, Is.True);

        CallToolResult result = await client.CallToolAsync(
            "check_scene",
            new Dictionary<string, object?>
            {
                ["checks"] = new[]
                {
                    SceneCheckCategories.MotionEasings,
                    SceneCheckCategories.OpeningMotion,
                    SceneCheckCategories.RhythmAlignment,
                },
                ["rhythmAudioPath"] = path,
                ["sampleIntervalSeconds"] = 1,
            }
        );

        ToolResult<CheckSceneResponse> read = ToolResultReader.Read<CheckSceneResponse>(result);
        Assert.Multiple(() =>
        {
            Assert.That(read.IsSuccess, Is.True, read.Error?.Message);
            Assert.That(
                read.Value!.ChecksRun,
                Is.EquivalentTo(
                    new[]
                    {
                        SceneCheckCategories.MotionEasings,
                        SceneCheckCategories.OpeningMotion,
                        SceneCheckCategories.RhythmAlignment,
                    }
                )
            );
            Assert.That(read.Value.MotionEasings, Is.Not.Null);
            Assert.That(read.Value.OpeningMotion, Is.Not.Null);
            Assert.That(read.Value.RhythmAlignment, Is.Not.Null);
            Assert.That(read.Value.RhythmAlignment!.Sections, Is.Not.Empty);
            Assert.That(read.Value.RhythmAlignment.BeatCount, Is.GreaterThan(0));
        });
    }

    [Test]
    public async Task Rhythm_alignment_measures_only_the_checked_window()
    {
        string path = Path.Combine(_directory, "clicks.wav");
        CheckSceneTestHelpers.WriteClickTrack(path, Bpm, 60);
        Scene scene = CreateScene(duration: 60, startSeconds: 10);
        double[] allClicks = FileClickTimes(Bpm, 60, 1, 4);
        double[] inWindow = [.. allClicks.Where(time => time >= 10 && time < 30)];
        foreach (double click in inWindow)
        {
            AddCut(scene, click, 0.2);
        }

        AddCut(scene, 5.0, 0.2);
        AddCut(scene, 31.0, 0.2);

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            new SceneCheckOptions
            {
                Checks = [SceneCheckCategories.RhythmAlignment],
                RhythmAudioPath = path,
                StartSeconds = 10,
                DurationSeconds = 20,
            }
        );

        Assert.Multiple(() =>
        {
            SceneCheckRhythmAlignment summary = response.RhythmAlignment!;
            Assert.That(
                summary.Sections.Select(section => (section.StartSeconds, section.EndSeconds)),
                Is.EqualTo(new[] { (10d, 25d), (25d, 30d) })
            );
            Assert.That(summary.MomentCount, Is.EqualTo(inWindow.Length));
            Assert.That(summary.AlignedMomentCount, Is.EqualTo(inWindow.Length));
            Assert.That(response.Findings.Any(f => f.Code == SceneCheckCodes.CutOffBeat), Is.False);
        });
    }

    [Test]
    public async Task Cuts_beside_the_window_edges_are_compared_with_beats_just_outside_it()
    {
        const double late = 0.133;
        string path = Path.Combine(_directory, "clicks.wav");
        CheckSceneTestHelpers.WriteClickTrack(path, Bpm, 60);
        double[] clicks = FileClickTimes(Bpm, 60, 1, 4);
        double before = clicks.First(time => time > 10);
        double after = clicks.First(time => time > 30);
        double windowStart = before + 0.1;
        double windowEnd = after - 0.1;

        Scene scene = CreateScene(duration: 60, startSeconds: 10);
        AddCut(scene, before + late, 0.2);
        AddCut(scene, after - late, 0.2);
        SceneCheckOptions options = new()
        {
            Checks = [SceneCheckCategories.RhythmAlignment],
            RhythmAudioPath = path,
            StartSeconds = windowStart,
            DurationSeconds = windowEnd - windowStart,
        };

        CheckSceneResponse strict = await AnalyzeAsync(scene, options);
        CheckSceneResponse tolerant = await AnalyzeAsync(scene, options with { BeatToleranceMilliseconds = 200 });

        SceneCheckFinding[] findings = [.. strict.Findings.Where(f => f.Code == SceneCheckCodes.CutOffBeat)];
        Assert.Multiple(() =>
        {
            Assert.That(findings, Has.Length.EqualTo(2));
            Assert.That(findings[0].DeltaMilliseconds, Is.EqualTo(late * 1000).Within(20));
            Assert.That(findings[1].DeltaMilliseconds, Is.EqualTo(-late * 1000).Within(20));
            Assert.That(tolerant.RhythmAlignment!.AlignedMomentCount, Is.EqualTo(2));
            Assert.That(tolerant.Findings.Any(f => f.Code == SceneCheckCodes.CutOffBeat), Is.False);
            Assert.That(
                strict.RhythmAlignment!.BeatCount,
                Is.EqualTo((int)Math.Round((after - before) / BeatInterval) - 1)
            );
        });
    }

    private Scene CreateScene(double duration, double startSeconds = 0)
    {
        Scene scene = CheckSceneTestHelpers.CreateScene(_directory, 160, 90, duration, startSeconds);
        scene.SampleRate.Value = CheckSceneTestHelpers.SampleRate;
        return scene;
    }

    private static Element AddClickSound(
        Scene scene,
        string path,
        double windowStart,
        double length,
        double offsetSeconds = 0,
        float speed = 100
    )
    {
        Element element = CheckSceneTestHelpers.AddElement(scene, scene.Start.Value.ToSeconds() + windowStart, length);
        var source = new SoundSource();
        source.ReadFrom(new Uri(path));
        var sound = new SourceSound { Source = { Value = source } };
        sound.OffsetPosition.Value = MediaTime.FromSeconds(offsetSeconds);
        sound.Speed.Value = speed;
        element.AddObject(sound);
        return element;
    }

    private static Element AddCut(Scene scene, double windowSeconds, double length, int layer = 0)
    {
        Element element = CheckSceneTestHelpers.AddElement(
            scene,
            scene.Start.Value.ToSeconds() + windowSeconds,
            length
        );
        element.ZIndex.Value = layer;
        element.AddObject(CheckSceneTestHelpers.CreateFullFrameRect(32, 18, Colors.White));
        return element;
    }

    private static double[] ElementClickTimes(
        double bpm,
        double offsetSeconds,
        float speed,
        double soundStart,
        double soundLength,
        double fileDuration,
        double sceneDuration,
        int firstBeat = 1,
        int beatStep = 4
    )
    {
        double interval = 60.0 / bpm;
        var times = new List<double>();
        for (int beat = firstBeat; ; beat += beatStep)
        {
            double fileTime = beat * interval;
            if (fileTime >= fileDuration - 1e-9)
            {
                break;
            }

            if (fileTime < offsetSeconds - 1e-9)
            {
                continue;
            }

            double windowTime = soundStart + ((fileTime - offsetSeconds) * 100.0 / speed);
            if (
                windowTime < soundStart - 1e-9
                || windowTime > soundStart + soundLength + 1e-9
                || windowTime >= sceneDuration - 1e-9
                || fileTime > offsetSeconds + (soundLength * speed / 100.0) + 1e-9
            )
            {
                continue;
            }

            times.Add(windowTime);
        }

        return [.. times];
    }

    private static double[] FileClickTimes(double bpm, double fileDuration, int firstBeat = 1, int beatStep = 4)
    {
        double interval = 60.0 / bpm;
        var times = new List<double>();
        for (int beat = firstBeat; ; beat += beatStep)
        {
            double time = beat * interval;
            if (time >= fileDuration - 1e-9)
            {
                break;
            }

            times.Add(time);
        }

        return [.. times];
    }

    private static SceneCheckOptions RhythmOptions(Guid? rhythmElementId = null, string? rhythmAudioPath = null) =>
        new()
        {
            Checks = [SceneCheckCategories.RhythmAlignment],
            RhythmElementId = rhythmElementId,
            RhythmAudioPath = rhythmAudioPath,
        };

    private void WriteToneWithClick(string path, double seconds, double clickSeconds)
    {
        int sampleRate = CheckSceneTestHelpers.SampleRate;
        int sampleCount = checked((int)Math.Round(seconds * sampleRate));
        var samples = new float[sampleCount];
        for (int index = 0; index < sampleCount; index++)
        {
            samples[index] = (float)(0.2 * Math.Sin(2 * Math.PI * 1000 * index / sampleRate));
        }

        int clickStart = checked((int)Math.Round(clickSeconds * sampleRate));
        const int clickLength = 144;
        for (int offset = 0; offset < clickLength && clickStart + offset < sampleCount; offset++)
        {
            samples[clickStart + offset] += (float)(1d - (offset / (double)clickLength));
        }

        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2));
        foreach (float sample in samples)
        {
            writer.WriteSample(sample);
            writer.WriteSample(sample);
        }
    }

    private async ValueTask<CheckSceneResponse> AnalyzeAsync(Scene scene, SceneCheckOptions options) =>
        await CheckSceneTestHelpers.AnalyzeAsync(_decoders, scene, options);
}
