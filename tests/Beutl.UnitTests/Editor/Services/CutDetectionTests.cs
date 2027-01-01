using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor.Components.AutoSplitTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class CutDetectionTests
{
    private DecoderRegistry _decoders = null!;
    private CutTestDecoderInfo _decoder = null!;

    [SetUp]
    public void SetUp()
    {
        _decoders = TestMediaHelper.CreateRegistry();
        _decoder = new CutTestDecoderInfo();
        _decoders.Register(_decoder);
    }

    [TearDown]
    public void TearDown() => _decoders.Unregister(_decoder);

    private static MediaTime Seconds(double value) => MediaTime.FromSeconds(value);
    private static TimeRange Range(double start, double end) => TimeRange.FromRange(Seconds(start), Seconds(end));

    [Test]
    public async Task Detect_ThreeSolidShotsAtThirtyFps_ReportsCutsAtOneAndTwoSeconds()
    {
        using var h = new SceneHistoryHarness("cut-detection");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None);
        IReadOnlyList<MediaTime> cuts = result.GetCuts(0.3, Seconds(0.5));

        Assert.That(cuts, Has.Count.EqualTo(2));
        Assert.That(cuts[0].ToSeconds(), Is.EqualTo(1.0).Within(1.0 / 30));
        Assert.That(cuts[1].ToSeconds(), Is.EqualTo(2.0).Within(1.0 / 30));
    }

    [Test]
    public async Task Detect_TrimmedClipAtSceneSecondFive_MovesCutsToSceneTime()
    {
        using var h = new SceneHistoryHarness("cut-detection-trim");
        Element element = AddShots(h, Seconds(5), Seconds(2.5), Seconds(0.5));
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None);
        IReadOnlyList<MediaTime> cuts = result.GetCuts(0.3, Seconds(0.5));

        Assert.That(cuts, Has.Count.EqualTo(2));
        Assert.That(cuts[0].ToSeconds(), Is.EqualTo(5.5).Within(1.0 / 30));
        Assert.That(cuts[1].ToSeconds(), Is.EqualTo(6.5).Within(1.0 / 30));
    }

    [Test]
    public async Task Detect_DoubleSpeed_MapsCutsToHalfSceneTime()
    {
        using var h = new SceneHistoryHarness("cut-detection-speed");
        Element element = AddShots(h, Seconds(0), Seconds(1.5), Seconds(0), speed: 200);
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None);
        IReadOnlyList<MediaTime> cuts = result.GetCuts(0.3, Seconds(0.5));

        Assert.That(cuts, Is.EqualTo(new[] { Seconds(0.5), Seconds(1) }));
    }

    [Test]
    public async Task AnalyzeFile_WholeFile_ReportsCutsInFileTimeWithSourceFrames()
    {
        using var h = new SceneHistoryHarness("cut-detection-file");
        string path = WriteVideoFile(h, "shots.testcuts");

        CutDetectionResult result = await new CutAnalyzer(_decoders)
            .AnalyzeFileAsync(path, MediaTime.Zero, null, CancellationToken.None);
        IReadOnlyList<CutFrameScore> cuts = result.GetScoredCuts(0.3, Seconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(cuts, Has.Count.EqualTo(2));
            Assert.That(cuts[0].Time.ToSeconds(), Is.EqualTo(1.0).Within(1.0 / 30));
            Assert.That(cuts[1].Time.ToSeconds(), Is.EqualTo(2.0).Within(1.0 / 30));
            Assert.That(cuts.Select(cut => cut.SourceFrame), Is.EqualTo(new[] { 30L, 60L }));
            Assert.That(cuts.Select(cut => cut.Score), Is.All.GreaterThan(0.3));
            Assert.That(result.SampleStride, Is.EqualTo(1));
            Assert.That(result.SourceDuration, Is.EqualTo(Seconds(3)));
            Assert.That(result.SourceFrameRate, Is.EqualTo(new Rational(30, 1)));
        });
    }

    [Test]
    public async Task AnalyzeFile_Window_FindsOnlyTheCutInsideInFileTime()
    {
        using var h = new SceneHistoryHarness("cut-detection-file-window");
        string path = WriteVideoFile(h, "shots.testcuts");

        CutDetectionResult result = await new CutAnalyzer(_decoders)
            .AnalyzeFileAsync(path, Seconds(0.5), Seconds(1), CancellationToken.None);
        IReadOnlyList<CutFrameScore> cuts = result.GetScoredCuts(0.3, Seconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(result.ClipRange.Start, Is.EqualTo(Seconds(0.5)));
            Assert.That(result.ClipRange.End, Is.EqualTo(Seconds(1.5)));
            Assert.That(cuts, Has.Count.EqualTo(1));
            Assert.That(cuts[0].Time.ToSeconds(), Is.EqualTo(1.0).Within(1.0 / 30));
            Assert.That(cuts[0].SourceFrame, Is.EqualTo(30));
        });
    }

    [Test]
    public async Task AnalyzeFile_StartAtOrPastTheEnd_Throws([Values] bool pastEnd)
    {
        using var h = new SceneHistoryHarness("cut-detection-file-end");
        string path = WriteVideoFile(h, "shots.testcuts");
        MediaTime start = pastEnd ? Seconds(3.5) : Seconds(3);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await new CutAnalyzer(_decoders).AnalyzeFileAsync(path, start, null, CancellationToken.None));
    }

    [Test]
    public async Task AnalyzeFile_LongFile_ReportsStrideAndExactSourceFrames()
    {
        int[] boundaries = [10_003, 20_007, 30_001];
        _decoder.ReaderFactory = () => new CutTestReader(frameCount: 36_000, shotStarts: boundaries);
        using var h = new SceneHistoryHarness("cut-detection-file-long");
        string path = WriteVideoFile(h, "long.testcuts");
        var analyzer = new CutAnalyzer(_decoders);

        CutDetectionResult whole = await analyzer.AnalyzeFileAsync(path, MediaTime.Zero, null, CancellationToken.None);
        IReadOnlyList<CutFrameScore> cuts = whole.GetScoredCuts(0.3, Seconds(0.5));
        CutDetectionResult window = await analyzer.AnalyzeFileAsync(path,
            Seconds(boundaries[0] / 30.0 - 0.5), Seconds(1), CancellationToken.None);
        IReadOnlyList<CutFrameScore> windowCuts = window.GetScoredCuts(0.3, Seconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(whole.SampleStride, Is.GreaterThan(1));
            Assert.That(cuts.Select(cut => cut.SourceFrame), Is.EqualTo(boundaries.Select(frame => (long)frame)));
            Assert.That(window.SampleStride, Is.EqualTo(1));
            Assert.That(windowCuts, Has.Count.EqualTo(1));
            Assert.That(windowCuts[0].SourceFrame, Is.EqualTo(boundaries[0]));
            Assert.That(windowCuts[0].Time.ToSeconds(), Is.EqualTo(boundaries[0] / 30.0).Within(1.0 / 30));
        });
    }

    [Test]
    public async Task Analyze_WithATrimmedClipWindow_MapsTimelineTimesAndSourceFrames()
    {
        using var h = new SceneHistoryHarness("cut-detection-window-trim");
        Element element = AddShots(h, Seconds(5), Seconds(2.5), Seconds(0.5));
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None,
            window: Range(6, 7));
        IReadOnlyList<CutFrameScore> cuts = result.GetScoredCuts(0.3, Seconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(result.ClipRange, Is.EqualTo(Range(6, 7)));
            Assert.That(cuts, Has.Count.EqualTo(1));
            Assert.That(cuts[0].Time.ToSeconds(), Is.EqualTo(6.5).Within(1.0 / 30));
            Assert.That(cuts[0].SourceFrame, Is.EqualTo(60));
        });
    }

    [Test]
    public async Task Analyze_WithASpeedWindow_KeepsTimelineTimesAndSourceFrames()
    {
        using var h = new SceneHistoryHarness("cut-detection-window-speed");
        Element element = AddShots(h, Seconds(0), Seconds(1.5), Seconds(0), speed: 200);
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None,
            window: Range(0.25, 1.25));
        IReadOnlyList<CutFrameScore> cuts = result.GetScoredCuts(0.3, Seconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(cuts, Has.Count.EqualTo(2));
            Assert.That(cuts[0].Time.ToSeconds(), Is.EqualTo(0.5).Within(1.0 / 30));
            Assert.That(cuts[1].Time.ToSeconds(), Is.EqualTo(1.0).Within(1.0 / 30));
            Assert.That(cuts.Select(cut => cut.SourceFrame), Is.EqualTo(new[] { 30L, 60L }));
        });
    }

    [Test]
    [TestCase(false)]
    [TestCase(true)]
    public void CanAnalyze_WithAnEnabledTimeController_IsFalse(bool nested)
    {
        using var h = new SceneHistoryHarness("cut-detection-controller");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        var controller = new DrawableTimeController();
        if (nested)
        {
            var group = new DrawableGroup();
            group.Children.Add(controller);
            element.Objects.Add(group);
        }
        else
        {
            element.Objects.Add(controller);
        }

        Assert.That(CutDetectionService.CanAnalyze(h.Scene, element), Is.False);
    }

    // An extrusion takes its drawables from its own children too, so a controller there retimes the video as well.
    [Test]
    public void CanAnalyze_WithAnEnabledTimeControllerInsideAnExtrusion_IsFalse()
    {
        using var h = new SceneHistoryHarness("cut-detection-controller-extrusion");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(new DrawableTimeController());
        element.Objects.Add(extrusion);

        Assert.That(CutDetectionService.CanAnalyze(h.Scene, element), Is.False);
    }

    // A 3D scene draws the drawables on its cards, so a controller there retimes the video as well.
    [Test]
    public void CanAnalyze_WithAnEnabledTimeControllerOnACardIn3DScene_IsFalse()
    {
        using var h = new SceneHistoryHarness("cut-detection-controller-card");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        element.Objects.Add(new Scene3D
        {
            Objects = { new Group3D { Children = { new DrawableObject3D { Children = { new DrawableTimeController() } } } } }
        });

        Assert.That(CutDetectionService.CanAnalyze(h.Scene, element), Is.False);
    }

    [Test]
    public void CanAnalyze_WithADisabledTimeController_IsTrue()
    {
        using var h = new SceneHistoryHarness("cut-detection-controller-disabled");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        element.Objects.Add(new DrawableTimeController { IsEnabled = { Value = false } });

        Assert.That(CutDetectionService.CanAnalyze(h.Scene, element), Is.True);
    }

    [Test]
    public void GetCuts_StrongScoreAtClipEnd_DoesNotSuppressAValidCutInsideTheClip()
    {
        var result = new CutDetectionResult(
            [
                new CutFrameScore(Seconds(2.8), 0.6),
                new CutFrameScore(Seconds(3.0), 0.95),
            ],
            Range(0, 3),
            new Rational(30, 1));

        IReadOnlyList<MediaTime> cuts = result.GetCuts(0.3, Seconds(0.5));

        Assert.That(cuts, Is.EqualTo(new[] { Seconds(2.8) }));
    }

    [Test]
    public async Task Analyze_FrameReadFailure_ShowsErrorAndOffersNoCandidates()
    {
        using var h = new SceneHistoryHarness("cut-detection-read-failure");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        _decoder.ReaderFactory = () => new CutTestReader(failAtFrame: 10);
        using var model = new CutDetectionViewModel(h.Scene, element, h.History, new EditorConfig(), decoders: _decoders);

        await model.AnalyzeAsync();

        Assert.Multiple(() =>
        {
            Assert.That(model.CanApply.Value, Is.False);
            Assert.That(model.Candidates, Is.Empty);
            Assert.That(model.Status.Value, Does.Contain(Strings.CutDetection_NoFrames));
        });
    }

    [Test]
    public async Task Analyze_FrameReadFailure_LateProgressCallbacksDoNotOverwriteErrorStatus()
    {
        for (int i = 0; i < 20; i++)
        {
            using var h = new SceneHistoryHarness($"cut-detection-read-failure-{i}");
            Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
            _decoder.ReaderFactory = () => new CutTestReader(failAtFrame: 10);
            using var model = new CutDetectionViewModel(h.Scene, element, h.History, new EditorConfig(), decoders: _decoders);

            await model.AnalyzeAsync();
            await Task.Delay(5);

            Assert.That(model.Status.Value, Does.Contain(Strings.CutDetection_NoFrames));
        }
    }

    [Test]
    public async Task Analyze_FailureAfterASceneEditKeepsTheStaleStatus()
    {
        using var h = new SceneHistoryHarness("cut-detection-stale-failure");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        bool edited = false;
        _decoder.ReaderFactory = () => new CutTestReader(onFrameRead: frame =>
        {
            if (frame != 0 || edited) return;
            edited = true;
            element.IsVisibleInOutput.Value = false;
            // The scene edit cancels the token, but a decoder can still report its own failure afterwards. The
            // stale message must win over that failure.
            throw new InvalidOperationException("Decoder failed after the scene changed.");
        });
        using var model = new CutDetectionViewModel(h.Scene, element, h.History, new EditorConfig(), decoders: _decoders);

        await model.AnalyzeAsync();

        Assert.That(model.Status.Value, Is.EqualTo(Strings.CutDetection_Stale));
    }

    // Detection reads only the clip's file, so an edit elsewhere in the scene cannot change its result.
    [Test]
    public async Task Analyze_EditsThatDoNotReachTheClip_KeepTheResult()
    {
        using var h = new SceneHistoryHarness("cut-detection-unrelated-edit");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        Element other = h.AddElement(Seconds(4), Seconds(1), zIndex: 1);
        bool edited = false;
        _decoder.ReaderFactory = () => new CutTestReader(onFrameRead: _ =>
        {
            if (edited) return;
            edited = true;
            other.IsVisibleInOutput.Value = false;
        });
        using var model = new CutDetectionViewModel(h.Scene, element, h.History, new EditorConfig(), decoders: _decoders);

        await model.AnalyzeAsync();
        Assert.That(model.CanApply.Value, Is.True);

        h.AddElement(Seconds(6), Seconds(1), zIndex: 2);
        h.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsVideoMuted = { Value = true } });

        Assert.That(model.CanApply.Value, Is.True);
    }

    [TestCase("speed")]
    [TestCase("linked")]
    [TestCase("group")]
    [TestCase("removed")]
    [TestCase("frame rate")]
    public async Task Analyze_AChangeToWhatTheResultDependsOn_MakesItStale(string change)
    {
        using var h = new SceneHistoryHarness("cut-detection-related-edit");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        Element other = h.AddElement(Seconds(4), Seconds(1), zIndex: 1);
        if (change == "linked")
        {
            h.Scene.Groups.Add([element.Id.Value, other.Id.Value]);
        }

        using var model = new CutDetectionViewModel(h.Scene, element, h.History, new EditorConfig(), decoders: _decoders);
        await model.AnalyzeAsync();
        Assert.That(model.CanApply.Value, Is.True);

        switch (change)
        {
            case "speed":
                element.Objects.OfType<SourceVideo>().Single().Speed.Value = 200;
                break;
            case "linked":
                other.IsVisibleInOutput.Value = false;
                break;
            case "group":
                h.Scene.Groups.Add([element.Id.Value, other.Id.Value]);
                break;
            case "removed":
                h.Scene.Children.Remove(element);
                break;
            default:
                h.Scene.FrameRate.Value = new Rational(60, 1);
                break;
        }

        Assert.Multiple(() =>
        {
            Assert.That(model.CanApply.Value, Is.False);
            Assert.That(model.Status.Value, Is.EqualTo(Strings.CutDetection_Stale));
        });
    }

    [Test]
    public void GetCuts_MinimumIntervalKeepsTheStrongerOfTwoNearbyCuts()
    {
        var result = new CutDetectionResult(
            [
                new CutFrameScore(Seconds(1.0), 0.9),
                new CutFrameScore(Seconds(1.2), 0.6),
                new CutFrameScore(Seconds(2.0), 0.8),
            ],
            Range(0, 3),
            new Rational(30, 1));

        IReadOnlyList<MediaTime> cuts = result.GetCuts(0.3, Seconds(0.5));

        Assert.That(cuts, Is.EqualTo(new[] { Seconds(1.0), Seconds(2.0) }));
    }

    [Test]
    public async Task ChangingTheSettings_ReFiltersTheStoredScoresWithoutDecodingAgain()
    {
        using var h = new SceneHistoryHarness("cut-detection-filter");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        using var model = new CutDetectionViewModel(h.Scene, element, h.History, new EditorConfig(), decoders: _decoders);
        await model.AnalyzeAsync();
        Assert.That(model.Candidates, Has.Count.EqualTo(2));
        int opens = _decoder.OpenCount;

        model.Settings.MinimumMilliseconds.Value = 1500;

        Assert.Multiple(() =>
        {
            Assert.That(model.Candidates, Has.Count.EqualTo(1));
            Assert.That(_decoder.OpenCount, Is.EqualTo(opens));
        });
    }

    [Test]
    public async Task Apply_WhenOneOfSeveralIsMovedWhilePlaybackStops_ChangesNothing([Values] bool markers)
    {
        using var h = new SceneHistoryHarness("cut-detection-moved");
        Element first = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        Element second = AddShots(h, Seconds(4), Seconds(3), Seconds(0));
        var paused = new TaskCompletionSource();
        var player = new Moq.Mock<IPreviewPlayer>();
        player.SetupSequence(p => p.Pause()).Returns(Task.CompletedTask).Returns(Task.CompletedTask).Returns(paused.Task);
        var settings = new CutDetectionSettings { ModeIndex = { Value = markers ? 1 : 0 } };
        using var firstModel = new CutDetectionViewModel(h.Scene, first, h.History, new EditorConfig(), _decoders, player.Object, settings);
        using var secondModel = new CutDetectionViewModel(h.Scene, second, h.History, new EditorConfig(), _decoders, player.Object, settings);
        await firstModel.AnalyzeAsync();
        await secondModel.AnalyzeAsync();

        Task<bool> applying = firstModel.ApplyAsync([firstModel, secondModel]);
        second.Start.Value = Seconds(4.5);
        paused.SetResult();

        Assert.That(await applying, Is.False);
        Assert.That(firstModel.Status.Value, Is.EqualTo(Strings.CutDetection_Stale));
        Assert.That(h.Scene.Children, Is.EquivalentTo(new[] { first, second }));
        Assert.That(h.Scene.Markers, Is.Empty);
    }

    [Test]
    public void ApplySplit_OfSeveralElementsIsOneStep()
    {
        using var h = new SceneHistoryHarness("cut-detection-several");
        Element first = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        Element second = AddShots(h, Seconds(4), Seconds(3), Seconds(0));
        int before = h.History.UndoCount;

        bool applied = new CutDetectionService(h.History, new EditorConfig(), _decoders).ApplySplit(
            h.Scene, [new(first, [Seconds(1)]), new(second, [Seconds(5), Seconds(6)])], includeLinked: true);

        Assert.That(applied, Is.True);
        Assert.That(h.Scene.Children.Select(element => element.Start.Value).Order(),
            Is.EqualTo(new[] { Seconds(0), Seconds(1), Seconds(4), Seconds(5), Seconds(6) }));
        Assert.That(h.History.UndoCount, Is.EqualTo(before + 1));
        h.History.Undo();
        Assert.That(h.Scene.Children, Is.EquivalentTo(new[] { first, second }));
    }

    [Test]
    public async Task ApplySplit_CutsAtCandidates_AndUndoesAsOneStep()
    {
        using var h = new SceneHistoryHarness("cut-detection-apply");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);
        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None);
        IReadOnlyList<MediaTime> cuts = result.GetCuts(0.3, Seconds(0.5));
        int before = h.History.UndoCount;

        bool applied = service.ApplySplit(h.Scene, element, cuts, includeLinked: false);

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(h.Scene.Children, Has.Count.EqualTo(3));
            Assert.That(h.History.UndoCount, Is.EqualTo(before + 1));
            Assert.That(h.Scene.Children.OrderBy(e => e.Start.Value).Select(e => e.Start.Value),
                Is.EqualTo(new[] { Seconds(0), Seconds(1), Seconds(2) }));
        });

        h.History.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(h.Scene.Children, Is.EquivalentTo(new[] { element }));
            Assert.That(element.Start.Value, Is.EqualTo(Seconds(0)));
            Assert.That(element.Length.Value, Is.EqualTo(Seconds(3)));
        });
    }

    [Test]
    public async Task Analyze_WhenCancelledMidway_LeavesTheSceneUnchanged()
    {
        using var h = new SceneHistoryHarness("cut-detection-analyze-cancel");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        using var cancellation = new CancellationTokenSource();
        _decoder.ReaderFactory = () => new CutTestReader(cancellation);
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await service.AnalyzeAsync(h.Scene, element, cancellation.Token));

        Assert.That(h.Scene.Children, Is.EquivalentTo(new[] { element }));
    }

    [Test]
    public async Task ApplySplit_WithACancelledToken_LeavesTheSceneUnchanged()
    {
        using var h = new SceneHistoryHarness("cut-detection-cancel");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);
        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None);
        IReadOnlyList<MediaTime> cuts = result.GetCuts(0.3, Seconds(0.5));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.That(() => service.ApplySplit(h.Scene, element, cuts, includeLinked: false, cancellation.Token),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(h.Scene.Children, Is.EquivalentTo(new[] { element }));
    }

    [Test]
    public async Task AddMarkers_AddsOneMarkerPerCut_AndUndoesAsOneStep()
    {
        using var h = new SceneHistoryHarness("cut-detection-markers");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);
        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None);
        IReadOnlyList<MediaTime> cuts = result.GetCuts(0.3, Seconds(0.5));
        h.History.Commit("Setup");
        int before = h.History.UndoCount;

        int added = service.AddMarkers(h.Scene, cuts);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.EqualTo(2));
            Assert.That(h.Scene.Markers.Select(marker => marker.Time.Value),
                Is.EqualTo(new[] { Seconds(1), Seconds(2) }));
            Assert.That(h.History.UndoCount, Is.EqualTo(before + 1));
        });

        h.History.Undo();
        Assert.That(h.Scene.Markers, Is.Empty);
    }

    [Test]
    public async Task Detect_LongClipWithAStride_PlacesCutsOnTheExactFrame()
    {
        // 36,000 frames sample every 5th frame; none of these boundaries is a multiple of 5.
        int[] boundaries = [10_003, 20_007, 30_001];
        _decoder.ReaderFactory = () => new CutTestReader(frameCount: 36_000, shotStarts: boundaries);
        using var h = new SceneHistoryHarness("cut-detection-long");
        Element element = AddShots(h, Seconds(0), Seconds(1200), Seconds(0));
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None);
        IReadOnlyList<MediaTime> cuts = result.GetCuts(0.3, Seconds(0.5));

        Assert.That(cuts.Select(cut => cut.ToSeconds()),
            Is.EqualTo(boundaries.Select(frame => frame / 30.0)).Within(1.0 / 30));
    }

    [Test]
    public async Task Analyze_WithADisabledAndAnEnabledVideo_AnalyzesTheEnabledOne()
    {
        using var h = new SceneHistoryHarness("cut-detection-disabled-video");
        Element element = h.AddElement(Seconds(0), Seconds(3));
        // Created in reverse so a decoder open during setup cannot leave the expected file last.
        SourceVideo shown = CreateVideo(h, "shots.testcuts", MediaTime.Zero, 100);
        element.Objects.Add(CreateVideo(h, "hidden.testcuts", MediaTime.Zero, 100, enabled: false));
        element.Objects.Add(shown);
        h.History.Commit("Setup");
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        await service.AnalyzeAsync(h.Scene, element, CancellationToken.None);

        Assert.That(Path.GetFileName(_decoder.LastFile), Is.EqualTo("shots.testcuts"));
    }

    [Test]
    public void CanAnalyze_WithOnlyADisabledVideo_IsFalse()
    {
        using var h = new SceneHistoryHarness("cut-detection-only-disabled");
        Element element = h.AddElement(Seconds(0), Seconds(3));
        element.Objects.Add(CreateVideo(h, "shots.testcuts", MediaTime.Zero, 100, enabled: false));
        h.History.Commit("Setup");

        Assert.That(CutDetectionService.CanAnalyze(h.Scene, element), Is.False);
    }

    private static Element AddShots(SceneHistoryHarness h, MediaTime start, MediaTime length, MediaTime offset,
        float speed = 100)
    {
        Element element = h.AddElement(start, length);
        element.Objects.Add(CreateVideo(h, "shots.testcuts", offset, speed));
        h.History.Commit("Setup");
        return element;
    }

    [TestCase(0.5, 1.01)]
    [TestCase(0.99, 1.5)]
    public async Task Analyze_WithAWindowEdgeOffTheFrameGrid_KeepsACutBesideIt(double start, double end)
    {
        using var h = new SceneHistoryHarness("cut-detection-window-edge");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None,
            window: Range(start, end));

        Assert.That(result.GetCuts(0.3, Seconds(0.5)), Is.EqualTo(new[] { Seconds(1) }));
    }

    [Test]
    public async Task Analyze_WithALoopedWindow_MapsTheSecondPassToSourceFrames()
    {
        using var h = new SceneHistoryHarness("cut-detection-window-loop");
        Element element = AddShots(h, Seconds(0), Seconds(6), Seconds(0));
        ((SourceVideo)element.Objects.Single()).IsLoop.Value = true;
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None,
            window: Range(3.5, 5.5));
        IReadOnlyList<CutFrameScore> cuts = result.GetScoredCuts(0.3, Seconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(cuts.Select(cut => cut.Time), Is.EqualTo(new[] { Seconds(4), Seconds(5) }));
            Assert.That(cuts.Select(cut => cut.SourceFrame), Is.EqualTo(new[] { 30L, 60L }));
        });
    }

    // A container's duration also covers its audio, so a frame count derived from it can run past the last frame.
    [Test]
    public async Task AnalyzeFile_WithADeclaredLengthPastTheLastFrame_EndsAtTheLastFrame()
    {
        _decoder.ReaderFactory = () => new CutTestReader(frameCount: 150, readableFrames: 90);
        using var h = new SceneHistoryHarness("cut-detection-file-short-video");
        string path = WriteVideoFile(h, "shots.testcuts");

        CutDetectionResult result = await new CutAnalyzer(_decoders)
            .AnalyzeFileAsync(path, MediaTime.Zero, null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.SourceDuration, Is.EqualTo(Seconds(3)));
            Assert.That(result.ClipRange, Is.EqualTo(Range(0, 3)));
            Assert.That(result.GetScoredCuts(0.3, Seconds(0.5)).Select(cut => cut.SourceFrame), Is.EqualTo(new[] { 30L, 60L }));
        });
    }

    [Test]
    public async Task Analyze_WithAClipPastTheLastFrame_FindsTheCutsBeforeIt()
    {
        _decoder.ReaderFactory = () => new CutTestReader(frameCount: 150, readableFrames: 90);
        using var h = new SceneHistoryHarness("cut-detection-short-video");
        Element element = AddShots(h, Seconds(0), Seconds(5), Seconds(0));
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None);

        Assert.That(result.GetCuts(0.3, Seconds(0.5)), Is.EqualTo(new[] { Seconds(1), Seconds(2) }));
    }

    [Test]
    public async Task Analyze_WithALoopedWindowOffTheSourceFrameGrid_KeepsTheCutTime()
    {
        using var h = new SceneHistoryHarness("cut-detection-window-loop-rate");
        h.Scene.FrameRate.Value = new Rational(60, 1);
        Element element = AddShots(h, Seconds(0), Seconds(6), Seconds(0));
        ((SourceVideo)element.Objects.Single()).IsLoop.Value = true;
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None,
            window: Range(1.0 / 60, 1.5));

        Assert.That(result.GetCuts(0.3, Seconds(0.5)), Is.EqualTo(new[] { Seconds(1) }));
    }

    // Sampled five frames apart, a five-frame dissolve looks like a hard cut.
    [Test]
    public async Task AnalyzeFile_LongFileWithADissolve_ScoresNeighboringFrames()
    {
        _decoder.ReaderFactory = () => new CutTestReader(frameCount: 36_000,
            whiteShare: frame => Math.Clamp((frame - 10_000) / 5d, 0, 1));
        using var h = new SceneHistoryHarness("cut-detection-file-dissolve");
        string path = WriteVideoFile(h, "dissolve.testcuts");

        CutDetectionResult result = await new CutAnalyzer(_decoders)
            .AnalyzeFileAsync(path, MediaTime.Zero, null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.SampleStride, Is.EqualTo(5));
            Assert.That(result.GetScoredCuts(0.3, Seconds(0.5)), Is.Empty);
            Assert.That(result.GetScoredCuts(0.1, Seconds(0.5)).Single().Score, Is.EqualTo(0.2).Within(0.01));
        });
    }

    private static string WriteVideoFile(SceneHistoryHarness h, string fileName)
    {
        string path = Path.Combine(h.BasePath, fileName);
        File.WriteAllBytes(path, []);
        return path;
    }

    private static SourceVideo CreateVideo(SceneHistoryHarness h, string fileName, MediaTime offset, float speed,
        bool enabled = true)
    {
        string path = Path.Combine(h.BasePath, fileName);
        File.WriteAllBytes(path, []);
        var source = new VideoSource();
        source.ReadFrom(new Uri(path));
        return new SourceVideo
        {
            IsEnabled = { Value = enabled },
            Source = { Value = source },
            OffsetPosition = { Value = offset },
            Speed = { Value = speed },
        };
    }
}
