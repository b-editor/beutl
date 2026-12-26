using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Beutl.Controls;
using Beutl.Editor.Components.PropertyEditors.ViewModels;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The window beside a moving field that says how its value gets from one keyframe to the next.
internal sealed partial class MovementView : UserControl
{
    private IDisposable? _easingSubscription;

    public MovementView()
    {
        InitializeComponent();
        foreach (MovementKind kind in MovementKind.All)
            kinds.Children.Add(CreateChoice(kind));
    }

    private MovementViewModel? ViewModel => DataContext as MovementViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _easingSubscription?.Dispose();
        _easingSubscription = ViewModel?.Easing.Subscribe(easing =>
        {
            foreach (RadioButton choice in kinds.Children.OfType<RadioButton>())
                choice.IsChecked = ((MovementKind)choice.Tag!).Matches(easing);
        });
    }

    private RadioButton CreateChoice(MovementKind kind)
    {
        string name = kind.Name();
        var choice = new RadioButton
        {
            Tag = kind,
            // The application's style for radio buttons leaves room for a mark, which a card has none of.
            Padding = new Thickness(4, 8),
            [!ThemeProperty] = new DynamicResourceExtension("PropertyFieldCardRadioButton"),
            Content = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 6,
                Children =
                {
                    new EasingGraph
                    {
                        Width = 20,
                        Height = 20,
                        Easing = kind.Easing,
                        StrokeThickness = 1.6,
                        [!BorderBrushProperty] = new DynamicResourceExtension("SystemFillColorCautionBrush"),
                    },
                    new TextBlock
                    {
                        Text = name,
                        FontSize = 12,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                },
            },
        };
        AutomationProperties.SetName(choice, name);
        choice.Click += (_, _) => ViewModel?.SetEasing(kind);
        return choice;
    }

    private void PreviousClick(object? sender, RoutedEventArgs e) => ViewModel?.GoToPrevious();

    private void NextClick(object? sender, RoutedEventArgs e) => ViewModel?.GoToNext();

    private async void PlayClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
            await viewModel.PlayAsync();
    }

    private void RemoveClick(object? sender, RoutedEventArgs e) => ViewModel?.Remove();
}
