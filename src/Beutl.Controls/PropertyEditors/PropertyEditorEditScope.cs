using Avalonia.Controls;

namespace Beutl.Controls.PropertyEditors;

// A text box preserves its draft; the editor itself marks a direct value adjustment.
internal readonly ref struct PropertyEditorEditScope
{
    private readonly ref Control? _source;
    private readonly Control? _previous;

    public PropertyEditorEditScope(ref Control? source, Control current)
    {
        _source = ref source;
        _previous = source;
        source = current;
    }

    public void Dispose() => _source = _previous;
}

// Around a change of the text a box shows: a text selected as a whole stays so, as what is typed next replaces all of it.
// The value can change with the playhead while the box has the focus.
internal readonly ref struct WholeTextSelection
{
    private readonly TextBox? _box;

    public WholeTextSelection(TextBox? box)
    {
        if (
            box is { IsKeyboardFocusWithin: true, Text.Length: > 0 }
            && Math.Abs(box.SelectionEnd - box.SelectionStart) == box.Text.Length
        )
        {
            _box = box;
        }
    }

    public void Dispose() => _box?.SelectAll();
}
