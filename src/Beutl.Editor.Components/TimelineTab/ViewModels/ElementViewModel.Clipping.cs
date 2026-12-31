using Beutl.Audio;
using Beutl.Editor.Components.Clipping;
using Beutl.Editor.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class ElementViewModel
{
    // Where the sound of the element alone is over 0 dB, from the start of the element.
    internal ReactivePropertySlim<IReadOnlyList<ClippingRange>> Clippings { get; } = new([]);

    private void InitializeClippingMarks()
    {
        Clippings.AddTo(_disposables);
        if (Timeline.EditorContext.GetService<ClippingMonitor>() is not { } monitor) return;

        EventHandler changed = (_, _) => Show();
        monitor.Changed += changed;
        Disposable.Create(() => monitor.Changed -= changed).AddTo(_disposables);
        Show();

        void Show()
        {
            // The waveform is that of the first sound.
            IReadOnlyList<ClippingRange> ranges = Model.Objects.OfType<Sound>().FirstOrDefault() is { } sound ? monitor.GetRanges(sound) : [];
            if (!Clippings.Value.SequenceEqual(ranges)) Clippings.Value = ranges;
        }
    }
}
