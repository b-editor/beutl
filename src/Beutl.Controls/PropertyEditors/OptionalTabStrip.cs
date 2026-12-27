using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace Beutl.Controls.PropertyEditors;

// A tab strip of which none can be selected, for a value that need not be one of the tabs. A plain one then selects its first.
internal sealed class OptionalTabStrip : TabStrip
{
    public OptionalTabStrip()
    {
        SelectionMode = SelectionMode.Single;
    }

    protected override Type StyleKeyOverride => typeof(TabStrip);
}
