using System.Reactive;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Clipping;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.TimelineTab.Services;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using SkiaSharp;
using DrawableTimeController = Beutl.Graphics.DrawableTimeController;
using PixelSize = Beutl.Media.PixelSize;
using SourceVideo = Beutl.Graphics.SourceVideo;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Shows what is in the file of a field of the element panel: a picture of it, how large it is, and how much of it the element
// uses.
internal sealed class MediaFieldPreview
{
    // Twice the width the field gives the picture.
    private const int PictureSize = 170;
    private const string ShortSeconds = "0.##";
    private const int WaveformBars = 160;
    private const int WaveformBatch = 16;
    private const int SamplesPerBar = 4096;
    private static readonly ILogger s_logger = Log.CreateLogger<MediaFieldPreview>();

    private readonly StorageFileEditor _field;
    private readonly SerialDisposable _difference = new();
    private (string Path, object? Context)? _shown;
    private IDisposable? _loading;

    private MediaFieldPreview(StorageFileEditor field)
    {
        _field = field;
        field.AttachedToVisualTree += (_, _) => Update();
        field.DetachedFromVisualTree += (_, _) => Update();
        field.PropertyChanged += (_, e) =>
        {
            if (e.Property == StyledElement.DataContextProperty)
            {
                _difference.Disposable = (field.DataContext as PropertyEditorViewModel)?.ValueDifference.Subscribe(_ => Update());
                Update();
            }
            else if (e.Property == StorageFileEditor.ValueProperty || e.Property == PropertyEditor.EditorStyleProperty)
            {
                Update();
            }
        };
    }

    public static void Attach(StorageFileEditor field) => _ = new MediaFieldPreview(field);

    private void Update()
    {
        // Several elements with different files have no picture in common, and the plain field says so.
        (string Path, object? Context)? shown = _field is { EditorStyle: PropertyEditorStyle.Field, Value.FullName: { } path }
                                                && _field.IsAttachedToVisualTree()
                                                && _field.DataContext is not PropertyEditorViewModel { ValueDifference.Value: not null }
            ? (path, _field.DataContext)
            : null;
        if (_shown == shown) return;

        _shown = shown;
        _loading?.Dispose();
        _loading = null;
        _field.Details = null;
        if (shown is not { } file || file.Context is not PropertyEditorViewModel { IsDisposed: false } viewModel
            || viewModel.GetService<FileThumbnailService>() is not { } files)
        {
            ShowPlainField();
            return;
        }

        var cancellation = new CancellationDisposable();
        var loading = new CompositeDisposable(cancellation);
        _loading = loading;
        // What nothing could read before can have a decoder now, as when one is still being installed.
        loading.Add(Observable.FromEventPattern(h => files.Decoders.DecodersChanged += h, h => files.Decoders.DecodersChanged -= h)
            .ObserveOnUIDispatcher()
            .Where(_ => _field.Preview is null || _field.Details is null)
            .Subscribe(_ =>
            {
                _shown = null;
                Update();
            }));

        // The property says what the file is, as an extension such as ".ts" can also be that of something else.
        var source = viewModel.PropertyAdapter.GetEngineProperty()?.GetOwnerObject() as IThumbnailsProvider;
        MediaFileKind kind = source?.ThumbnailsKind switch
        {
            ThumbnailsKind.Audio => MediaFileKind.Audio,
            ThumbnailsKind.Video => MediaFileKind.Video,
            _ => files.Decoders.FileExtensions.Classify(file.Path),
        };
        // Several elements play the same sound in different ways, at another speed or from another start.
        if (kind == MediaFileKind.Audio && viewModel.EditsSeveralElements)
        {
            ShowPlainField();
            return;
        }

        // The place of the picture is there at once, so that the panel does not move when it comes.
        Task picture;
        if (kind == MediaFileKind.Audio && source is not null)
        {
            ShowWaveform(source, viewModel, files.Decoders, loading);
            picture = Task.CompletedTask;
        }
        else
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            _field.Classes.Remove("sound");
            _field.Preview = image;
            picture = ShowThumbnailAsync(image, file.Path, kind, files, cancellation.Token);
        }

