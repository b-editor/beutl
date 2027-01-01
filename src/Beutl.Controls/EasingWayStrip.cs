using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace Beutl.Controls;

// A switch that can have none of its places taken, as for several values that differ.
internal sealed class EasingWayStrip : TabStrip
{
    public EasingWayStrip()
    {
        SelectionMode = SelectionMode.Single;
    }

    protected override Type StyleKeyOverride => typeof(TabStrip);
}
