using Avalonia.Controls;
using Avalonia.Media;

namespace Beutl.Views.Dock;

// What the places that close showed, drawn over what takes their room. It is gone already for everything else.
internal sealed class ClosingPictures : Control
{
    private readonly Func<IEnumerable<PanePlace>> _places;

    public ClosingPictures(Func<IEnumerable<PanePlace>> places)
    {
        _places = places;
        IsHitTestVisible = false;
    }

    public override void Render(DrawingContext context)
    {
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        foreach (PanePlace place in _places())
            place.Draw(context, scale);
    }
}
