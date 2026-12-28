using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The window that says how a value goes on before and after its keyframes.
internal sealed partial class LoopView : UserControl
{
    private static readonly LoopSide[] s_sides = [LoopSide.Before, LoopSide.After, LoopSide.Both];
    private readonly CompositeDisposable _subscriptions = [];

    public LoopView()
    {
        InitializeComponent();
        foreach (LoopMode? mode in (ReadOnlySpan<LoopMode?>)[null, .. Enum.GetValues<LoopMode>()])
            kinds.Children.Add(CreateChoice(mode));
        sides.SelectionChanged += (_, _) =>
        {
            if (sides.SelectedIndex is >= 0 and var index) ViewModel?.SetSide(s_sides[index]);
        };
        graph.SeekRequested += (_, position) => ViewModel?.Seek(position);
    }

    private LoopViewModel? ViewModel => DataContext as LoopViewModel;

    // Null is for no loop.
    public static string GetName(LoopMode? mode) => mode switch
    {
        null => Strings.Loop_None,
        LoopMode.Cycle => Strings.Loop_Cycle,
        LoopMode.PingPong => Strings.Loop_PingPong,
        LoopMode.Offset => Strings.Loop_Offset,
        _ => Strings.Loop_Continue,
    };

    private static string Describe(LoopMode? mode) => mode switch
    {
        null => Strings.Loop_None_Description,
        LoopMode.Cycle => Strings.Loop_Cycle_Description,
        LoopMode.PingPong => Strings.Loop_PingPong_Description,
        LoopMode.Offset => Strings.Loop_Offset_Description,
        _ => Strings.Loop_Continue_Description,
    };

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _subscriptions.Clear();
        if (ViewModel is not { } viewModel) return;

        foreach (RadioButton choice in kinds.Children.OfType<RadioButton>())
        {
            bool carriesOn = choice.Tag is LoopMode.Offset or LoopMode.Continue;
            choice.IsEnabled = !carriesOn || viewModel.CanCarryOn;
            ToolTip.SetTip(choice, choice.IsEnabled ? Describe(choice.Tag as LoopMode?) : Strings.Loop_NeedsNumbers);
        }

        _subscriptions.Add(viewModel.Loop.Subscribe(loop =>
        {
            foreach (RadioButton choice in kinds.Children.OfType<RadioButton>())
                choice.IsChecked = choice.Tag as LoopMode? == loop?.Mode;
        }));
        _subscriptions.Add(viewModel.Side.Subscribe(side => sides.SelectedIndex = Array.IndexOf(s_sides, side)));
    }

    private RadioButton CreateChoice(LoopMode? mode)
    {
        string name = GetName(mode);
        var choice = new RadioButton
        {
            Tag = mode,
            // The application's style for radio buttons leaves room for a mark, which a card has none of. The names need all of
            // the width.
            Padding = new Thickness(0, 8),
            [!ThemeProperty] = new DynamicResourceExtension("PropertyFieldCardRadioButton"),
            Content = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new LoopKindIcon
                    {
                        Width = 46,
                        Height = 24,
                        Mode = mode,
                        [!LoopKindIcon.StrokeProperty] = new DynamicResourceExtension("SystemFillColorCautionBrush"),
                    },
                    // Not every language has a word that fits.
                    new TextBlock { Text = name, FontSize = 12, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                },
            },
        };
        ToolTip.SetShowOnDisabled(choice, true);
        AutomationProperties.SetName(choice, name);
        choice.Click += (_, _) => ViewModel?.SetMode(mode);
        return choice;
    }

    private void ReplaceClick(object? sender, RoutedEventArgs e) => ViewModel?.Replace();
}
