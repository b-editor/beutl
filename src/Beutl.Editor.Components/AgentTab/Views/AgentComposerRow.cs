using Avalonia;
using Avalonia.Controls;

namespace Beutl.Editor.Components.AgentTab.Views;

// The row under the prompt. It says the room it has before it measures, so that what does not fit can give way first.
internal sealed class AgentComposerRow : Grid
{
    public Action<double>? Fitting { get; set; }

    protected override Type StyleKeyOverride => typeof(Grid);

    protected override Size MeasureOverride(Size constraint)
    {
        Fitting?.Invoke(constraint.Width);
        return base.MeasureOverride(constraint);
    }
}
