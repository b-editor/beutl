using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Headless.NUnit;
using Beutl.Audio;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// Regression for the telemetry ArgumentOutOfRangeException('length') crash: sub-frame original
// durations and zero-pixel resizes used to reach Scene.MoveChild and escape the async-void handler.
// The service now floors every request to one frame.
[TestFixture]
public class SubFrameResizeClampTests
{
    private static string? s_tempDir;

    // 10 ms: positive, but 0.3 frames at the 30 fps project rate, so FloorToRate(30) == 0.
    private static readonly MediaTime SubFrameAudioDuration = MediaTime.FromSeconds(0.01);

    private static readonly MediaTime OneFrameAt30 = MediaTime.FromFrames(1, new Rational(30));

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        try
        {
            if (s_tempDir != null && Directory.Exists(s_tempDir))
                Directory.Delete(s_tempDir, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort cleanup of the temp fixture; a leftover directory must not fail the run.
        }
    }

    // ElementViewModel.OnChangeToOriginalDuration -> ElementResizeService.Resize -> Scene.MoveChild.
    [AvaloniaTest]
    public async Task ChangeToOriginalDuration_SubFrameMedia_ClampsToOneFrameWithoutCrashing()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("original-duration-subframe");
        TestShell.EnsureDecoder<SubFrameDecoderInfo>();

        string path = CreateSubFrameAudioFile();
        var soundSource = new SoundSource();
        soundSource.ReadFrom(new Uri(path));

        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        ElementAddResult added = await adder.AddAsync(
            [
                new ElementDescription(
                    Start: MediaTime.Zero,
                    Length: MediaTime.FromSeconds(1),
                    Layer: 0,
                    Source: new ElementSource.EngineObject(() => new SourceSound { Source = { Value = soundSource } })
                ),
            ],
            CancellationToken.None
        );
        Assert.That(added.IsSuccess, Is.True);
        HeadlessTestHelpers.Settle();

        Element element = editor.Scene.Children.Single();
        var timeline = editor.FindToolTab<TimelineTabViewModel>();
        Assert.That(timeline, Is.Not.Null, "The editor must open with a timeline tool tab.");
        var viewModel = timeline!.GetViewModelFor(element);
        Assert.That(viewModel, Is.Not.Null, "The timeline must create an ElementViewModel for the clip.");

        // Preconditions that used to make the crash deterministic:
        // the original duration resolves, is positive, but floors to zero frames.
        Assert.That(viewModel!.HasOriginalDuration(), Is.True);
        MediaTime? original = SlippableMedia.GetOriginalDuration(element, TestShell.Decoders);
        Assert.That(original, Is.EqualTo(SubFrameAudioDuration));
        Assert.That(
            original!.Value.RoundToFrame(new Rational(30), MidpointRounding.ToNegativeInfinity),
            Is.EqualTo(MediaTime.Zero),
            "The scenario requires an original duration shorter than one project frame."
        );
        Assert.That(timeline.IsRippleEnabled.Value, Is.False, "The telemetry crash is the non-ripple path.");

        viewModel.ChangeToOriginalDuration.Execute();

        Exception? surfaced = null;
        try
        {
            HeadlessTestHelpers.Settle(4);
        }
        catch (Exception ex)
        {
            surfaced = Unwrap(ex);
        }

