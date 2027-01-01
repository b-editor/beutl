using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The window beside a moving field that says how its value gets from one keyframe to the next.
internal sealed partial class MovementView : UserControl
{
    private readonly CompositeDisposable _subscriptions = [];
    private readonly EasingPicker _easings = new();

    public MovementView()
    {
        InitializeComponent();
        easings.Child = _easings;
        editingButtons.Opened += (_, _) => Left?.Invoke(this, EventArgs.Empty);
    }

    // Raised when the keyframes are open where they are edited in full, which leaves nothing to do here.
    public event EventHandler? Left;

    // Raised when the window of the value's loop is asked for.
    public event EventHandler? LoopRequested;

    private MovementViewModel? ViewModel => DataContext as MovementViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _subscriptions.Clear();
        if (ViewModel is not { } viewModel) return;

        _easings.Items = viewModel.EasingItems;
        var connection = new SerialDisposable();
        _subscriptions.Add(connection);
        _subscriptions.Add(viewModel.Easings.Subscribe(easings =>
        {
            // Before the next one, so that a drag that goes on ends with the keyframe it began with.
            connection.Disposable = null;
            connection.Disposable = easings?.Connect(_easings);
        }));
        _subscriptions.Add(viewModel.Loop.CombineLatest(viewModel.HasOtherExpression).Subscribe(state =>
        {
            (KeyFrameLoop? loop, bool isOther) = state;
            loopIcon.Mode = loop?.Mode;
            loopText.Text = isOther ? NodeGraphStrings.Port_Expression : LoopView.GetName(loop?.Mode);
        }));
    }

    private void PreviousClick(object? sender, RoutedEventArgs e) => ViewModel?.GoToPrevious();

    private void NextClick(object? sender, RoutedEventArgs e) => ViewModel?.GoToNext();

    private async void PlayClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel) await viewModel.PlayAsync();
    }

    private void LoopClick(object? sender, RoutedEventArgs e) => LoopRequested?.Invoke(this, EventArgs.Empty);

    private void RemoveClick(object? sender, RoutedEventArgs e) => ViewModel?.Remove();
}
