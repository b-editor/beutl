using Avalonia.Controls;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Editor.Components.Clipping;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Models;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.TimelineTab.Views;

// Where the sounds of the scene together are over 0 dB, on the lower edge of the ruler.
public sealed partial class TimelineTabView
{
    // The tip has room for the names of so many sounds.
    private const int MaxNamedSounds = 3;

    // What the tip of the ruler is about.
    private object? _toldOfRuler;
    private ClippingRange? _hoveredClipping;

    private void SubscribeClipping(TimelineTabViewModel viewModel)
    {
        if (viewModel.EditorContext.GetService<ClippingMonitor>() is not { } monitor) return;

        EventHandler changed = (_, _) => Scale.SetClippings(monitor.Mix);
        monitor.Changed += changed;
        Scale.SetClippings(monitor.Mix);
        Disposable.Create(() =>
        {
            monitor.Changed -= changed;
            Scale.SetClippings([]);
            _hoveredClipping = null;
            TellRuler(viewModel);
        }).DisposeWith(_disposables);
    }

    // The ruler has one tip. A mark of clipping lies over the line of the frames that are kept.
    private void TellRuler(TimelineTabViewModel viewModel)
    {
        object? found = _hoveredClipping ?? (object?)viewModel.TargetedCache.Value;
        if (Equals(found, _toldOfRuler)) return;

        _toldOfRuler = found;
        ToolTip.SetTip(Scale, found switch
        {
            ClippingRange range => ClippingText.CreateToolTip(ClippingText.MixPeak(range), DescribeSounds(viewModel.Scene, range)),
            CacheBlock frames => CachedFramesText.Describe(frames,
                viewModel.BufferStatus.CalculateCacheByteCount(frames.StartFrame, frames.StartFrame + frames.LengthFrame),
                viewModel.FrameRate.Value, viewModel.TimeDisplayFormat.Value),
            _ => null,
        });
    }

    // The names of what is heard there, from the top layer down.
    private static string DescribeSounds(Scene scene, ClippingRange range)
    {
        var time = Beutl.Media.TimeRange.FromRange(range.Start, range.End);
        SceneLayerSnapshot layers = SceneLayerSnapshot.Build(scene);
        string[] names =
        [
            .. scene.Children
                .Where(element => element.IsEnabled.Value && element.Range.Intersects(time)
                    && !layers.ShouldSkip(element.ZIndex.Value, CompositionTarget.Audio) && element.Objects.OfType<Sound>().Any())
                .OrderBy(element => element.ZIndex.Value)
                .Select(element => element.Name.Value),
        ];
        string shown = string.Join(CultureInfo.CurrentCulture.TextInfo.ListSeparator + " ", names.Take(MaxNamedSounds));
        return names.Length > MaxNamedSounds
            ? string.Format(CultureInfo.CurrentCulture, Strings.Clipping_AndMore, shown, names.Length - MaxNamedSounds)
            : shown;
    }
}
