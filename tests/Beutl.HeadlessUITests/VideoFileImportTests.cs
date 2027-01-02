using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Headless.NUnit;
using Beutl.Audio;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.Threading;
using Beutl.ViewModels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beutl.HeadlessUITests;

// Video file import through IElementAdder and the browser download path. #2183: a video without an
// audio track must not add a SourceSound element.
[TestFixture]
public class VideoFileImportTests
{
    private static string? s_tempDir;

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

    [AvaloniaTest]
    public async Task BrowserDownloadImport_UsesAsyncPipelineAndPreservesMediaDuration()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("browser-video-import");
        TestShell.EnsureDecoder<ImportTestDecoderInfo>();
        string path = CreateImportFile("browser-download", withAudio: true);
        int undoCount = editor.HistoryManager.UndoCount;
        using var browser = new WebBrowserTabViewModel(editor);

        await browser.AddDownloadedMediaAsync(path, CancellationToken.None);
        HeadlessTestHelpers.Settle();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Has.Count.EqualTo(2));
            Assert.That(editor.Scene.Children.Select(element => element.Length.Value),
                Is.All.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(editor.Scene.Groups, Has.Count.EqualTo(1));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
        }
        Assert.That(editor.HistoryManager.Undo(), Is.True);
        Assert.That(editor.Scene.Children, Is.Empty);
    }

    // The layer above the free one is locked, which matters only to a video's own sound.
    [AvaloniaTest]
    public async Task BrowserDownloadImport_UnderALockedLayer_UsesTheFreeLayerAndSkipsTheLockedOneForSound()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("browser-video-locked");
        TestShell.EnsureDecoder<ImportTestDecoderInfo>();
        editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsLocked = { Value = true } });
        using var browser = new WebBrowserTabViewModel(editor);

        await browser.AddDownloadedMediaAsync(CreateImportFile("browser-picture", withAudio: false), CancellationToken.None);
        HeadlessTestHelpers.Settle();
        Assert.That(editor.Scene.Children.Select(element => element.ZIndex.Value), Is.EqualTo(new[] { 0 }));

        await browser.AddDownloadedMediaAsync(CreateImportFile("browser-clip", withAudio: true), CancellationToken.None);
        HeadlessTestHelpers.Settle();
        Assert.That(editor.Scene.Children.Skip(1).Select(element => element.ZIndex.Value), Is.EquivalentTo(new[] { 2, 3 }));
    }

    [AvaloniaTest]
    public async Task ImportVideoWithoutAudioTrack_AddsOnlyVideoElement()
    {
        // A video without audio is not a failed open, so the audio-track check logs nothing.
        if (!Log.IsLoggerFactoryConfigured)
            Log.LoggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Warning));
        using var warnings = new WarningRecorder(typeof(ElementAdderImpl).FullName!);
        Log.LoggerFactory.AddProvider(warnings);

        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("videoonly");
        TestShell.EnsureDecoder<ImportTestDecoderInfo>();
        string path = CreateImportFile("sample", withAudio: false);

        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        await adder.AddAsync([new ElementDescription(
            Start: MediaTime.Zero,
            Length: MediaTime.FromSeconds(5),
            Layer: 0,
            Source: new ElementSource.File(path))],
            CancellationToken.None);
        HeadlessTestHelpers.Settle();

        Assert.That(editor.Scene.Children, Has.Count.EqualTo(1),
            "音声トラックのない動画はビデオ要素のみ追加する (#2183)");
        Element element = editor.Scene.Children[0];
        Assert.Multiple(() =>
        {
            Assert.That(element.Objects.OfType<SourceVideo>().Single().FrameFit.Value, Is.EqualTo(FrameFit.Fit),
                "追加した動画は、全体がフレームに入る大きさで始まる");
            Assert.That(element.Objects.OfType<SourceSound>().Any(), Is.False,
                "音声トラックのない動画に音声要素を追加してはならない (#2183)");
        });
        Assert.That(editor.Scene.Groups, Is.Empty,
            "音声要素がないのでグループ化も発生しない (#2183)");
        Assert.That(warnings.Messages, Is.Empty);
    }

    [AvaloniaTest]
    public async Task ImportVideoWithAudioTrack_AddsVideoAndSoundElementsAsGroup()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("videoaudio");
        TestShell.EnsureDecoder<ImportTestDecoderInfo>();
        string path = CreateImportFile("sample", withAudio: true);

        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        ElementAddResult result = await adder.AddAsync([new ElementDescription(
            Start: MediaTime.Zero,
            Length: MediaTime.FromSeconds(5),
            Layer: 0,
            Source: new ElementSource.File(path))],
            CancellationToken.None);
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Has.Count.EqualTo(2),
                "音声トラックのある動画はビデオ要素と音声要素の両方を追加する");
            Assert.That(editor.Scene.Children.Count(c => c.Objects.OfType<SourceVideo>().Any()), Is.EqualTo(1));
            Assert.That(editor.Scene.Children.Count(c => c.Objects.OfType<SourceSound>().Any()), Is.EqualTo(1));
            Assert.That(editor.Scene.Groups, Has.Count.EqualTo(1),
                "音声要素がある場合は従来どおりグループ化する");
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Items, Has.Count.EqualTo(1));
            Assert.That(result.Items[0].CompanionElements, Has.Count.EqualTo(1));
            Assert.That(result.Elements, Has.Count.EqualTo(2));
            Assert.That(
                result.Elements.Select(element => element.Objects.Single().GetType()),
                Is.EqualTo(new[] { typeof(SourceVideo), typeof(SourceSound) }));
        }
    }

    [AvaloniaTest, NonParallelizable]
    public async Task ImportVideoWithAudioTrack_ReleasesVideoResourceWhenCompanionCreationFails()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("videoaudio-companion-failure");
        TestShell.EnsureDecoder<ImportTestDecoderInfo>();
        string path = CreateImportFile("companion-failure", withAudio: true);
        var adder = (ElementAdderImpl)editor.GetService(typeof(IElementAdder))!;
        adder.BeforeCompanionAudioMaterialization = () =>
            throw new InvalidOperationException("companion creation failed");

        try
        {
            ElementAddResult result = await adder.AddAsync(
            [
                new ElementDescription(
                    MediaTime.Zero,
                    MediaTime.FromSeconds(5),
                    0,
                    new ElementSource.File(path)),
            ], CancellationToken.None);
            RenderThread.Dispatcher.Invoke(static () => { }, DispatchPriority.Low);

            Assert.Multiple(() =>
            {
                Assert.That(result.Failure, Is.TypeOf<ElementMaterializationFailure>());
                Assert.That(result.Elements, Is.Empty);
                Assert.That(editor.Scene.Children, Is.Empty);
                Assert.That(ImportTestReader.ActiveCount, Is.Zero);
            });
        }
        finally
        {
            adder.BeforeCompanionAudioMaterialization = null;
        }
    }

    [AvaloniaTest]
    public async Task ImportVideoWithAudioTrack_WhenCompanionLayerIsLocked_RefusesEntireImport()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("videoaudio-locked-companion");
        TestShell.EnsureDecoder<ImportTestDecoderInfo>();
        string path = CreateImportFile("locked", withAudio: true);
        using (editor.HistoryManager.SuppressRecording())
        {
            editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsLocked = { Value = true } });
        }

        string sceneDirectory = Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!;
        string[] filesBefore = Directory.GetFiles(sceneDirectory, "*.belm", SearchOption.AllDirectories);
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        ElementAddResult result = await adder.AddAsync([
            new ElementDescription(
                MediaTime.Zero,
                MediaTime.FromSeconds(5),
                Layer: 0,
                Source: new ElementSource.File(path)),
        ], CancellationToken.None);
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Failure, Is.TypeOf<LockedElementLayerFailure>());
            Assert.That(result.Elements, Is.Empty);
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.Scene.Groups, Is.Empty);
            Assert.That(editor.HistoryManager.HasPendingOperations, Is.False);
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            Assert.That(
                Directory.GetFiles(sceneDirectory, "*.belm", SearchOption.AllDirectories),
                Is.EqualTo(filesBefore));
        }
    }

    [AvaloniaTest]
    [TestCase(1, 2)]
    [TestCase(0, 1)]
    public async Task ImportVideoWithAudioTrack_WithoutAChosenLayer_MovesBothPastALockedLayer(int locked, int expected)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("videoaudio-auto-locked");
        TestShell.EnsureDecoder<ImportTestDecoderInfo>();
        string path = CreateImportFile("auto-locked", withAudio: true);
        using (editor.HistoryManager.SuppressRecording())
        {
            editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = locked }, IsLocked = { Value = true } });
        }

        var importer = (SceneFileImporter)editor.GetService(typeof(SceneFileImporter))!;
        SceneFileImportResult? refused = await importer.AddAsync(editor.Scene, [path], MediaTime.Zero, 0);
        Assert.That(refused!.AddResult.Failure, Is.TypeOf<LockedElementLayerFailure>());

        SceneFileImportResult? import = await importer.AddAsync(
            editor.Scene, [path], MediaTime.Zero, 0, place: PlayheadPlacement.SkipLockedLayers);
        HeadlessTestHelpers.Settle();

        Assert.That(import!.AddResult.IsSuccess, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children.Single(c => c.Objects.OfType<SourceVideo>().Any()).ZIndex.Value, Is.EqualTo(expected));
            Assert.That(editor.Scene.Children.Single(c => c.Objects.OfType<SourceSound>().Any()).ZIndex.Value, Is.EqualTo(expected + 1));
            Assert.That(editor.Scene.Children.Select(c => c.Start.Value), Is.All.EqualTo(MediaTime.Zero));
            Assert.That(editor.Scene.Groups, Has.Count.EqualTo(1));
        }
    }

    [AvaloniaTest]
    [TestCase(0)]
    [TestCase(2)]
    public async Task ImportVideosWithAudioAndSound_WithoutAChosenLayer_IsRefusedWhenNoUnlockedLayerIsLeft(int groupLayer)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("videoaudio-auto-no-layer");
        TestShell.EnsureDecoder<ImportTestDecoderInfo>();
        var group = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = groupLayer } };
        group.AddObject(new DrawableGroup());
        group.Objects.OfType<PortalObject>().Single().Count.Value = int.MaxValue;
        group.IsLocked.Value = true;
        using (editor.HistoryManager.SuppressRecording())
        {
            editor.Scene.Children.Add(group);
        }

        var importer = (SceneFileImporter)editor.GetService(typeof(SceneFileImporter))!;
        SceneFileImportResult? import = await importer.AddAsync(
            editor.Scene,
            [CreateImportFile("a", withAudio: true), CreateImportFile("c", withAudio: false, extension: ".aonly")],
            MediaTime.Zero, 0, place: PlayheadPlacement.SkipLockedLayers);
        HeadlessTestHelpers.Settle();

        Assert.That(import!.AddResult.Failure, Is.TypeOf<LockedElementLayerFailure>());
        Assert.That(editor.Scene.Children, Is.EqualTo(new[] { group }));
    }

    [AvaloniaTest]
    public async Task ImportVideosWithAudioAndSound_WithoutAChosenLayer_SkipsLockedAndTakenLayers()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("videoaudio-auto-batch");
        TestShell.EnsureDecoder<ImportTestDecoderInfo>();
        var taken = new Element { Length = { Value = MediaTime.FromSeconds(4) }, ZIndex = { Value = 3 } };
        using (editor.HistoryManager.SuppressRecording())
        {
            editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsLocked = { Value = true } });
            editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 6 }, IsLocked = { Value = true } });
            editor.Scene.Children.Add(taken);
        }

        var importer = (SceneFileImporter)editor.GetService(typeof(SceneFileImporter))!;
        SceneFileImportResult? import = await importer.AddAsync(
            editor.Scene,
            [CreateImportFile("a", withAudio: true), CreateImportFile("b", withAudio: true), CreateImportFile("c", withAudio: false, extension: ".aonly")],
            MediaTime.Zero, 0, place: PlayheadPlacement.SkipLockedLayers);
        HeadlessTestHelpers.Settle();

        Assert.That(import!.AddResult.IsSuccess, Is.True);
        Assert.That(import.AddResult.Elements.Select(e => (e.Start.Value, e.ZIndex.Value)), Is.EqualTo(new[]
        {
            (MediaTime.Zero, 4), (MediaTime.Zero, 5),
            (MediaTime.FromSeconds(2), 4), (MediaTime.FromSeconds(2), 5),
            (MediaTime.Zero, 7),
        }));
    }

    [AvaloniaTest]
    [TestCase(".vonly")]
    [TestCase(".aonly")]
    public async Task ImportMissingMediaFile_KeepsRequestedLengthAndStaysResizable(string extension)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("missing-media-import");
        TestShell.EnsureDecoder<ImportTestDecoderInfo>();
        string path = Path.Combine(Path.GetTempPath(), $"beutl-missing-{Guid.NewGuid():N}{extension}");
        Assert.That(File.Exists(path), Is.False);

        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        ElementAddResult result = await adder.AddAsync([
            new ElementDescription(
                Start: MediaTime.Zero,
                Length: MediaTime.FromSeconds(5),
                Layer: 0,
                Source: new ElementSource.File(path)),
        ], CancellationToken.None);
        HeadlessTestHelpers.Settle();

        Element element = editor.Scene.Children.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)),
                "a temporarily unreadable source keeps the requested length instead of collapsing to 0");
            Assert.That(SlippableMedia.CreateResizeConstraints(element, decoders: TestShell.Decoders).GetMaximumDuration(), Is.Null,
                "an offline source must not cap the clip at its unknown duration");
            Assert.That(SlippableMedia.CreateResizeConstraints(element, decoders: TestShell.Decoders).ClampLength(MediaTime.FromSeconds(8)),
                Is.EqualTo(MediaTime.FromSeconds(8)),
                "the offline clip can be resized once the user stretches it");
        }
    }

    [AvaloniaTest]
    public async Task ImportAudioOnlyVideoContainer_ImportsItsAudioStream()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("audio-only-container-import");
        TestShell.EnsureDecoder<ImportTestDecoderInfo>();
        string path = CreateImportFile("audio-only-container", withAudio: false, extension: ".audio-container");

        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        ElementAddResult result = await adder.AddAsync([
            new ElementDescription(
                Start: MediaTime.Zero,
                Length: MediaTime.FromSeconds(5),
                Layer: 0,
                Source: new ElementSource.File(path)),
        ], CancellationToken.None);
        HeadlessTestHelpers.Settle();

        Assert.That(result.IsSuccess, Is.True,
            "an audio-only container whose extension also lists video must not be refused");
        Element element = editor.Scene.Children.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(element.Objects.Single(), Is.TypeOf<SourceSound>(),
                "the readable audio stream is imported instead of a video element");
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        }
    }

    [AvaloniaTest]
    public async Task ImportTransientlyLockedMediaFile_KeepsRequestedLength()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("locked-media-import");
        TestShell.EnsureDecoder<ImportTestDecoderInfo>();
        string path = CreateImportFile("locked", withAudio: false, extension: ".locked-media");
        var decoder = new LockedFileDecoderInfo();
        TestShell.Decoders.Register(decoder);
        try
        {
            using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
            ElementAddResult result = await adder.AddAsync([
                new ElementDescription(
                    Start: MediaTime.Zero,
                    Length: MediaTime.FromSeconds(5),
                    Layer: 0,
                    Source: new ElementSource.File(path)),
            ], CancellationToken.None);
            HeadlessTestHelpers.Settle();

            Assert.That(result.IsSuccess, Is.True,
                "a transient lock is not a permanent decode failure");
            Element element = editor.Scene.Children.Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
                Assert.That(SlippableMedia.CreateResizeConstraints(element, decoders: TestShell.Decoders).GetMaximumDuration(), Is.Null);
            }
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task ImportPresentButUndecodableVideoFile_IsRefused()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("undecodable-import");
        TestShell.EnsureDecoder<ImportTestDecoderInfo>();
        string path = Path.Combine(Path.GetTempPath(), $"beutl-undecodable-{Guid.NewGuid():N}.bad");
        File.WriteAllBytes(path, [1, 2, 3, 4]);
        int undoCount = editor.HistoryManager.UndoCount;

        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        ElementAddResult result = await adder.AddAsync([
            new ElementDescription(
                Start: MediaTime.Zero,
                Length: MediaTime.FromSeconds(5),
                Layer: 0,
                Source: new ElementSource.File(path)),
        ], CancellationToken.None);
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Failure, Is.TypeOf<UnsupportedElementSourceFailure>(),
                "a file that exists but cannot be decoded is refused instead of becoming a zero-length clip");
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount));
        }
    }



    private static string CreateImportFile(string stem, bool withAudio, string? extension = null)
    {
        s_tempDir ??= Path.Combine(Path.GetTempPath(), $"beutl-import-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(s_tempDir);
        string ext = extension ?? (withAudio ? ".vaudio" : ".vonly");
        string path = Path.Combine(s_tempDir, $"{stem}-{Guid.NewGuid():N}{ext}");
        File.WriteAllBytes(path, []);
        return path;
    }

    private sealed class LockedFileDecoderInfo : IDecoderInfo
    {
        public string Name => "Locked file test decoder";

        public MediaReader? Open(string file, MediaOptions options)
        {
            try
            {
                // Like the real decoders, a failed open is reported as null.
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                return options.StreamsToLoad.HasFlag(MediaMode.Video)
                    ? new ImportTestReader(hasVideo: true, hasAudio: false)
                    : null;
            }
            catch (IOException)
            {
                return null;
            }
        }

        public IEnumerable<string> VideoExtensions() => [".locked-media"];

        public IEnumerable<string> AudioExtensions() => [];
    }

    private sealed class ImportTestDecoderInfo : IDecoderInfo
    {
        public string Name => "Import Test Decoder";

        // Like the real decoders, a reader has only the requested streams, and a file with none of them gets none.
        public MediaReader? Open(string file, MediaOptions options)
        {
            string ext = Path.GetExtension(file);
            if (ext == ".aonly")
            {
                return options.StreamsToLoad.HasFlag(MediaMode.Audio)
                    ? new ImportTestReader(hasVideo: false, hasAudio: true)
                    : null;
            }

            if (ext == ".audio-container")
            {
                // Simulates an audio-only .webm: the extension also lists video.
                return options.StreamsToLoad.HasFlag(MediaMode.Audio)
                    ? new ImportTestReader(hasVideo: false, hasAudio: true)
                    : null;
            }

            if (ext is not (".vonly" or ".vaudio"))
                return null;

            bool video = options.StreamsToLoad.HasFlag(MediaMode.Video);
            bool audio = ext == ".vaudio" && options.StreamsToLoad.HasFlag(MediaMode.Audio);
            return video || audio ? new ImportTestReader(video, audio) : null;
        }

        public IEnumerable<string> VideoExtensions() => [".vonly", ".vaudio", ".bad", ".audio-container"];

        public IEnumerable<string> AudioExtensions() => [".aonly"];
    }

    // Mirrors the real backends: AudioInfo/VideoInfo throw "The stream does not exist." when the
    // reader was not created with the corresponding stream, exactly like FFmpegReaderProxy.
    private sealed class ImportTestReader : MediaReader
    {
        private int _disposed;
        private readonly VideoStreamInfo? _videoInfo;
        private readonly AudioStreamInfo? _audioInfo;

        public static int ActiveCount;

        public ImportTestReader(bool hasVideo, bool hasAudio)
        {
            Interlocked.Increment(ref ActiveCount);
            HasVideo = hasVideo;
            HasAudio = hasAudio;
            if (hasVideo)
            {
                _videoInfo = new VideoStreamInfo(
                    "test",
                    numFrames: 60,
                    new PixelSize(80, 80),
                    new Rational(30, 1));
            }
            if (hasAudio)
            {
                _audioInfo = new AudioStreamInfo(
                    "test",
                    new Rational(2, 1),
                    44100,
                    2);
            }
        }

        public override VideoStreamInfo VideoInfo => _videoInfo ?? throw new Exception("The stream does not exist.");

        public override AudioStreamInfo AudioInfo => _audioInfo ?? throw new Exception("The stream does not exist.");

        public override bool HasVideo { get; }

        public override bool HasAudio { get; }

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            image = null;
            return false;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            sound = null;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Interlocked.Decrement(ref ActiveCount);
            base.Dispose(disposing);
        }
    }

    // Records the warnings logged under one category until disposed.
    private sealed class WarningRecorder(string category) : ILoggerProvider, ILogger
    {
        private volatile bool _disposed;

        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => categoryName == category ? this : NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => !_disposed && logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Messages.Enqueue(formatter(state, exception));
        }

        public void Dispose() => _disposed = true;
    }
}
