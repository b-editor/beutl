using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.ViewModels.Export;

// The part of the scene that is exported, and the picture of it.
internal sealed partial class ExportPanelViewModel
{
    // The part of the scene that is exported, or null for all of it. As times, so that it stays where it is when the scene
    // becomes longer.
    private TimeRange? _range;
    private bool _isShowingRange;

    // The range as parts of the scene, from 0 to 1.
    public ReactivePropertySlim<double> RangeStart { get; } = new();

    public ReactivePropertySlim<double> RangeEnd { get; } = new(1);

    public ReactivePropertySlim<bool> HasRange { get; } = new();

    public ReactivePropertySlim<string> RangeText { get; } = new("");

    private TimeRange SceneRange => new(Scene.Start.Value, Scene.Duration.Value);

    // Seconds alone would say little of a range in a scene this short.
    private bool IsShort => ExportedRange.Duration.ToSeconds() < 20;

    private TimeRange ExportedRange => _range ?? SceneRange;

    // The two ends of the bar say what is exported, to the frame.
    private void OnRangeDragged()
    {
        if (_isShowingRange || Draft.Value is null) return;

        TimeRange scene = SceneRange;
        Rational rate = Scene.GetFrameRate();
        if (RangeStart.Value <= 0 && RangeEnd.Value >= 1)
        {
            _range = null;
        }
        else
        {
            // There is always a frame between them, and it is one of the scene.
            var frame = MediaTime.FromFrames(1, rate);
            MediaTime last = scene.End - frame > scene.Start ? scene.End - frame : scene.Start;
            MediaTime start = scene.Start + Part(RangeStart.Value);
            if (start > last) start = last;
            MediaTime end = scene.Start + Part(RangeEnd.Value);
            _range = TimeRange.FromRange(start, end > start ? end : start + frame);
        }

        DescribeRange();
        ApplyChoices();

        MediaTime Part(double part) => new MediaTime((long)(scene.Duration.Flicks * part)).RoundToFrame(rate, MidpointRounding.AwayFromZero);
    }

    // Puts the ends of the bar where the range is in the scene as it is now.
    private void ShowRange()
    {
        TimeRange scene = SceneRange;
        if (_range is { } range)
        {
            MediaTime start = range.Start > scene.Start ? range.Start : scene.Start;
            MediaTime end = range.End < scene.End ? range.End : scene.End;
            _range = start >= end || (start == scene.Start && end == scene.End) ? null : TimeRange.FromRange(start, end);
        }

        _isShowingRange = true;
        RangeStart.Value = _range is { } from ? PartOf(from.Start) : 0;
        RangeEnd.Value = _range is { } to ? PartOf(to.End) : 1;
        _isShowingRange = false;
        DescribeRange();
        Draft.Value?.Range.Value = _range;
    }

    private void SetRange(TimeRange? range)
    {
        _range = range;
        ShowRange();
        ApplyChoices();
    }

    private void DescribeRange()
    {
        HasRange.Value = _range is not null;
        TimeRange range = ExportedRange;
        RangeText.Value = $"{ExportFormat.Length(range.Start - Scene.Start.Value, IsShort)} – {ExportFormat.Length(range.End - Scene.Start.Value, IsShort)}";
    }

    private double PartOf(MediaTime time) => (double)(time - SceneRange.Start).Flicks / Math.Max(1, SceneRange.Duration.Flicks);

    public void ResetRange() => SetRange(null);

    // The picture shows what the range starts with, or ends with while its end is dragged.
    public ReactivePropertySlim<bool> IsEndDragged { get; } = new();

    private void UpdateThumbnail()
    {
        if (!IsOpen.Value || !ShowsPicture.Value || Draft.Value is not { } draft) return;

        TimeRange range = ExportedRange;
        MediaTime time = IsEndDragged.Value ? range.End - MediaTime.FromFrames(1, Scene.GetFrameRate()) : FrameToShow(range, _range is not null);
        PixelSize output = draft.Controller.Value?.VideoSettings.DestinationSize.Value ?? Scene.FrameSize.Value;
        var picture = (SceneVersion.Value, time, output, draft.FrameFit.Value);
        if (_picture == picture) return;

        _picture = picture;
        Thumbnail.Show(time, output, draft.FrameFit.Value);
    }

    // What the picture shows, so that the settings that change nothing of it leave it alone.
    private (int, MediaTime, PixelSize, FrameFitMode) _picture;

    // The start of a whole scene is often still empty.
    private static MediaTime FrameToShow(TimeRange range, bool isPart)
        => isPart ? range.Start : range.Start + new MediaTime(range.Duration.Flicks / 3);
}
