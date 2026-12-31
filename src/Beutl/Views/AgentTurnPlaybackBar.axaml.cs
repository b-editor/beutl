using System.Collections.Immutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Beutl.AgentHost;
using Beutl.Editor.Components.AgentTab;
using Beutl.Media;
using FluentIcons.Common;
using Brushes = Avalonia.Media.Brushes;

namespace Beutl.Views;

// In place of the seek bar and the footer of the preview, while what a turn of an agent changed is played: which of the changes
// it is, the way to the others, and the switch between before and after.
internal sealed partial class AgentTurnPlaybackBar : UserControl
{
    // Under these, the row has no room for the names, or for the steps.
    private const double NarrowWidth = 520;
    private const double TinyWidth = 290;

    private readonly AgentTurnPlayback _playback;
    private bool _isUpdating;

    public AgentTurnPlaybackBar(AgentTurnPlayback playback)
    {
        _playback = playback;
        InitializeComponent();
        previousButton.Click += (_, _) => playback.GoToPrevious();
        playButton.Click += (_, _) => playback.TogglePause();
        nextButton.Click += (_, _) => playback.GoToNext();
        exitButton.Click += (_, _) => playback.Stop(goBack: true);
        segments.Chosen += playback.GoTo;
        versions.SelectionChanged += (_, _) =>
        {
            if (!_isUpdating) _playback.ShowVersion(versions.SelectedItem == beforeItem);
        };
    }

    public void Show(AgentTurnPlaybackState state, bool isSoundOnly)
    {
        AgentTurnChange change = state.Current;
        bool isOneOfSeveral = state.Changes.Length > 1;
        row.Classes.Set("several", isOneOfSeveral);
        count.IsVisible = isOneOfSeveral;
        count.Text = string.Create(CultureInfo.CurrentCulture, $"{state.Index + 1} / {state.Changes.Length}");
        sound.IsVisible = isSoundOnly;
        name.Text = change.Name;
        detail.Text = change.Detail;
        playIcon.Icon = state.Status switch
        {
            AgentTurnPlaybackStatus.Playing => Icon.Pause,
            AgentTurnPlaybackStatus.Paused => Icon.Play,
            _ => Icon.ArrowClockwise,
        };
        _isUpdating = true;
        beforeItem.IsEnabled = state.HasBefore;
        versions.SelectedItem = state.ShowsBefore ? beforeItem : afterItem;
        _isUpdating = false;
        segments.Show([.. state.Changes.Select(item => item.GetRange(state.ShowsBefore))], state.Index);
    }

    public void ShowTime(MediaTime time) => segments.ShowTime(time);

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        bool isNarrow = e.NewSize.Width < NarrowWidth;
        row.Classes.Set("narrow", isNarrow);
        row.Classes.Set("tiny", e.NewSize.Width < TinyWidth);
        // The buttons are in the middle only where that leaves room for the switch.
        row.ColumnDefinitions[2].Width = isNarrow ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
    }
}

// A line for each of the changes, as long as it plays, filled as far as they were played. A click goes to one.
internal sealed class AgentTurnSegments : Control
{
    public static readonly StyledProperty<IBrush?> TrackProperty = AvaloniaProperty.Register<AgentTurnSegments, IBrush?>(nameof(Track));
    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<AgentTurnSegments, IBrush?>(nameof(Fill));

    private const double Thickness = 4;
    private const double Gap = 4;
    // One of very many keeps this much.
    private const double MinLength = 2;

    private ImmutableArray<TimeRange> _ranges = [];
    private int _index;
    private MediaTime _time;

    static AgentTurnSegments() => AffectsRender<AgentTurnSegments>(TrackProperty, FillProperty);

    public event Action<int>? Chosen;

    public IBrush? Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public void Show(ImmutableArray<TimeRange> ranges, int index)
    {
        _ranges = ranges;
        _index = index;
        InvalidateVisual();
    }

    public void ShowTime(MediaTime time)
    {
        _time = time;
        InvalidateVisual();
    }

    internal Rect[] GetSegments()
    {
        double gap = Math.Min(Gap, Bounds.Width / Math.Max(1, _ranges.Length) / 3);
        double room = Bounds.Width - (gap * (_ranges.Length - 1)), all = _ranges.Sum(range => range.Duration.ToSeconds());
        double least = Math.Min(MinLength, room / Math.Max(1, _ranges.Length)), rest = room - (least * _ranges.Length);
        var segments = new Rect[_ranges.Length];
        double x = 0;
        for (int i = 0; i < segments.Length; i++)
        {
            double width = least + (_ranges[i].Duration.ToSeconds() / all * rest);
            segments[i] = new Rect(x, (Bounds.Height - Thickness) / 2, width, Thickness);
            x += width + gap;
        }

        return segments;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        // Takes clicks over its whole height.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        Rect[] segments = GetSegments();
        for (int i = 0; i < segments.Length; i++)
        {
            context.DrawRectangle(Track, null, segments[i], 2, 2);
            double share = i < _index ? 1 : i > _index ? 0 : Math.Clamp((_time - _ranges[i].Start).ToSeconds() / _ranges[i].Duration.ToSeconds(), 0, 1);
            if (share > 0) context.DrawRectangle(Fill, null, segments[i].WithWidth(segments[i].Width * share), 2, 2);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        double x = e.GetPosition(this).X;
        int index = Array.FindLastIndex(GetSegments(), segment => segment.Left <= x + (Gap / 2));
        if (index >= 0) Chosen?.Invoke(index);
        e.Handled = true;
    }
}
