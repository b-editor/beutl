using Beutl.Controls.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The wrapping of a text, above the numbers that belong to it, so it has a row of its own.
internal sealed class TextWrappingEditor : EnumEditor
{
    protected override Type StyleKeyOverride => typeof(EnumEditor);

    internal override double? SharedValueWidth => null;
}
