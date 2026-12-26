using System.Text.Json;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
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
public sealed class CheckSceneTests
{
    private const int SampleRate = 48000;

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
    public async Task Text_bounds_report_direct_and_nested_text_outside_frame_and_title_safe()
    {
        Scene scene = CreateScene(160, 90, 1);
        Element element = AddElement(scene, 0, 1);

        TextBlock outside = CreateText("MMMM", 32, AlignmentX.Left, AlignmentY.Top, 150, 0);
        TextBlock safe = CreateText("AB", 12, AlignmentX.Left, AlignmentY.Top, 2, 2);
        element.AddObject(outside);
        element.AddObject(safe);

        var nested = CreateText("MMMM", 32, AlignmentX.Left, AlignmentY.Top, 0, 0);
        var group = new DrawableGroup();
        group.Children.Add(nested);
        group.Transform.Value = new TranslateTransform(150, 0);
        Element groupElement = AddElement(scene, 0, 1);
        groupElement.AddObject(group);

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.TextBounds], SampleIntervalSeconds = 0.5 }
        );

        SceneCheckFinding[] outsideFrame =
        [
            .. response.Findings.Where(item => item.Code == SceneCheckCodes.TextOutsideFrame),
        ];
        SceneCheckFinding[] outsideSafe =
        [
            .. response.Findings.Where(item => item.Code == SceneCheckCodes.TextOutsideTitleSafe),
        ];
        Assert.Multiple(() =>
        {
            Assert.That(outsideFrame.Select(item => item.ObjectId), Does.Contain(outside.Id.Value.ToString()));
            Assert.That(outsideFrame.Select(item => item.ObjectId), Does.Contain(nested.Id.Value.ToString()));
            Assert.That(outsideSafe.Select(item => item.ObjectId), Does.Contain(safe.Id.Value.ToString()));
            Assert.That(outsideSafe.Select(item => item.ObjectId), Does.Not.Contain(outside.Id.Value.ToString()));
            Assert.That(outsideFrame.All(item => item.SampleCount is > 1 && !item.SingleSample), Is.True);
            Assert.That(response.UnmeasuredObjects, Is.Empty);
        });
    }

    [Test]
    public async Task Text_overlap_is_reported_only_while_both_text_bounds_intersect()
    {
        Scene scene = CreateScene(160, 90, 1);
        Element element = AddElement(scene, 0, 1);
        TextBlock first = CreateText("MMMM", 32);
        TextBlock second = CreateText("MMMM", 32, translateX: 4);
        element.AddObject(first);
        element.AddObject(second);

        CheckSceneResponse overlapping = await AnalyzeAsync(
            scene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.TextOverlap], SampleIntervalSeconds = 0.5 }
        );

        SceneCheckFinding overlap = overlapping.Findings.Single(item => item.Code == SceneCheckCodes.TextOverlap);
        Assert.Multiple(() =>
        {
            Assert.That(
                new[] { overlap.ElementId, overlap.ObjectId, overlap.RelatedElementId, overlap.RelatedObjectId },
                Is.EquivalentTo(
                    new[]
                    {
                        element.Id.Value.ToString(),
                        element.Id.Value.ToString(),
                        first.Id.Value.ToString(),
                        second.Id.Value.ToString(),
                    }
                )
            );
            Assert.That(overlap.SampleCount, Is.GreaterThan(1));
            Assert.That(overlap.SingleSample, Is.False);
            Assert.That(overlap.Bounds, Is.Not.Null);
        });

        TextBlock separated = CreateText("MMMM", 32, translateX: 200);
        element.AddObject(separated);

        CheckSceneResponse notOverlapping = await AnalyzeAsync(
            scene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.TextOverlap], SampleIntervalSeconds = 0.5 }
        );

        Assert.That(
            notOverlapping.Findings.Any(item =>
                item.Code == SceneCheckCodes.TextOverlap
                && (
                    item.ObjectId == separated.Id.Value.ToString()
                    || item.RelatedObjectId == separated.Id.Value.ToString()
                )
            ),
            Is.False
        );
    }

    [Test]
    public async Task Text_overlap_marks_a_single_sample_and_ignore_ids_remove_intended_overlaps()
    {
        Scene scene = CreateScene(160, 90, 1);
        Element element = AddElement(scene, 0, 1);
        TextBlock first = CreateText("MMMM", 32);
        TextBlock second = CreateText("MMMM", 32, translateX: 4);
        element.AddObject(first);
        element.AddObject(second);

        CheckSceneResponse single = await AnalyzeAsync(
            scene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.TextOverlap], MaxSamples = 1 }
        );

        SceneCheckFinding finding = single.Findings.Single(item => item.Code == SceneCheckCodes.TextOverlap);
        Assert.Multiple(() =>
        {
            Assert.That(finding.SampleCount, Is.EqualTo(1));
            Assert.That(finding.SingleSample, Is.True);
        });

        CheckSceneResponse ignored = await AnalyzeAsync(
            scene,
            new SceneCheckOptions
            {
                Checks = [SceneCheckCategories.TextOverlap],
                IgnoreIds = new HashSet<Guid> { first.Id.Value },
            }
        );

        Assert.That(ignored.Findings.Any(item => item.Code == SceneCheckCodes.TextOverlap), Is.False);
    }

    [Test]
    public async Task Text_an_effect_measures_as_the_whole_frame_is_left_unmeasured_instead_of_overlapping_everything()
    {
        Scene scene = CreateScene(160, 90, 1);
        Element element = AddElement(scene, 0, 1);
        TextBlock plain = CreateText("AB", 12, AlignmentX.Left, AlignmentY.Top, 20, 20);
        // A TransformEffect applied to its targets, the default, has no bounds before it draws, so the renderer
        // measures the text it moves as large as the whole frame.
        TextBlock targeted = CreateText("AB", 12, AlignmentX.Left, AlignmentY.Top, 100, 50);
        targeted.FilterEffect.Value = new TransformEffect { Transform = { Value = new TranslateTransform(4, 0) } };
        var grouped = CreateText("AB", 12, AlignmentX.Left, AlignmentY.Top, 60, 50);
        grouped.FilterEffect.Value = new TransformEffect { Transform = { Value = new TranslateTransform(0, 4) } };
        var group = new DrawableGroup();
        group.Children.Add(grouped);
        // The same effect applied to the content as a whole keeps the bounds, so moving that text past the frame
        // is still reported.
        TextBlock moved = CreateText("AB", 12, AlignmentX.Left, AlignmentY.Top, 20, 50);
        moved.FilterEffect.Value = new TransformEffect
        {
            Transform = { Value = new TranslateTransform(150, 0) },
            ApplyToTarget = { Value = false },
        };
        element.AddObject(plain);
        element.AddObject(targeted);
        element.AddObject(group);
        element.AddObject(moved);

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            new SceneCheckOptions
            {
                Checks = [SceneCheckCategories.TextBounds, SceneCheckCategories.TextOverlap],
                SampleIntervalSeconds = 0.5,
            }
        );

        string[] frameSized = [targeted.Id.Value.ToString(), grouped.Id.Value.ToString()];
        Assert.Multiple(() =>
        {
            Assert.That(
                response.Findings.Where(item =>
                    frameSized.Contains(item.ObjectId) || frameSized.Contains(item.RelatedObjectId)
                ),
                Is.Empty
            );
            Assert.That(
                response.Findings.Select(item => (item.Code, item.ObjectId)),
                Does.Contain((SceneCheckCodes.TextOutsideFrame, moved.Id.Value.ToString()))
            );
            Assert.That(response.UnmeasuredObjects.Select(item => item.ObjectId), Is.EquivalentTo(frameSized));
            Assert.That(
                response.UnmeasuredObjects.Select(item => item.Reason),
                Has.All.Contains("whole frame").And.All.Contains("TransformEffect")
            );
        });
    }

    [Test]
    public async Task Text_an_effect_measures_as_the_whole_frame_is_left_unmeasured_while_a_clip_transition_draws_it()
    {
        // The transition draws both sides itself from 0.5 s to the cut, so the texts have no entries of their own.
        Scene scene = CreateScene(160, 90, 2);
        Element outgoing = AddElement(scene, 0, 1);
        TextBlock targeted = CreateText("AB", 12, AlignmentX.Left, AlignmentY.Top, 100, 50);
        targeted.FilterEffect.Value = new TransformEffect { Transform = { Value = new TranslateTransform(4, 0) } };
        outgoing.AddObject(targeted);
        outgoing.ExitTransition.Value = new CrossDissolveTransition();
        Element incoming = AddElement(scene, 1, 1);
        incoming.AddObject(CreateText("CD", 12, AlignmentX.Left, AlignmentY.Top, 20, 20));

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            new SceneCheckOptions
            {
                Checks = [SceneCheckCategories.TextBounds, SceneCheckCategories.TextOverlap],
                SampleIntervalSeconds = 0.25,
            }
        );

        Assert.Multiple(() =>
        {
            Assert.That(response.Findings, Is.Empty);
            Assert.That(
                response.UnmeasuredObjects.Select(item => item.ObjectId),
                Is.EqualTo(new[] { targeted.Id.Value.ToString() })
            );
        });
    }

    [Test]
    public async Task Reading_time_compares_cjk_characters_and_words_with_the_elements_visible_duration()
    {
        Scene scene = CreateScene(160, 90, 5);
        Element japaneseShort = AddElement(scene, 0, 0.5);
        TextBlock japanese = CreateText("あいうえ", 32);
        japaneseShort.AddObject(japanese);

        Element englishShort = AddElement(scene, 0.5, 0.5);
        TextBlock english = CreateText("one two three", 24);
        englishShort.AddObject(english);

        Element longEnough = AddElement(scene, 1, 2);
        TextBlock longText = CreateText("十分な時間です", 24);
        longEnough.AddObject(longText);

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.ReadingTime] }
        );

        string[] flagged =
        [
            .. response
                .Findings.Where(item => item.Code == SceneCheckCodes.TextReadingTime)
                .Select(item => item.ObjectId!),
        ];
        Assert.Multiple(() =>
        {
            Assert.That(flagged, Does.Contain(japanese.Id.Value.ToString()));
            Assert.That(flagged, Does.Contain(english.Id.Value.ToString()));
            Assert.That(flagged, Does.Not.Contain(longText.Id.Value.ToString()));
            SceneCheckFinding japaneseFinding = response.Findings.Single(item =>
                item.ObjectId == japanese.Id.Value.ToString()
            );
            Assert.That(japaneseFinding.Reference, Does.Contain("4 CJK characters per second"));
            SceneCheckFinding englishFinding = response.Findings.Single(item =>
                item.ObjectId == english.Id.Value.ToString()
            );
            Assert.That(englishFinding.Reference, Does.Contain("0.3 s per word"));
        });
    }

    [Test]
    public async Task Reading_time_uses_the_elements_full_duration_when_checking_a_narrow_window()
    {
        Scene scene = CreateScene(160, 90, 5);
        Element element = AddElement(scene, 0, 5);
        TextBlock text = CreateText("あいうえ", 32);
        element.AddObject(text);

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.ReadingTime], DurationSeconds = 0.5 }
        );

        Assert.That(response.Findings.Any(item => item.Code == SceneCheckCodes.TextReadingTime), Is.False);
    }

    [Test]
    public async Task Blank_frames_report_an_empty_first_frame_and_a_short_gap_between_cuts()
    {
        Scene scene = CreateScene(160, 90, 3);
        Element first = AddElement(scene, 0.2, 1.2);
        first.AddObject(CreateFullFrameRect(160, 90, Colors.White));
        Element second = AddElement(scene, 1.5, 1.5);
        second.AddObject(CreateFullFrameRect(160, 90, Colors.White));

        // A full-length audio-only soundtrack must not hide the short visual gap between cuts.
        Element soundtrack = AddElement(scene, 0, 3);
        soundtrack.AddObject(new SourceSound());

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.BlankFrames], SampleIntervalSeconds = 0.25 }
        );

        SceneCheckFinding firstFrame = response.Findings.Single(item => item.Code == SceneCheckCodes.FirstFrameEmpty);
        SceneCheckFinding[] blanks = [.. response.Findings.Where(item => item.Code == SceneCheckCodes.BlankSpan)];
        Assert.Multiple(() =>
        {
            Assert.That(firstFrame.TimeRange, Is.EqualTo(new SceneCheckTimeRange(0, 0)));
            Assert.That(firstFrame.SingleSample, Is.True);
            // The 0.1 s gap between 1.4 s and 1.5 s falls between grid samples; its midpoint was added.
            Assert.That(blanks, Has.Length.EqualTo(1));
            Assert.That(blanks[0].TimeRange.StartSeconds, Is.EqualTo(1.45).Within(0.001));
            Assert.That(blanks[0].TimeRange.EndSeconds, Is.EqualTo(1.45).Within(0.001));
            Assert.That(blanks[0].SingleSample, Is.True);
        });
    }

    [Test]
    public async Task Static_stretches_are_reported_for_a_static_scene_but_not_for_animation_or_blank_frames()
    {
        Scene staticScene = CreateScene(160, 90, 4);
        Element staticElement = AddElement(staticScene, 0, 4);
        staticElement.AddObject(CreateFullFrameRect(160, 90, Colors.White));

        Scene animatedScene = CreateScene(160, 90, 4);
        for (int index = 0; index < 4; index++)
        {
            Element element = AddElement(animatedScene, index, 1);
            element.AddObject(
                CreateFullFrameRect(
                    160,
                    90,
                    index switch
                    {
                        0 => Colors.Red,
                        1 => Colors.Blue,
                        2 => Colors.Lime,
                        _ => Color.FromRgb(240, 200, 40),
                    }
                )
            );
        }

        Scene blankScene = CreateScene(160, 90, 4);

        CheckSceneResponse staticResult = await AnalyzeAsync(
            staticScene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.StaticStretches], SampleIntervalSeconds = 1 }
        );
        CheckSceneResponse animatedResult = await AnalyzeAsync(
            animatedScene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.StaticStretches], SampleIntervalSeconds = 1 }
        );
        CheckSceneResponse blankResult = await AnalyzeAsync(
            blankScene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.StaticStretches], SampleIntervalSeconds = 1 }
        );

        Assert.Multiple(() =>
        {
            SceneCheckFinding stretch = staticResult.Findings.Single(item =>
                item.Code == SceneCheckCodes.StaticStretch
            );
            Assert.That(stretch.TimeRange.EndSeconds - stretch.TimeRange.StartSeconds, Is.GreaterThanOrEqualTo(3));
            Assert.That(animatedResult.Findings.Any(item => item.Code == SceneCheckCodes.StaticStretch), Is.False);
            Assert.That(blankResult.Findings.Any(item => item.Code == SceneCheckCodes.StaticStretch), Is.False);
        });
    }

    [Test]
    public async Task Missing_audio_is_reported_without_stopping_text_bounds_checks()
    {
        Scene scene = CreateScene(160, 90, 2);
        Element audioElement = AddElement(scene, 0, 2);
        var source = new SoundSource();
        source.ReadFrom(new Uri(Path.Combine(_directory, "missing.wav")));
        var sound = new SourceSound { Source = { Value = source } };
        audioElement.AddObject(sound);

        Element textElement = AddElement(scene, 0, 2);
        TextBlock outside = CreateText("MMMM", 32, AlignmentX.Left, AlignmentY.Top, 150, 0);
        textElement.AddObject(outside);

        CheckSceneResponse response = await AnalyzeAsync(
            scene,
            new SceneCheckOptions
            {
                Checks = [SceneCheckCategories.Audio, SceneCheckCategories.TextBounds],
                SampleIntervalSeconds = 1,
            }
        );

        SceneCheckFinding missing = response.Findings.Single(item =>
            item.Code == SceneCheckCodes.AudioMissingOrUnreadable
        );
        Assert.Multiple(() =>
        {
            Assert.That(missing.ElementId, Is.EqualTo(audioElement.Id.Value.ToString()));
            Assert.That(missing.ObjectId, Is.EqualTo(sound.Id.Value.ToString()));
            Assert.That(response.Findings.Select(item => item.Code), Does.Contain(SceneCheckCodes.TextOutsideFrame));
            Assert.That(response.Findings.Select(item => item.ObjectId), Does.Contain(outside.Id.Value.ToString()));
        });
    }

    [Test]
    public async Task Silent_and_audible_audio_clips_are_distinguished()
    {
        Scene silentScene = CreateAudioScene("silent", levelDb: null, seconds: 2);
        Scene audibleScene = CreateAudioScene("audible", levelDb: -14, seconds: 2);

        CheckSceneResponse silent = await AnalyzeAsync(
            silentScene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.Audio] }
        );
        CheckSceneResponse audible = await AnalyzeAsync(
            audibleScene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.Audio] }
        );

        SceneCheckFinding finding = silent.Findings.Single(item => item.Code == SceneCheckCodes.AudioClipSilent);
        Element silentElement = silentScene.Children.Single();
        EngineObject silentSound = silentElement.Objects.Single();
        Assert.Multiple(() =>
        {
            Assert.That(finding.ElementId, Is.EqualTo(silentElement.Id.Value.ToString()));
            Assert.That(finding.ObjectId, Is.EqualTo(silentSound.Id.Value.ToString()));
            Assert.That(silent.SampleCount, Is.EqualTo(0));
            Assert.That(audible.Findings.Any(item => item.Code == SceneCheckCodes.AudioClipSilent), Is.False);
        });

        CheckSceneResponse ignoredAudio = await AnalyzeAsync(
            silentScene,
            new SceneCheckOptions
            {
                Checks = [SceneCheckCategories.Audio],
                IgnoreIds = new HashSet<Guid> { silentSound.Id.Value },
            }
        );
        Assert.That(ignoredAudio.Findings.Any(item => item.Code == SceneCheckCodes.AudioClipSilent), Is.False);

        // Ignoring a SoundGroup suppresses silence findings from its nested sources too.
        Scene groupedScene = CreateScene(160, 90, 2);
        groupedScene.SampleRate.Value = SampleRate;
        string groupedPath = Path.Combine(_directory, "grouped-silent.wav");
        WriteWave(groupedPath, levelDb: null, seconds: 2);
        Element groupedElement = AddElement(groupedScene, 0, 2);
        var silentSource = new SoundSource();
        silentSource.ReadFrom(new Uri(groupedPath));
        var groupedSound = new SourceSound { Source = { Value = silentSource } };
        var soundGroup = new SoundGroup();
        soundGroup.Children.Add(groupedSound);
        groupedElement.AddObject(soundGroup);

        CheckSceneResponse ignoredGroup = await AnalyzeAsync(
            groupedScene,
            new SceneCheckOptions
            {
                Checks = [SceneCheckCategories.Audio],
                IgnoreIds = new HashSet<Guid> { soundGroup.Id.Value },
            }
        );
        Assert.That(ignoredGroup.Findings.Any(item => item.Code == SceneCheckCodes.AudioClipSilent), Is.False);

        // Disabled audio objects must not produce silence findings.
        groupedSound.IsEnabled.Value = false;
        CheckSceneResponse disabledAudio = await AnalyzeAsync(
            groupedScene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.Audio] }
        );
        Assert.That(disabledAudio.Findings.Any(item => item.Code == SceneCheckCodes.AudioClipSilent), Is.False);
    }

    [Test]
    public async Task Checks_run_only_the_requested_categories()
    {
        Scene outsideScene = CreateScene(160, 90, 1);
        Element outsideElement = AddElement(outsideScene, 0, 1);
        outsideElement.AddObject(CreateText("MMMM", 32, AlignmentX.Left, AlignmentY.Top, 150, 0));

        Scene blankScene = CreateScene(160, 90, 1);

        CheckSceneResponse blankOnly = await AnalyzeAsync(
            outsideScene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.BlankFrames], SampleIntervalSeconds = 0.5 }
        );
        CheckSceneResponse textOnly = await AnalyzeAsync(
            blankScene,
            new SceneCheckOptions { Checks = [SceneCheckCategories.TextBounds], SampleIntervalSeconds = 0.5 }
        );

        Assert.Multiple(() =>
        {
            Assert.That(blankOnly.ChecksRun, Is.EqualTo(new[] { SceneCheckCategories.BlankFrames }));
            Assert.That(blankOnly.Findings.Any(item => item.Code == SceneCheckCodes.TextOutsideFrame), Is.False);
            Assert.That(textOnly.ChecksRun, Is.EqualTo(new[] { SceneCheckCategories.TextBounds }));
            Assert.That(textOnly.Findings.Any(item => item.Code == SceneCheckCodes.FirstFrameEmpty), Is.False);
        });
    }

    [Test]
    public async Task Check_scene_parameters_are_rejected_by_name()
    {
        Scene scene = CreateScene(160, 90, 1);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = TestRenderTools.Create(session.CreateManager(), decoders: _decoders);

        await AssertRejected(tools.CheckScene(startSeconds: -1), "startSeconds");
        await AssertRejected(tools.CheckScene(startSeconds: double.NaN), "startSeconds");
        await AssertRejected(tools.CheckScene(startSeconds: 1), "startSeconds");
        await AssertRejected(tools.CheckScene(startSeconds: 2), "startSeconds");
        await AssertRejected(tools.CheckScene(durationSeconds: 0), "durationSeconds");
        await AssertRejected(tools.CheckScene(sampleIntervalSeconds: 0), "sampleIntervalSeconds");
        await AssertRejected(tools.CheckScene(maxSamples: 0), "maxSamples");
        await AssertRejected(tools.CheckScene(renderScale: float.NaN), "renderScale");
        await AssertRejected(tools.CheckScene(renderScale: 0), "renderScale");
        await AssertRejected(tools.CheckScene(titleSafeScale: 0), "titleSafeScale");
        await AssertRejected(tools.CheckScene(titleSafeScale: 1.1), "titleSafeScale");
        await AssertRejected(tools.CheckScene(staticStretchMinSeconds: 0), "staticStretchMinSeconds");
        await AssertRejected(tools.CheckScene(pixelDeltaThreshold: 0), "pixelDeltaThreshold");
        await AssertRejected(tools.CheckScene(pixelDeltaThreshold: 800), "pixelDeltaThreshold");
        await AssertRejected(tools.CheckScene(foregroundLumaThreshold: -1), "foregroundLumaThreshold");
        await AssertRejected(tools.CheckScene(foregroundLumaThreshold: 300), "foregroundLumaThreshold");
        await AssertRejected(
            tools.CheckScene(staticChangedPixelRatioThreshold: 1.1),
            "staticChangedPixelRatioThreshold"
        );
        await AssertRejected(tools.CheckScene(transitionMaxSeconds: 0), "transitionMaxSeconds");
        await AssertRejected(tools.CheckScene(transitionMaxSeconds: 11), "transitionMaxSeconds");
        await AssertRejected(tools.CheckScene(transitionMaxSeconds: double.NaN), "transitionMaxSeconds");
        await AssertRejected(tools.CheckScene(silenceThresholdDb: 1), "silenceThresholdDb");
        await AssertRejected(tools.CheckScene(silenceMinDurationSeconds: 0), "silenceMinDurationSeconds");
        await AssertRejected(tools.CheckScene(openingSeconds: 0), "openingSeconds");
        await AssertRejected(tools.CheckScene(openingSeconds: 11), "openingSeconds");
        await AssertRejected(
            tools.CheckScene(openingChangedPixelRatioThreshold: 1.1),
            "openingChangedPixelRatioThreshold"
        );
        await AssertRejected(tools.CheckScene(beatToleranceMilliseconds: 0), "beatToleranceMilliseconds");
        await AssertRejected(tools.CheckScene(beatToleranceMilliseconds: 1001), "beatToleranceMilliseconds");
        await AssertRejected(tools.CheckScene(rhythmElementId: "not-a-guid"), "rhythmElementId");
        await AssertRejected(
            tools.CheckScene(rhythmElementId: "not-a-guid", rhythmAudioPath: "/tmp/rhythm.wav"),
            "rhythmAudioPath"
        );
        await AssertRejected(tools.CheckScene(checks: [SceneCheckCategories.RhythmAlignment]), "rhythmElementId");
        await AssertRejected(tools.CheckScene(rhythmAudioPath: "relative.wav"), "rhythmAudioPath");
        await AssertRejected(tools.CheckScene(checks: ["unknown"]), "checks");
        await AssertRejected(tools.CheckScene(ignoreIds: ["not-a-guid"]), "ignoreIds");

        static async Task AssertRejected(ValueTask<ToolResult<CheckSceneResponse>> call, string target)
        {
            ToolError? error = (await call).Error;
            Assert.That((error?.Code, error?.Target), Is.EqualTo((ErrorCode.ValidationRejected, target)));
        }
    }

    [Test]
    public async Task Mcp_server_round_trips_check_scene()
    {
        string workspace = TestWorkspace.CreateDirectory();
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            TestWorkspace.CreateDirectory()
        );
        McpClient client = server.Client;
        CallToolResult create = await client.CallToolAsync(
            "create_project",
            new Dictionary<string, object?>
            {
                ["path"] = Path.Combine(workspace, "check.bep"),
                ["width"] = 32,
                ["height"] = 18,
                ["frameRate"] = 30,
                ["duration"] = "00:00:02",
            }
        );
        Assert.That(ToolResultReader.Read<object>(create).IsSuccess, Is.True);

        CallToolResult result = await client.CallToolAsync(
            "check_scene",
            new Dictionary<string, object?>
            {
                ["checks"] = new[] { SceneCheckCategories.BlankFrames },
                ["sampleIntervalSeconds"] = 1,
            }
        );

        ToolResult<CheckSceneResponse> read = ToolResultReader.Read<CheckSceneResponse>(result);
        Assert.Multiple(() =>
        {
            Assert.That(read.IsSuccess, Is.True, read.Error?.Message);
            Assert.That(read.Value!.ChecksRun, Is.EqualTo(new[] { SceneCheckCategories.BlankFrames }));
            Assert.That(read.Value.Findings.Select(item => item.Code), Does.Contain(SceneCheckCodes.FirstFrameEmpty));
            Assert.That(read.Value.SampleCount, Is.GreaterThan(0));
        });
    }

    private async ValueTask<CheckSceneResponse> AnalyzeAsync(Scene scene, SceneCheckOptions options) =>
        await new SceneCheckAnalyzer(_decoders).AnalyzeAsync(scene, options, TestFonts.Manager, CancellationToken.None);

    private Scene CreateScene(int width, int height, double duration)
    {
        return new Scene(width, height, "check")
        {
            Duration = { Value = MediaTime.FromSeconds(duration) },
            Uri = new Uri(Path.Combine(_directory, "Scene.scene")),
        };
    }

    private static Element AddElement(Scene scene, double startSeconds, double lengthSeconds)
    {
        Element element = TestWorkspace.AddElement(
            scene,
            MediaTime.FromSeconds(startSeconds),
            MediaTime.FromSeconds(lengthSeconds)
        );
        return element;
    }

    private static TextBlock CreateText(
        string text,
        float size,
        AlignmentX alignmentX = AlignmentX.Center,
        AlignmentY alignmentY = AlignmentY.Center,
        float translateX = 0,
        float translateY = 0
    )
    {
        var textBlock = new TextBlock
        {
            Text = { Value = text },
            Size = { Value = size },
            Fill = { Value = new SolidColorBrush(Colors.White) },
        };
        textBlock.AlignmentX.Value = alignmentX;
        textBlock.AlignmentY.Value = alignmentY;
        if (translateX != 0 || translateY != 0)
        {
            textBlock.Transform.Value = new TranslateTransform(translateX, translateY);
        }

        return textBlock;
    }

    private static RectShape CreateFullFrameRect(int width, int height, Color color)
    {
        var rect = new RectShape
        {
            Width = { Value = width },
            Height = { Value = height },
            Fill = { Value = new SolidColorBrush(color) },
        };
        rect.AlignmentX.Value = AlignmentX.Left;
        rect.AlignmentY.Value = AlignmentY.Top;
        return rect;
    }

    private Scene CreateAudioScene(string name, double? levelDb, double seconds)
    {
        Scene scene = CreateScene(64, 64, seconds);
        scene.SampleRate.Value = SampleRate;
        string path = Path.Combine(_directory, $"{name}.wav");
        WriteWave(path, levelDb, seconds);

        Element element = AddElement(scene, 0, seconds);
        element.Name.Value = name;
        var source = new SoundSource();
        source.ReadFrom(new Uri(path));
        element.AddObject(new SourceSound { Source = { Value = source } });
        return scene;
    }

    private static void WriteWave(string path, double? levelDb, double seconds)
    {
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2));
        for (int index = 0; index < seconds * SampleRate; index++)
        {
            float sample = levelDb is { } level
                ? (float)(Math.Pow(10, level / 20) * Math.Sin(2 * Math.PI * 1000 * index / SampleRate))
                : 0;
            writer.WriteSample(sample);
            writer.WriteSample(sample);
        }
    }
}