        _ = LoadAsync(file.Path, kind, picture, viewModel, files, loading, cancellation.Token);
    }

    private void ShowPlainField()
    {
        _field.Classes.Remove("sound");
        _field.Preview = null;
    }

    // An empty place says nothing, except of a file that is gone, which the text beside it tells.
    private void ShowNothing(string path)
    {
        if (File.Exists(path)) ShowPlainField();
    }

    private async Task ShowThumbnailAsync(
        Image image, string path, MediaFileKind kind, FileThumbnailService files, CancellationToken cancellationToken)
    {
        image.Source = await files.GetThumbnailAsync(path, PictureSize, cancellationToken, kind);
        if (image.Source is null && !cancellationToken.IsCancellationRequested) ShowNothing(path);
    }

    // Draws the sound as it is heard, in the color of its element, and again after an edit that changes it.
    private void ShowWaveform(
        IThumbnailsProvider sound, PropertyEditorViewModel viewModel, DecoderRegistry decoders, CompositeDisposable loading)
    {
        var waveform = new WaveformControl { ChunkCount = WaveformBars };
        var marks = new ClippingMarks();
        marks.Bind(ClippingMarks.MarkBrushProperty, marks.GetResourceObservable("ErrorBrush"));
        var background = new Border { Child = new Panel { Children = { waveform, marks } } };
        _field.Classes.Add("sound");
        _field.Preview = background;
        if (viewModel.GetService<Element>() is { } element)
        {
            loading.Add(element.AccentColor.GetObservable().Subscribe(accent =>
            {
                Color color = accent.ToAvaColor();
                // A light color would hardly show on a light panel.
                if (_field.ActualThemeVariant == ThemeVariant.Light)
                    color = Color.FromRgb((byte)(color.R * 0.6), (byte)(color.G * 0.6), (byte)(color.B * 0.6));
                waveform.WaveformBrush = new ImmutableSolidColorBrush(color);
                background.Background = new ImmutableSolidColorBrush(color, 0.16);
            }));
        }

        ShowClippings(marks, sound, viewModel, loading);

        var drawing = new SerialDisposable();
        loading.Add(drawing);
        bool isDrawn = false;
        // An effect can sound another way without an edit, as once the model that isolates voices has come.
        loading.Add(Observable.FromEventPattern(h => sound.ThumbnailsInvalidated += h, h => sound.ThumbnailsInvalidated -= h)
            .Merge(Observable.FromEventPattern(h => decoders.DecodersChanged += h, h => decoders.DecodersChanged -= h))
            .Throttle(TimeSpan.FromMilliseconds(200))
            .ObserveOnUIDispatcher()
            .Select(_ => Unit.Default)
            .StartWith(Unit.Default)
            .Subscribe(async void (_) =>
            {
                var cancellation = new CancellationDisposable();
                drawing.Disposable = cancellation;
                isDrawn |= await DrawAsync(waveform, sound, decoders, isWhole: isDrawn, cancellation.Token);
            }));
    }

    private static void ShowClippings(
        ClippingMarks marks, IThumbnailsProvider provider, PropertyEditorViewModel viewModel, CompositeDisposable loading)
    {
        if (provider is not Sound sound || viewModel.GetService<ClippingMonitor>() is not { } monitor
            || viewModel.GetService<Element>() is not { } element)
        {
            return;
        }

        loading.Add(Observable.FromEventPattern(h => monitor.Changed += h, h => monitor.Changed -= h)
            .Select(_ => Unit.Default)
            .StartWith(Unit.Default)
            .CombineLatest(element.Length.GetObservable(), element.Name.GetObservable())
            .Subscribe(shown => marks.Show(monitor.GetRanges(sound), shown.Second, shown.Third)));
    }

    // Says whether the sound was drawn, which it is not when it changes again before that. isWhole keeps the old bars until all of
    // the new ones are there, as some of both beside each other would show a change that is none.
    private static async Task<bool> DrawAsync(
        WaveformControl waveform, IThumbnailsProvider sound, DecoderRegistry decoders, bool isWhole, CancellationToken cancellationToken)
    {
        try
        {
            var chunks = new WaveformChunk[WaveformBars];
            for (int i = 0; i < chunks.Length; i++)
                chunks[i] = new WaveformChunk(i, 0, 0);
            var batch = new List<WaveformChunk>(WaveformBatch);
            await foreach (WaveformChunk chunk in sound.GetWaveformChunksAsync(
                               decoders, WaveformBars, SamplesPerBar, ThumbnailCacheService.Instance, cancellationToken))
            {
                // One that takes long comes after another that stands in for it.
                chunks[chunk.Index] = chunk;
                batch.Add(chunk);
                if (batch.Count < WaveformBatch) continue;

                if (!isWhole && !cancellationToken.IsCancellationRequested)
                    waveform.SetChunkBatch(batch);
                batch.Clear();
            }

            if (cancellationToken.IsCancellationRequested) return false;

            waveform.SetChunks(chunks);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            // As on the timeline: an effect that fails leaves the sound without a picture.
            s_logger.LogError(ex, "Failed to draw the waveform of a sound.");
            return false;
        }
    }

    private async Task LoadAsync(
        string path, MediaFileKind kind, Task picture, PropertyEditorViewModel viewModel, FileThumbnailService files,
        CompositeDisposable loading, CancellationToken cancellationToken)
    {
        try
        {
            Task<MediaFileInfo?> info = kind is MediaFileKind.Video or MediaFileKind.Audio
                ? files.GetMediaInfoAsync(path, kind, cancellationToken)
                : Task.Run(() => ReadPictureInfo(path), cancellationToken);
            await picture;
            MediaFileInfo? known = await info;
            if (cancellationToken.IsCancellationRequested) return;

            // Without a decoder, or in a video that has no sound, one is drawn as silence.
            if (kind == MediaFileKind.Audio && known?.NumChannels is null)
                ShowNothing(path);
            else if (known is not null)
                loading.Add(ObserveDetails(known, viewModel).Subscribe(details => _field.Details = details));
        }
        catch (OperationCanceledException)
        {
            // Another file took its place.
        }
        catch (Exception ex)
        {
            s_logger.LogDebug(ex, "Failed to read what is in a file.");
        }
    }

    private static MediaFileInfo? ReadPictureInfo(string path)
    {
        PixelSize? size;
        Uri uri = UriHelper.CreateFromPath(path);
        if (LoadedImage.IsSvg(uri))
        {
            using LoadedImage drawing = LoadedImage.Open(uri);
            size = drawing.Size;
        }
        else
        {
            using SKCodec? codec = SKCodec.Create(path);
            size = codec is null ? null : new PixelSize(codec.Info.Width, codec.Info.Height);
        }

        return size is { } known ? new MediaFileInfo(known.Width, known.Height, null, null, null, null, null, null, 0) : null;
    }

    private static IObservable<string?> ObserveDetails(MediaFileInfo info, PropertyEditorViewModel viewModel)
    {
        if (info.Duration is not { } duration)
            return Observable.Return(info is { Width: { } width, Height: { } height } ? $"{width} × {height}" : null);

        MediaTime length = MediaTime.FromTimeSpan(duration);
        if (viewModel.EditsSeveralElements
            || viewModel.GetService<Element>() is not { } element
            || viewModel.PropertyAdapter.GetEngineProperty()?.GetOwnerObject() is not EngineObject owner
            || owner is not ITimeMappedSource source)
        {
            return Observable.Return<string?>(ElementKind.FormatLength(length, ShortSeconds));
        }

        return Observable.FromEventPattern(h => element.Edited += h, h => element.Edited -= h)
            .Select(_ => Unit.Default)
            .StartWith(Unit.Default)
            .CombineLatest(element.Length.GetObservable(), (_, _) => Describe(length, element, source))
            .DistinctUntilChanged();
    }

    // Of a file whose speed changes with time, or by something else than its own setting, only its length.
    internal static string Describe(MediaTime fileLength, Element element, ITimeMappedSource source)
    {
        string whole = ElementKind.FormatLength(fileLength, ShortSeconds);
        if (source.HasDynamicMapping || source.Speed is { } speed && (speed.HasExpression || AnimationSampler.IsAnimated(speed))
            || source is SourceVideo { IsLoop: var isLoop } && AnimationSampler.IsAnimated(isLoop)
            || source is Sound { Effect.Value: { IsEnabled.Value: true, ChangesSpeed: true } }
            || element.Objects.Any(item => item is DrawableTimeController { IsEnabled.Value: true }))
        {
            return whole;
        }

        // A video that begins again at its end uses all of it, wherever it starts. Before the beginning of a file there is nothing.
        double start = source is SourceVideo { IsLoop.Value: true } ? 0 : source.OffsetPosition.Value.ToSeconds();
        double end = start + element.Length.Value.ToSeconds() * (source.Speed?.Value ?? 100) / 100;
        double used = Math.Min(end, fileLength.ToSeconds()) - Math.Max(start, 0);
        return string.Format(
            CultureInfo.CurrentCulture, Strings.PropertyPanel_UsedLength, whole,
            ElementKind.FormatLength(MediaTime.FromSeconds(Math.Max(used, 0)), ShortSeconds));
    }
}