        Assert.That(
            surfaced,
            Is.Null,
            $"The resize must be clamped at the service boundary instead of escaping to the dispatcher, but got: {surfaced}"
        );
        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(
                element.Length.Value,
                Is.EqualTo(OneFrameAt30),
                "the sub-frame original duration is floored to one frame at the project rate"
            );
        });
    }

    // OnBorderPointerReleased -> Resize -> MoveChild: the pointer-release resize submits Width/BorderMargin
    // pixels rounded to frames, so a clip whose visual width rounds to zero frames submits length == 0
    // through SubmitViewModelChanges.
    [AvaloniaTest]
    public async Task SubmitViewModelChanges_ZeroPixelWidth_ClampsToOneFrameWithoutCrashing()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("resize-zero-width");

        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        ElementAddResult added = await adder.AddAsync(
            [
                new ElementDescription(
                    Start: MediaTime.FromSeconds(1),
                    Length: MediaTime.FromSeconds(2),
                    Layer: 0,
                    Source: new ElementSource.EngineObject(() => new Beutl.Graphics.Shapes.RectShape())
                ),
            ],
            CancellationToken.None
        );
        Assert.That(added.IsSuccess, Is.True);
        HeadlessTestHelpers.Settle();

        Element element = editor.Scene.Children.Single();
        var timeline = editor.FindToolTab<TimelineTabViewModel>();
        Assert.That(timeline, Is.Not.Null, "The editor must open with a timeline tool tab.");
        var viewModel = timeline!.GetViewModelFor(element);
        Assert.That(viewModel, Is.Not.Null, "The timeline must create an ElementViewModel for the clip.");
        Assert.That(timeline.IsRippleEnabled.Value, Is.False, "The telemetry crash is the non-ripple path.");

        // The drag visual collapsed the clip to zero width; keep the left edge pinned at the
        // element's start so the submission only degenerates the length.
        float scale = timeline.Options.Value.Scale;
        viewModel!.BorderMargin.Value = new Thickness(element.Start.Value.TimeToPixel(scale), 0, 0, 0);
        viewModel.Width.Value = 0;

        Exception? surfaced = null;
        try
        {
            await viewModel.SubmitViewModelChanges();
            HeadlessTestHelpers.Settle(4);
        }
        catch (Exception ex)
        {
            surfaced = Unwrap(ex);
        }

        Assert.That(
            surfaced,
            Is.Null,
            $"A zero-length resize submission must be floored at the service boundary, but got: {surfaced}"
        );
        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(
                element.Length.Value,
                Is.EqualTo(OneFrameAt30),
                "the zero-frame width is floored to one frame at the project rate"
            );
        });
    }

    [AvaloniaTest]
    [TestCase(false, 2.01)]
    [TestCase(false, 2.02)]
    [TestCase(true, 2.01)]
    [TestCase(true, 2.02)]
    public async Task SubmitLeftEdge_OffFrameEnd_PreservesEnd(bool ripple, double endSeconds)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync($"left-edge-{ripple}-{endSeconds}");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        MediaTime end = MediaTime.FromSeconds(endSeconds);
        ElementAddResult added = await adder.AddAsync(
            [
                new ElementDescription(
                    Start: MediaTime.Zero,
                    Length: end,
                    Layer: 0,
                    Source: new ElementSource.EngineObject(() => new Beutl.Graphics.Shapes.RectShape())
                ),
            ],
            CancellationToken.None
        );
        Assert.That(added.IsSuccess, Is.True);
        HeadlessTestHelpers.Settle();
        Element element = editor.Scene.Children.Single();
        var timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        var viewModel = timeline.GetViewModelFor(element)!;
        viewModel.BorderMargin.Value = new Thickness(end.TimeToPixel(timeline.Options.Value.Scale), 0, 0, 0);
        viewModel.Width.Value = 0;

        await viewModel.SubmitViewModelChanges(ripple, leftEdge: true);

        Assert.That(element.Range.End, Is.EqualTo(end));
        Assert.That(element.Length.Value, Is.GreaterThanOrEqualTo(OneFrameAt30));
    }

    private static Exception Unwrap(Exception ex)
    {
        while (
            ex is System.Reflection.TargetInvocationException or AggregateException && ex.InnerException is { } inner
        )
        {
            ex = inner;
        }

        return ex;
    }

    private static string CreateSubFrameAudioFile()
    {
        s_tempDir ??= Path.Combine(Path.GetTempPath(), $"beutl-subframe-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(s_tempDir);
        string path = Path.Combine(s_tempDir, $"subframe-{Guid.NewGuid():N}.subaudio");
        File.WriteAllBytes(path, []);
        return path;
    }

    private sealed class SubFrameDecoderInfo : IDecoderInfo
    {
        public string Name => "SubFrame Test Decoder";

        public MediaReader? Open(string file, MediaOptions options)
        {
            return Path.GetExtension(file) == ".subaudio" ? new SubFrameReader() : null;
        }

        public IEnumerable<string> VideoExtensions() => [];

        public IEnumerable<string> AudioExtensions() => [".subaudio"];
    }

    private sealed class SubFrameReader : MediaReader
    {
        private readonly AudioStreamInfo _audioInfo = new(
            "test",
            new Rational(SubFrameAudioDuration.Flicks, MediaTime.FlicksPerSecond),
            44100,
            2
        );

        public override VideoStreamInfo VideoInfo => throw new Exception("The stream does not exist.");

        public override AudioStreamInfo AudioInfo => _audioInfo;

        public override bool HasVideo => false;

        public override bool HasAudio => true;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            image = null;
            return false;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            // Report end-of-stream with an empty buffer instead of a decode failure (false signals
            // an unrecoverable error): HasAudio stays truthful while sample consumers see silence,
            // matching SampleProviderReader's empty-result pattern.
            sound = new AudioBuffer(_audioInfo.SampleRate, 2, 0);
            return true;
        }
    }
}
