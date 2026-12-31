using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;

namespace Beutl.Controls.PropertyEditors;

// A word on a switch, with what it says of itself.
public sealed record SwitchWord(string Text, string? Tip = null);

// A switch between a few words that the view gives it, for a value without an editor of its own.
public class WordSwitchEditor : SwitchEditor
{
    public static readonly DirectProperty<WordSwitchEditor, int> SelectedIndexProperty =
        AvaloniaProperty.RegisterDirect<WordSwitchEditor, int>(
            nameof(SelectedIndex),
            o => o.SelectedIndex,
            (o, v) => o.SelectedIndex = v,
            defaultBindingMode: BindingMode.TwoWay);

    // As many as there were when the switch was first shown.
    public static readonly StyledProperty<IReadOnlyList<SwitchWord>> WordsProperty =
        AvaloniaProperty.Register<WordSwitchEditor, IReadOnlyList<SwitchWord>>(nameof(Words), []);

    private TabStripItem[] _items = [];

    public int SelectedIndex
    {
        get;
        set
        {
            if (SetAndRaise(SelectedIndexProperty, ref field, value)) ShowValue();
        }
    }

    public IReadOnlyList<SwitchWord> Words
    {
        get => GetValue(WordsProperty);
        set => SetValue(WordsProperty, value);
    }

    private protected override int SelectedChoice => SelectedIndex;

    private protected override IEnumerable<TabStripItem> CreateItems()
    {
        _items = [.. Words.Select((_, index) => new TabStripItem { Tag = index })];
        ShowWords();
        return _items;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WordsProperty) ShowWords();
    }

    private protected override void Choose(object choice) => SelectedIndex = (int)choice;

    private void ShowWords()
    {
        foreach ((TabStripItem item, SwitchWord word) in _items.Zip(Words))
        {
            item.Content = word.Text;
            ToolTip.SetTip(item, word.Tip);
        }
    }
}
