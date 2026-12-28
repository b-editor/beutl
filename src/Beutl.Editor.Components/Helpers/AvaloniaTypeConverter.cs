using System.Collections.Specialized;
using Beutl.Composition;
using Beutl.Controls;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using ImageBrush = Avalonia.Media.ImageBrush;

namespace Beutl.Editor.Components.Helpers;

public static partial class AvaloniaTypeConverter
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(AvaloniaTypeConverter));

    public static Media.GradientStop ToBtlGradientStop(this Avalonia.Media.IGradientStop obj)
    {
        return new Media.GradientStop(obj.Color.ToBtlColor(), (float)obj.Offset);
    }

    private static IDisposable AdaptEngineObject<T, TResource>(T obj, IObservable<MediaTime> time,
        Func<T, CompositionContext, TResource> createResource, Action<TResource> onUpdated, FontManager? fonts = null, DecoderRegistry? decoders = null)
        where T : EngineObject
        where TResource : EngineObject.Resource
    {
        return SubscribePreview(
            obj.SubscribeEngineVersionedResource(time, createResource, fonts, decoders).ObserveOnUIDispatcher(),
            onUpdated);
    }

    internal static IDisposable SubscribePreview<TResource>(
        IObservable<EngineResourceHandle<TResource>> source, Action<TResource> onUpdated)
        where TResource : EngineObject.Resource
    {
        // The render dispatcher still owns the resource. Handle errors here too, since
        // ObserveOn delivers them after the render dispatcher's callback has returned.
        return source.Subscribe(h => h.Read(onUpdated),
            ex => s_logger.LogError(ex, "Updating the preview for {ResourceType} failed.", typeof(TResource)));
    }

    public static (Avalonia.Media.GradientStop, IDisposable) ToAvaGradientStopSync(
        this Media.GradientStop obj, IObservable<MediaTime> time)
    {
        // The render thread evaluates the stop a moment later. Until then a stop without these is transparent and at the start.
        var s = new Avalonia.Media.GradientStop(obj.Color.Value.ToAvaColor(), obj.Offset.Value);
        var d = AdaptEngineObject(
            obj, time,
            (o, rc) => o.ToResource(rc),
            r =>
            {
                s.Color = r.Color.ToAvaColor();
                s.Offset = r.Offset;
            });

        return (s, d);
    }

    public static (IObservable<Avalonia.Media.Geometry>, IDisposable) ToAvaGeometrySync(
        this PathFigure obj, IObservable<MediaTime> time)
    {
        var reactiveProperty = new ReactivePropertySlim<Avalonia.Media.Geometry>();
        var d = AdaptEngineObject(
            obj, time,
            (o, rc) => o.ToResource(rc),
            r =>
            {
                using var context = new GeometryContext();
                r.ApplyTo(context);

                string svgPath = context.NativeObject.ToSvgPathData();
                reactiveProperty.Value = Avalonia.Media.Geometry.Parse(svgPath);
            });

        return (reactiveProperty, d);
    }

    public static (Avalonia.Media.GradientStops, IDisposable) ToAvaGradientStopsSync(
        this ICoreList<Media.GradientStop> obj,
        IObservable<MediaTime> time)
    {
        var d = new CompositeDisposable();
        var stops = new Avalonia.Media.GradientStops();
        var subscription = new List<IDisposable>();

        for (int i = 0; i < obj.Count; i++)
        {
            Media.GradientStop item = obj[i];
            var t = item.ToAvaGradientStopSync(time);
            subscription.Add(t.Item2);
            stops.Insert(i, t.Item1);
        }

        var sync = new GradientStopsSync(obj, time, stops, subscription);
        obj.CollectionChangedAsObservable()
            .Subscribe(sync.OnCollectionChanged)
            .DisposeWith(d);
        Disposable.Create(subscription, s =>
        {
            foreach (var item in s)
            {
                item.Dispose();
            }

            s.Clear();
        }).DisposeWith(d);

        return (stops, d);
    }

    // Mirrors each change of the source list into the Avalonia stops, keeping one subscription per
    // stop at the same index.
    private sealed class GradientStopsSync(
        ICoreList<Media.GradientStop> source,
        IObservable<MediaTime> time,
        Avalonia.Media.GradientStops stops,
        List<IDisposable> subscription)
    {
        public void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
        {
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                    OnAdded(e);
                    break;

                case NotifyCollectionChangedAction.Remove:
                    OnRemoved(e);
                    break;

                case NotifyCollectionChangedAction.Replace:
                    OnReplaced(e);
                    break;
                case NotifyCollectionChangedAction.Move:
                    OnMoved(e);
                    break;

                case NotifyCollectionChangedAction.Reset:
                    OnReset();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(e));
            }
        }

        private void OnAdded(NotifyCollectionChangedEventArgs e)
        {
            int index = e.NewStartingIndex;
            foreach (Media.GradientStop? item in e.NewItems!)
            {
                var t = item!.ToAvaGradientStopSync(time);
                subscription.Insert(index, t.Item2);
                stops.Insert(index++, t.Item1);
            }
        }

        private void OnRemoved(NotifyCollectionChangedEventArgs e)
        {
            int index = e.OldStartingIndex;
            for (int i = e.OldItems!.Count - 1; i >= 0; --i)
            {
                subscription[index + i].Dispose();
                subscription.RemoveAt(index + i);
                stops.RemoveAt(index + i);
            }
        }

        private void OnReplaced(NotifyCollectionChangedEventArgs e)
        {
            int index = e.NewStartingIndex;
            for (int i = 0; i < e.NewItems!.Count; i++)
            {
                var newItem = (Media.GradientStop)e.NewItems![i]!;
                subscription[index].Dispose();
                (Avalonia.Media.GradientStop, IDisposable) t = newItem.ToAvaGradientStopSync(time);
                subscription[index] = t.Item2;
                stops[index] = t.Item1;
                index++;
            }
        }

        private void OnMoved(NotifyCollectionChangedEventArgs e)
        {
            if (e.OldStartingIndex >= 0
                && e.OldStartingIndex < stops.Count
                && e.NewStartingIndex >= 0
                && e.NewStartingIndex < stops.Count
                && e.OldStartingIndex != e.NewStartingIndex
                && e.OldItems is { Count: > 0 } movedItems)
            {
                var movedSubscriptions = subscription.GetRange(e.OldStartingIndex, movedItems.Count);
                subscription.RemoveRange(e.OldStartingIndex, movedItems.Count);
                subscription.InsertRange(e.NewStartingIndex, movedSubscriptions);
                if (movedItems.Count == 1)
                {
                    stops.Move(e.OldStartingIndex, e.NewStartingIndex);
                }
                else
                {
                    var movedStops = stops.Skip(e.OldStartingIndex).Take(movedItems.Count).ToArray();
                    stops.RemoveRange(e.OldStartingIndex, movedItems.Count);
                    stops.InsertRange(e.NewStartingIndex, movedStops);
                }
            }
        }

        private void OnReset()
        {
            stops.Clear();
            foreach (var item in subscription)
            {
                item.Dispose();
            }

            subscription.Clear();
            for (int i = 0; i < source.Count; i++)
            {
                var t = source[i].ToAvaGradientStopSync(time);
                subscription.Add(t.Item2);
                stops.Add(t.Item1);
            }
        }
    }

    // Reports the stops that show a gradient as it renders. Avalonia mixes in sRGB whichever space the brush mixes in, so
    // these stand close enough together that what it mixes between them is not seen.
    internal static IDisposable ObserveDisplayStops(
        this Media.GradientBrush brush, IObservable<MediaTime> time, Action<Avalonia.Media.GradientStops> onUpdated)
    {
        return AdaptEngineObject(
            brush, time,
            (o, rc) => (Media.GradientBrush.Resource)o.ToResource(rc),
            r => onUpdated(ToDisplayStops(r)));
    }

    private static Avalonia.Media.GradientStops ToDisplayStops(Media.GradientBrush.Resource brush)
    {
        (SkiaSharp.SKColor[] colors, float[] offsets) = GradientStopInterpolation.ExpandForSrgbSurface(
            [.. brush.GradientStops.Select(s => s.Color.ToSKColor())],
            [.. brush.GradientStops.Select(s => s.Offset)],
            brush.InterpolationSpace,
            brush.InterpolatePremultiplied);
        var stops = new Avalonia.Media.GradientStops();
        for (int i = 0; i < colors.Length; i++)
        {
            SkiaSharp.SKColor color = colors[i];
            stops.Add(new Avalonia.Media.GradientStop(
                Avalonia.Media.Color.FromArgb(color.Alpha, color.Red, color.Green, color.Blue), offsets[i]));
        }

        return stops;
    }

    public static (Avalonia.Media.Brush?, IDisposable, Action?) ToAvaBrushSync(this Media.Brush? brush,
        IObservable<MediaTime> time, FontManager? fonts, DecoderRegistry? decoders = null)
    {
        switch (brush)
        {
            case Media.SolidColorBrush s:
                {
                    var ss = new Avalonia.Media.SolidColorBrush();
                    var d = AdaptEngineObject(
                        s, time,
                        (o, rc) => o.ToResource(rc),
                        r =>
                        {
                            ss.Color = r.Color.ToAvaColor();
                            ss.Opacity = r.Opacity / 100;
                        });
                    return (ss, d, null);
                }

            case Media.GradientBrush g:
                {
                    (Avalonia.Media.GradientStops stops, IDisposable d) = g.GradientStops.ToAvaGradientStopsSync(time);

                    switch (g)
                    {
                        case Media.LinearGradientBrush:
                            return (new Avalonia.Media.LinearGradientBrush { GradientStops = stops, }, d, null);

                        case Media.ConicGradientBrush:
                            return (new Avalonia.Media.ConicGradientBrush { GradientStops = stops, }, d, null);

                        case Media.RadialGradientBrush:
                            return (new Avalonia.Media.RadialGradientBrush { GradientStops = stops, }, d, null);
                    }
                }
                break;

            case Media.PerlinNoiseBrush noise:
                {
                    var imageBrush = new ImageBrush { Stretch = Avalonia.Media.Stretch.UniformToFill };
                    var d = AdaptEngineObject(
                        noise, time,
                        (o, rc) => o.ToResource(rc),
                        r =>
                        {
                            var previous = imageBrush.Source as IDisposable;
                            imageBrush.Source = DrawPreview(r);
                            previous?.Dispose();
                        });
                    return (imageBrush, Disposable.Create(() =>
                    {
                        d.Dispose();
                        var last = imageBrush.Source as IDisposable;
                        imageBrush.Source = null;
                        last?.Dispose();
                    }), null);
                }

            case Media.DrawableBrush db when fonts is not null:
                {
                    var imageBrush = new ImageBrush();
                    DrawableImageBrushHandler? handler = null;
                    var d = AdaptEngineObject(
                        db, time,
                        (o, rc) => o.ToResource(rc),
                        r =>
                        {
                            handler ??= new DrawableImageBrushHandler(r, imageBrush, RenderThread.Dispatcher);
                            handler.Update();
                        }, fonts, decoders);

                    return (
                        imageBrush,
                        System.Reactive.Disposables.Disposable.Create(() =>
                        {
                            d.Dispose();
                            handler?.Dispose();
                        }),
                        null);
                }
        }

        return default;
    }

    // A piece of the brush in its own size, as wide as the window that shows it.
    private static Avalonia.Media.Imaging.WriteableBitmap DrawPreview(Media.Brush.Resource brush)
    {
        const int Width = 304;
        const int Height = 120;
        using var bitmap = new Media.Bitmap(Width, Height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul);
        using (var canvas = new SkiaSharp.SKCanvas(bitmap.SKBitmap))
        using (var paint = new SkiaSharp.SKPaint())
        {
            new BrushConstructor(new Graphics.Rect(0, 0, Width, Height), brush, BlendMode.Src, RenderIntent.Preview, null).ConfigurePaint(paint);
            canvas.DrawRect(0, 0, Width, Height, paint);
        }

        return bitmap.ToAvaWriteableBitmap(null);
    }
}
