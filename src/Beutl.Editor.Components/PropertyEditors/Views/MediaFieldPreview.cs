using System.Reactive;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.TimelineTab.Services;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;
using SkiaSharp;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Shows what is in the file of a field of the element panel: a picture of it, how large it is, and how much of it the element
// uses.
internal sealed class MediaFieldPreview
{
    // Twice the width the field gives the picture.
    private const int PictureSize = 170;
    private const string ShortSeconds = "0.##";
    private const int WaveformBars = 160;
    private const int SamplesPerBar = 4096;

    private readonly StorageFileEditor _field;
    private (string Path, object? Context)? _shown;
    private IDisposable? _loading;

    private MediaFieldPreview(StorageFileEditor field)
    {
        _field = field;
        field.AttachedToVisualTree += (_, _) => Update();
        field.DetachedFromVisualTree += (_, _) => Update();
        field.PropertyChanged += (_, e) =>
        {
            if (e.Property == StorageFileEditor.ValueProperty || e.Property == PropertyEditor.EditorStyleProperty
                || e.Property == StyledElement.DataContextProperty)
            {
                Update();
            }
        };
    }

    public static void Attach(StorageFileEditor field) => _ = new MediaFieldPreview(field);

    private void Update()
    {
        (string Path, object? Context)? shown = _field is { EditorStyle: PropertyEditorStyle.Field, Value.FullName: { } path }
                                                && _field.IsAttachedToVisualTree()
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
            _field.Preview = null;
            return;
        }

        var cancellation = new CancellationDisposable();
        var loading = new CompositeDisposable(cancellation);
        _loading = loading;
        // The place of the picture is there at once, so that the panel does not move when it comes.
        Task picture;
        if (viewModel.PropertyAdapter.GetEngineProperty()?.GetOwnerObject() is IThumbnailsProvider { ThumbnailsKind: ThumbnailsKind.Audio } sound)
        {
            ShowWaveform(sound, viewModel, files.Decoders, loading);
            picture = Task.CompletedTask;
        }
        else
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            _field.Classes.Remove("sound");
            _field.Preview = image;
            picture = ShowThumbnailAsync(image, file.Path, files, cancellation.Token);
        }

        _ = LoadAsync(file.Path, picture, viewModel, files, loading, cancellation.Token);
    }

    private static async Task ShowThumbnailAsync(
        Image image, string path, FileThumbnailService files, CancellationToken cancellationToken)
        => image.Source = await files.GetThumbnailAsync(path, PictureSize, cancellationToken);

    // Draws the sound as it is heard, in the color of its element, and again after an edit that changes it.
    private void ShowWaveform(
        IThumbnailsProvider sound, PropertyEditorViewModel viewModel, DecoderRegistry decoders, CompositeDisposable loading)
    {
        var waveform = new WaveformControl { ChunkCount = WaveformBars };
        var background = new Border { Child = waveform };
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

        var drawing = new SerialDisposable();
        loading.Add(drawing);
        loading.Add(Observable.FromEventPattern(h => sound.ThumbnailsInvalidated += h, h => sound.ThumbnailsInvalidated -= h)
            .Throttle(TimeSpan.FromMilliseconds(200))
            .ObserveOnUIDispatcher()
            .Select(_ => Unit.Default)
            .StartWith(Unit.Default)
            .Subscribe(async void (_) =>
            {
                var cancellation = new CancellationDisposable();
                drawing.Disposable = cancellation;
                await DrawAsync(waveform, sound, decoders, cancellation.Token);
            }));
    }

    private static async Task DrawAsync(
        WaveformControl waveform, IThumbnailsProvider sound, DecoderRegistry decoders, CancellationToken cancellationToken)
    {
        try
        {
            var chunks = new List<WaveformChunk>(WaveformBars);
            await foreach (WaveformChunk chunk in sound.GetWaveformChunksAsync(
                               decoders, WaveformBars, SamplesPerBar, ThumbnailCacheService.Instance, cancellationToken))
            {
                chunks.Add(chunk);
            }

            // Whole, as bars of the old sound beside new ones would show a change that is none.
            if (!cancellationToken.IsCancellationRequested) waveform.SetChunks(chunks);
        }
        catch (OperationCanceledException)
        {
            // The sound changed again.
        }
    }

    private async Task LoadAsync(
        string path, Task picture, PropertyEditorViewModel viewModel, FileThumbnailService files,
        CompositeDisposable loading, CancellationToken cancellationToken)
    {
        try
        {
            Task<MediaFileInfo?> info = files.CanGetMediaInfo(path)
                ? files.GetMediaInfoAsync(path, cancellationToken)
                : Task.Run(() => ReadPictureInfo(path), cancellationToken);
            await picture;
            if (await info is { } known && !cancellationToken.IsCancellationRequested)
                loading.Add(ObserveDetails(known, viewModel).Subscribe(details => _field.Details = details));
        }
        catch (OperationCanceledException)
        {
            // Another file took its place.
        }
    }

    private static MediaFileInfo? ReadPictureInfo(string path)
    {
        using SKCodec? codec = SKCodec.Create(path);
        return codec is null
            ? null
            : new MediaFileInfo(codec.Info.Width, codec.Info.Height, null, null, null, null, null, null, 0);
    }

    private static IObservable<string?> ObserveDetails(MediaFileInfo info, PropertyEditorViewModel viewModel)
    {
        if (info.Duration is not { } duration)
            return Observable.Return(info is { Width: { } width, Height: { } height } ? $"{width} × {height}" : null);

        MediaTime length = MediaTime.FromTimeSpan(duration);
        if (viewModel.GetService<Element>() is not { } element
            || viewModel.PropertyAdapter.GetEngineProperty()?.GetOwnerObject() is not ITimeMappedSource source)
        {
            return Observable.Return<string?>(ElementKind.FormatLength(length, ShortSeconds));
        }

        IObservable<Unit> speedEdits = source.Speed is { } speed
            ? Observable.FromEventPattern(h => speed.Edited += h, h => speed.Edited -= h).Select(_ => Unit.Default)
            : Observable.Empty<Unit>();
        return element.Length.GetObservable()
            .CombineLatest(speedEdits.StartWith(Unit.Default), (elementLength, _) => Describe(length, elementLength, source));
    }

    // Of a file whose speed changes with time, only its length.
    private static string Describe(MediaTime fileLength, MediaTime elementLength, ITimeMappedSource source)
    {
        string whole = ElementKind.FormatLength(fileLength, ShortSeconds);
        if (source.HasDynamicMapping || source.Speed is { } speed && (speed.HasExpression || AnimationSampler.IsAnimated(speed)))
            return whole;

        double used = elementLength.ToSeconds() * (source.Speed?.Value ?? 100) / 100;
        return string.Format(
            CultureInfo.CurrentCulture, Strings.PropertyPanel_UsedLength, whole,
            ElementKind.FormatLength(MediaTime.FromSeconds(Math.Min(used, fileLength.ToSeconds())), ShortSeconds));
    }
}
