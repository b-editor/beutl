using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.Narration;

// Over the preview: the seconds that are left before a recording begins, and a red outline while it goes on. The colors do not follow the
// theme, as they lie on the picture.
internal sealed class NarrationCountView : Panel
{
    private readonly Border _dim = new() { Background = new SolidColorBrush(Color.FromArgb(87, 0, 0, 0)) };
    private readonly Border _outline = new() { BorderThickness = new Thickness(2) };
    private readonly TextBlock _count = new()
    {
        FontSize = 108,
        Foreground = Brushes.White,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Effect = new DropShadowEffect { BlurRadius = 18, OffsetX = 0, OffsetY = 2, Opacity = 0.6 },
    };

    public NarrationCountView()
    {
        IsHitTestVisible = false;
        _outline[!Border.BorderBrushProperty] = _outline.GetResourceObservable("ErrorBrush").ToBinding();
        Children.AddRange([_dim, _count, _outline]);
        Show(NarrationState.Off, 0);
    }

    public IDisposable Follow(NarrationSession session) => session.State.CombineLatest(session.Count, static (state, count) => (state, count))
        .Subscribe(now => Show(now.state, now.count));

    private void Show(NarrationState state, int count)
    {
        bool counts = state == NarrationState.Counting && count > 0;
        _dim.IsVisible = _count.IsVisible = counts;
        _outline.IsVisible = state == NarrationState.Recording;
        IsVisible = counts || _outline.IsVisible;
        if (counts) _count.Text = count.ToString(CultureInfo.CurrentCulture);
    }
}
