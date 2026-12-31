using System.Reactive.Subjects;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using Beutl.Composition;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.LibraryThumbnails;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.PropertyEditors.LutLibrary;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services.LibraryThumbnails;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.HeadlessUITests.ComputerExports;
using Beutl.HeadlessUITests.ProjectSync;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.Media.Pixel;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Beutl.Services.ComputerExports;
using Beutl.Services.OtherComputers;
using Beutl.Testing.Headless;
using Beutl.Threading;
using Beutl.ViewModels;
using Beutl.ViewModels.Export;
using Moq;
using SkiaSharp;
using AvaBitmap = Avalonia.Media.Imaging.Bitmap;
using AvaImageBrush = Avalonia.Media.ImageBrush;
using AvaPixelSize = Avalonia.PixelSize;
using AvaRect = Avalonia.Rect;
using AvaSize = Avalonia.Size;
using AvaVector = Avalonia.Vector;
using BtlBitmap = Beutl.Media.Bitmap;
using IImage = Avalonia.Media.IImage;
using TypeConverter = Beutl.Editor.Components.Helpers.AvaloniaTypeConverter;

namespace Beutl.HeadlessUITests;

// Every picture that the product makes out of a bitmap for a control or a list: the test lets the product make it,
// records a copy through the HDR overlay, lets the product release it, and checks the copy again.
[TestFixture]
public sealed class HdrOverlayPictureSourceTests
{
    [AvaloniaTest]
    [TestCase("timeline")]
    [TestCase("library")]
    [TestCase("lut")]
    [TestCase("noise-brush")]
    [TestCase("drawable-brush")]
    [TestCase("export-panel")]
    [TestCase("other-export-panel")]
    [TestCase("hosted-export")]
    public async Task Pictures_made_by_the_product_are_immutable_and_survive_their_release(string place)
    {
        switch (place)
        {
            case "timeline":
                await CheckTimelineAsync();
                break;
            case "library":
                await CheckLibraryAsync();
                break;
            case "lut":
                await CheckLutAsync();
                break;
            case "noise-brush":
                await CheckNoiseBrushAsync();
                break;
            case "drawable-brush":
                await CheckDrawableBrushAsync();
                break;
            case "export-panel":
                await CheckExportPanelAsync();
                break;
            case "other-export-panel":
                await CheckOtherExportPanelAsync();
                break;
            case "hosted-export":
                await CheckHostedExportAsync();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(place), place, null);
        }
    }

    private static async Task CheckTimelineAsync()
    {
        ElementViewModel clip = await TimelineEditModeThumbnailPreviewTests.OpenVideoClip();
        var view = new TimelineTabView { DataContext = clip.Timeline };
        using var frame = new Frame(view, 600, 220);
        HeadlessTestHelpers.Render(5);
        ElementView element = view.GetVisualDescendants().OfType<ElementView>()
            .Single(v => ReferenceEquals(v.DataContext, clip));
        var strip = element.FindControl<ThumbnailStripControl>("thumbnailStrip")!;
        AvaBitmap? thumbnail = null;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return clip.VideoThumbnailCount.Value > 0
                   && strip.GetMissingIndices(0, clip.VideoThumbnailCount.Value - 1).Count == 0
                   && strip.TryGetThumbnail(0, out thumbnail)
                   && thumbnail != null;
        }, TestLimits.Hang, "The timeline thumbnails did not load.");
        HeadlessTestHelpers.Render(2);
        using Captured captured = frame.Capture("timeline", thumbnail!);
        view.DataContext = null;
        frame.Clear();
        HeadlessTestHelpers.Render();
        frame.Check(captured);
    }

    private static async Task CheckLibraryAsync()
    {
        using var set = new LibraryThumbnailSet(null, (type, subject, stillOnly, cancellationToken) =>
        {
            var bitmap = new BtlBitmap(320, 180, BitmapColorType.Bgra8888, BitmapAlphaType.Premul);
            bitmap.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(40, 180, 240, 255));
            return Task.FromResult<LibraryThumbnailSheet?>(
                new LibraryThumbnailSheet(bitmap, new LibraryThumbnailLayout(1, 0)));
        });
        IAnimatedThumbnailSource stillSource = set.GetSource(typeof(RectShape))!;
        IAnimatedThumbnailSource framesSource = set.GetSource(typeof(Blur))!;
        using IDisposable stillRequest = stillSource.RequestStill();
        using IDisposable framesRequest = framesSource.RequestFrames();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return set.Idle.IsCompleted
                   && stillSource.Still is not null
                   && framesSource.Still is not null
                   && framesSource.Frames is not null;
        }, TestLimits.Hang, "The library thumbnails did not load.");

        IImage stillAlone = stillSource.Still!;
        IImage stillWithFrames = framesSource.Still!;
        IImage frames = framesSource.Frames!.Sheet;
        using var aloneFrame = new Frame(new Image { Source = stillAlone }, 360, 200);
        using Captured alone = aloneFrame.Capture("library-still", stillAlone);
        using var stillFrame = new Frame(new Image { Source = stillWithFrames }, 360, 200);
        using Captured withFrames = stillFrame.Capture("library-still-with-frames", stillWithFrames);
        using var framesFrame = new Frame(new Image { Source = frames }, 360, 200);
        using Captured moving = framesFrame.Capture("library-frames", frames);

        set.Dispose();
        aloneFrame.Clear();
        stillFrame.Clear();
        framesFrame.Clear();
        HeadlessTestHelpers.Render();
        aloneFrame.Check(alone);
        stillFrame.Check(withFrames);
        framesFrame.Check(moving);
    }

    private static async Task CheckLutAsync()
    {
        TestGpu.RequireAnyDevice();
        string folder = Directory.CreateTempSubdirectory("beutl-hdr-lut-").FullName;
        try
        {
            string cube = Path.Combine(folder, "identity.cube");
            LutLibraryFlyoutTests.WriteCube(cube);
            using var cache = new LutThumbnailCache(TestShell.CreateRenderServices(), capture: null);
            AvaBitmap? picture = await cache.GetAsync(cube, CancellationToken.None).WaitAsync(TestLimits.Hang);
            Assert.That(picture, Is.Not.Null, "lut: the product made no picture.");
            using var frame = new Frame(new Image { Source = picture }, 360, 200);
            using Captured captured = frame.Capture("lut", picture!);
            cache.Dispose();
            frame.Clear();
            HeadlessTestHelpers.Render();
            frame.Check(captured);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task CheckNoiseBrushAsync()
    {
        var noise = new PerlinNoiseBrush
        {
            BaseFrequencyX = { Value = 4 },
            BaseFrequencyY = { Value = 4 },
            Octaves = { Value = 3 },
        };
        using var clock = new BehaviorSubject<MediaTime>(MediaTime.Zero);
        var (brush, subscription, _) = noise.ToAvaBrushSync(clock, TestShell.FontManager);
        using IDisposable keepSubscription = subscription;
        Assert.That(brush, Is.InstanceOf<AvaImageBrush>(), "noise-brush: the product made no image brush.");
        var imageBrush = (AvaImageBrush)brush!;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return imageBrush.Source is AvaBitmap bitmap && bitmap.PixelSize.Width > 0;
        }, TestLimits.Hang, "The noise brush preview did not show.");
        IImage picture = (AvaBitmap)imageBrush.Source!;
        using var frame = new Frame(new Image { Source = picture }, 304, 120);
        using Captured captured = frame.Capture("noise-brush", picture);
        subscription.Dispose();
        frame.Clear();
        HeadlessTestHelpers.Render();
        frame.Check(captured);
    }

    private static async Task CheckDrawableBrushAsync()
    {
        TestGpu.RequireAnyDevice();
        var rect = new RectShape
        {
            Width = { Value = 40 },
            Height = { Value = 24 },
            Fill = { Value = new SolidColorBrush(Beutl.Media.Color.FromUInt32(0xFFFF0000)) },
        };
        var drawableBrush = new DrawableBrush(rect);
        var resource = (DrawableBrush.Resource)drawableBrush.ToResource(new CompositionContext(MediaTime.Zero));
        var imageBrush = new AvaImageBrush();
        var handler = new TypeConverter.DrawableImageBrushHandler(resource, imageBrush, RenderThread.Dispatcher);
        try
        {
            handler.Update();
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return imageBrush.Source is AvaBitmap bitmap
                       && bitmap.PixelSize == new AvaPixelSize(40, 24);
            }, TestLimits.Hang, "The drawable brush preview did not show.");
            IImage picture = (AvaBitmap)imageBrush.Source!;
            using var frame = new Frame(new Image { Source = picture }, 80, 60);
            using Captured captured = frame.Capture("drawable-brush", picture);
            handler.Dispose();
            frame.Clear();
            HeadlessTestHelpers.Render();
            frame.Check(captured);
        }
        finally
        {
            handler.Dispose();
            await RenderThread.Dispatcher.InvokeAsync(resource.Dispose, DispatchPriority.Low);
        }
    }

    private static async Task CheckExportPanelAsync()
    {
        TestGpu.RequireAnyDevice();
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
            "hdr-export-panel", 64, 36, duration: MediaTime.FromSeconds(1));
        await TestShell.AddElementAsync(
            editor,
            () => new RectShape
            {
                Width = { Value = 64 },
                Height = { Value = 36 },
                Fill = { Value = new SolidColorBrush(Beutl.Media.Color.FromUInt32(0xFF00FF00)) },
            },
            MediaTime.Zero,
            MediaTime.FromSeconds(1));
        await CheckExportPanelAsync("export-panel", editor);
    }

    // The scene is on another computer, which has sent a picture of it.
    private static async Task CheckOtherExportPanelAsync()
    {
        using var folder = new SyncedFolder();
        await using var editor = new OtherProjectEditor(TestShell.Editor, Mock.Of<IServiceProvider>());
        var scene = new RemoteSceneInfo("Main.scene", "Main", 64, 36, "30", 1);
        var project = new RemoteProject("id", "Trip", "Trip.bep", false, 0, 0, RemoteAgentState.Idle, true, null);
        editor.Show(
            new ExportComputer(RemoteIdentity.Create().PublicKey, "Studio PC"),
            new RemoteProjectOpened(project, false, [scene], [], scene.Path), scene, folder.Path);
        editor.ShowPicture(folder.WriteImage("picture.png", SKColors.Red));
        await CheckExportPanelAsync("other-export-panel", editor);
    }

    private static async Task CheckExportPanelAsync(string place, IExportEditor editor)
    {
        using var thumbnail = new ExportThumbnail(editor);
        thumbnail.Show(MediaTime.Zero, new Beutl.Media.PixelSize(64, 36), FrameFitMode.Letterbox);
        IImage? picture = null;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            picture = thumbnail.Image.Value;
            return picture is { } image
                   && (image.Size.Width, image.Size.Height) == (64, 36);
        }, TestLimits.Hang, "The export panel picture did not show.");
        using var frame = new Frame(new Image { Source = picture }, 80, 60);
        using Captured captured = frame.Capture(place, picture!);
        thumbnail.Dispose();
        frame.Clear();
        HeadlessTestHelpers.Render();
        frame.Check(captured);
    }

    private static async Task CheckHostedExportAsync()
    {
        TestGpu.RequireAnyDevice();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var encoder = new FrameEncoder { Release = release.Task };
        var (all, laptop, studio) = await LinkedComputers.StartTwoAsync(encoder);
        await using LinkedComputers computers = all;
        string folder = Directory.CreateTempSubdirectory("beutl-hdr-hosted-export-").FullName;
        try
        {
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
                "hdr-hosted-export", 64, 36, duration: MediaTime.FromSeconds(0.2));
            await TestShell.AddElementAsync(
                editor,
                () => new RectShape
                {
                    Width = { Value = 64 },
                    Height = { Value = 36 },
                    Fill = { Value = new SolidColorBrush(Beutl.Media.Color.FromUInt32(0xFF0000FF)) },
                },
                MediaTime.Zero,
                MediaTime.FromSeconds(1));
            scene.Duration.Value = MediaTime.FromSeconds(0.2);

            await using RemoteComputerConnection connection = await laptop.ConnectAsync(studio);
            RemoteComputerExportStartParams start = await SendHostedExportAsync(folder, connection, scene, encoder);
            await connection.RequestAsync<RemoteComputerExportStartParams, RemoteComputerExport>(
                RemoteComputerExportMethods.Capability, RemoteComputerExportMethods.Start, start).WaitAsync(TestLimits.Hang);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Settle();
                return encoder.Started == 1 && studio.Outputs.Count == 1 && studio.Outputs[0].Picture?.Value is not null;
            }, TestLimits.Hang, "The hosted export picture did not show.");
            IRunningOutput output = studio.Outputs[0];
            IImage picture = output.Picture!.Value!;
            using var frame = new Frame(new Image { Source = picture }, 80, 60);
            using Captured captured = frame.Capture("hosted-export", picture);
            var weak = new WeakReference(picture);
            picture = null!;
            try
            {
                release.TrySetResult();
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Settle();
                    return output.Picture?.Value is null;
                }, TestLimits.Hang, "The hosted export did not let the picture go.");
                frame.Clear();
                HeadlessTestHelpers.Render();
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    return !weak.IsAlive;
                }, TestLimits.Hang, "The hosted export picture was not collected.");
                frame.Check(captured);
            }
            finally
            {
                release.TrySetResult();
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task<RemoteComputerExportStartParams> SendHostedExportAsync(
        string folder, RemoteComputerConnection connection, Scene scene, FrameEncoder encoder)
    {
        EncodingController controller = encoder.CreateController("export.frames");
        controller.VideoSettings.FrameRate.Value = scene.GetFrameRate();
        controller.VideoSettings.DestinationSize.Value = scene.FrameSize.Value;
        controller.AudioSettings.SampleRate.Value = scene.GetSampleRate();
        RemoteComputerExportFormat format = ComputerExportFormats.Describe(encoder, controller);
        SceneSnapshot.SceneCapture capture = SceneSnapshot.Capture(scene);
        return await Task.Run(async () =>
        {
            ComputerExportPackage package = ComputerExportPackage.Create(
                capture, null, format, TestShell.FontManager, FileFormat.Floor);
            (RemoteContent job, IReadOnlyList<RemoteContentFile> files) = await package.PackAsync(
                folder,
                new ComputerExportSettings("video.frames", format, null, null, FrameFitMode.Letterbox, 1, null),
                TestShell.Decoders,
                new ContentHashes(null),
                CancellationToken.None);
            await connection.SendAsync(files);
            return new RemoteComputerExportStartParams(Guid.NewGuid(), job);
        }).WaitAsync(TestLimits.Hang);
    }

    internal static void AssertDrawnBitmapIsNotDisposable(IImage image, string place)
    {
        Assert.That(image, Is.Not.InstanceOf<WriteableBitmap>(), $"{place}: the picture drawn is a WriteableBitmap.");
        Assert.That(image, Is.Not.InstanceOf<RenderTargetBitmap>(), $"{place}: the picture drawn is a RenderTargetBitmap.");
        Assert.That(image, Is.InstanceOf<AvaBitmap>(), $"{place}: the picture drawn is not an Avalonia bitmap.");
    }

    private sealed class Frame : IDisposable
    {
        private readonly HdrOverlay _overlay;
        private readonly Panel _layer;
        private readonly int _width;
        private readonly int _height;

        public Frame(Control content, int width, int height)
        {
            _width = width;
            _height = height;
            var target = new HdrBitmapView();
            var slot = new Border();
            _layer = new Panel();
            var root = new Grid { Children = { target, slot, _layer } };
            Window = new Window { Width = width, Height = height, Content = root };
            Window.Show();
            target.FrameRect = new AvaRect(0, 0, width, height);
            _overlay = new HdrOverlay(slot, root, target);
            _layer.Children.Add(content);
            Window.UpdateLayout();
        }

        public Window Window { get; }

        public Captured Capture(string place, IImage picture)
        {
            AssertDrawnBitmapIsNotDisposable(picture, place);
            var bitmap = (AvaBitmap)picture;
            Window.UpdateLayout();
            HeadlessTestHelpers.Render();
            SKPicture pictureRecord = _overlay.Record(
                new AvaSize(_width, _height), new AvaRect(0, 0, _width, _height), 1);
            try
            {
                byte[] before = Play(pictureRecord);
                Assert.That(before.Any(b => b != 0), Is.True, $"{place}: the overlay is empty.");
                return new Captured(place, pictureRecord, before, bitmap.PixelSize);
            }
            catch
            {
                pictureRecord.Dispose();
                throw;
            }
        }

        public void Clear()
        {
            _layer.Children.Clear();
            Window.UpdateLayout();
        }

        public void Check(Captured captured)
        {
            var buffers = new List<WriteableBitmap>();
            try
            {
                int[] magenta = Enumerable.Repeat(unchecked((int)0xffff00ff),
                    captured.FreedSize.Width * captured.FreedSize.Height).ToArray();
                for (int i = 0; i < 64; i++)
                {
                    var bitmap = new WriteableBitmap(
                        captured.FreedSize, new AvaVector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                    buffers.Add(bitmap);
                    using var locked = bitmap.Lock();
                    Marshal.Copy(magenta, 0, locked.Address, magenta.Length);
                }

                for (int replay = 0; replay < 3; replay++)
                {
                    byte[] after = Play(captured.Picture);
                    Assert.That(after.AsSpan().SequenceEqual(captured.Before), Is.True,
                        $"{captured.Place}: Replay {replay}, magenta pixels {MemoryMarshal.Cast<byte, int>(after).Count(magenta[0])}");
                }
            }
            finally
            {
                foreach (WriteableBitmap bitmap in buffers)
                    bitmap.Dispose();
            }
        }

        public void Dispose()
        {
            _overlay.Dispose();
            Window.Close();
        }

        private byte[] Play(SKPicture picture)
        {
            using var frame = new SKBitmap(_width, _height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var canvas = new SKCanvas(frame);
            canvas.Clear(SKColors.Transparent);
            canvas.DrawPicture(picture);
            return frame.Bytes;
        }
    }

    private sealed class Captured(string place, SKPicture picture, byte[] before, AvaPixelSize freedSize) : IDisposable
    {
        public string Place { get; } = place;

        public SKPicture Picture { get; } = picture;

        public byte[] Before { get; } = before;

        public AvaPixelSize FreedSize { get; } = freedSize;

        public void Dispose() => Picture.Dispose();
    }
}
