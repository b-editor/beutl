using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Beutl.Editor.Components.PropertyEditors.Views;

internal enum EffectStatusMark
{
    None,
    Waiting,
    Stopped,
    Failed,
    Warning,
}

// What the row says. Null leaves a part out. StopTip names the button that stops what goes on, and Link is the words of the button
// that does something about the state.
internal sealed record EffectStatus(
    string Text,
    string? Detail = null,
    EffectStatusMark Mark = EffectStatusMark.None,
    string? StopTip = null,
    string? Link = null,
    double? Progress = null,
    bool IsIndeterminate = false,
    string? ToolTip = null);

// The row above the fields of an effect that tells what it is still working out, how far that is, and what can be done about it.
internal sealed partial class EffectStatusRow : UserControl
{
    // Where the row starts, past the start of the fields below it.
    private const double RowStart = 3;

    public EffectStatusRow()
    {
        InitializeComponent();
        Margin = new Avalonia.Thickness(RowStart, 0, 0, 0);
        IsVisible = false;
        stopButton.Click += OnActionClick;
        linkButton.Click += OnActionClick;
    }

    // The one button that is there was clicked.
    public event Action? ActionClick;

    public void Show(EffectStatus? status)
    {
        IsVisible = status is not null;
        if (status is null) return;

        mark.IsVisible = status.Mark != EffectStatusMark.None;
        waitingMark.IsVisible = status.Mark == EffectStatusMark.Waiting;
        stoppedMark.IsVisible = status.Mark == EffectStatusMark.Stopped;
        failedMark.IsVisible = status.Mark == EffectStatusMark.Failed;
        warningMark.IsVisible = status.Mark == EffectStatusMark.Warning;

        var inlines = new InlineCollection { new Run(status.Text) };
        if (status.Detail is { } detail)
        {
            var rest = new Run($" {detail}");
            rest.Bind(TextElement.ForegroundProperty, this.GetResourceObservable("TextSecondaryBrush"));
            inlines.Add(rest);
        }

        text.Inlines = inlines;
        text.FontFeatures = [FontFeature.Parse("tnum")];
        ToolTip.SetTip(this, status.ToolTip);

        stopButton.IsVisible = status.StopTip is not null;
        ToolTip.SetTip(stopButton, status.StopTip);
        AutomationProperties.SetName(stopButton, status.StopTip);
        linkButton.IsVisible = status.Link is not null;
        linkButton.Content = status.Link;

        progress.IsVisible = status.Progress is not null || status.IsIndeterminate;
        progress.IsIndeterminate = status.IsIndeterminate;
        progress.Value = status.Progress ?? 0;
    }

    private void OnActionClick(object? sender, RoutedEventArgs e) => ActionClick?.Invoke();
}
