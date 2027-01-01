using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.Services;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Serialization;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed class InlineKeyFrameViewModel : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<InlineKeyFrameViewModel>();
    private readonly CompositeDisposable _disposables = [];

    public InlineKeyFrameViewModel(IKeyFrame keyframe, IKeyFrameAnimation animation,
        InlineAnimationLayerViewModel parent)
    {
        Model = keyframe;
        Animation = animation;
        Timeline = parent.Timeline;
        Parent = parent;

        Left = ((KeyFrame)keyframe).KeyTime.GetObservable()
            .CombineLatest(Timeline.Options)
            .Select(item => item.First.TimeToPixel(item.Second.Scale))
            .ToReactiveProperty()
            .DisposeWith(_disposables);

        CopyCommand = new AsyncReactiveCommand()
            .WithSubscribe(CopyAsync)
            .DisposeWith(_disposables);

        PasteCommand = new AsyncReactiveCommand()
            .WithSubscribe(() => PasteAsync())
            .DisposeWith(_disposables);

        RemoveCommand = new ReactiveCommand()
            .WithSubscribe(Remove)
            .DisposeWith(_disposables);
    }

    public InlineAnimationLayerViewModel Parent { get; }

    public IKeyFrame Model { get; }

    public IKeyFrameAnimation Animation { get; }

    public TimelineTabViewModel Timeline { get; }

    public ReactiveProperty<double> Left { get; }

    // The scene time the key times count from, and the row draws them from: the start of the object the animation
    // belongs to, or 0 on the global clock.
    internal MediaTime TimeOrigin => AnimationOperations.GetTimeOrigin(Animation);

    // Those of the line that the keyframe stands for.
    internal KeyFrameEasings CreateEasings() => CreateEasings(KeyFrameEasings.FindLines(Animation.KeyFrames, Model));

    // That of the line to this keyframe.
    internal KeyFrameEasings CreateLineEasing() => CreateEasings([Model]);

    private KeyFrameEasings CreateEasings(IKeyFrame[] lines) => new(lines, Timeline.EditorContext, () => Parent.IsEditable);

    public AsyncReactiveCommand CopyCommand { get; }

    public AsyncReactiveCommand PasteCommand { get; }

    public ReactiveCommand RemoveCommand { get; }

    private async Task CopyAsync()
    {
        await KeyFrameClipboardCommands.CopyAsync(Timeline.EditorContext, Model, BeutlClipboardFormats.KeyFrame, ex =>
        {
            _logger.LogError(ex, "Failed to copy keyframe");
            Timeline.EditorContext.GetRequiredService<INotificationService>().ShowError(Strings.Copy, MessageStrings.FailedToCopyKeyframe);
        });
    }

    internal async Task PasteAsync(IClipboardGateway? clipboard = null)
    {
        if (!Parent.IsEditable) return;
        clipboard ??= AvaloniaClipboardGateway.Resolve(Timeline.EditorContext);
        if (clipboard == null) return;

        try
        {
            if (await clipboard.TryGetStringAsync(BeutlClipboardFormats.KeyFrame) is { } json
                && JsonNode.Parse(json) is JsonObject jsonObj)
            {
                ApplyPastedKeyFrame(jsonObj);
                return;
            }
            else if (await clipboard.TryGetStringAsync(BeutlClipboardFormats.KeyFrameSelection) is { } selectionJson)
            {
                if (!Parent.IsEditable || !ReferenceEquals(Parent.Property.Animation, Animation)
                    || !Animation.KeyFrames.Contains(Model)) return;
                Parent.PasteSelection(selectionJson, Model.KeyTime.Value);
                return;
            }

            Timeline.EditorContext.GetRequiredService<INotificationService>().ShowWarning(Strings.Paste, MessageStrings.InvalidKeyframeDataFormat);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to paste keyframe");
            Timeline.EditorContext.GetRequiredService<INotificationService>().ShowError(Strings.Paste, MessageStrings.FailedToPasteKeyframe);
        }
    }

    private void ApplyPastedKeyFrame(JsonObject jsonObj)
    {
        // Re-check after the awaited clipboard read: the clip or its layer may have been
        // locked while it was pending, and the writes below must honor that.
        if (!Parent.IsEditable) return;

        if (!jsonObj.TryGetDiscriminator(out Type? type))
        {
            Timeline.EditorContext.GetRequiredService<INotificationService>().ShowWarning(Strings.Paste, MessageStrings.InvalidKeyframeDataFormat_MissingType);
            return;
        }

        if (!type.IsAssignableTo(typeof(KeyFrame)))
        {
            Timeline.EditorContext.GetRequiredService<INotificationService>().ShowWarning(Strings.Paste, MessageStrings.InvalidKeyframeDataFormat_TypeIsNotKeyFrame);
            return;
        }

        KeyFrame newKeyFrame = (KeyFrame)Activator.CreateInstance(type)!;
        CoreSerializer.PopulateFromJsonObject(newKeyFrame, jsonObj);
        HistoryManager history = Timeline.EditorContext.GetRequiredService<HistoryManager>();

        if (type.GenericTypeArguments[0] != Parent.Property.PropertyType)
        {
            Model.Easing.Value = newKeyFrame.Easing.Value;
            history.Commit(CommandNames.ChangeEasing);
            Timeline.EditorContext.GetRequiredService<INotificationService>().ShowWarning(Strings.GraphEditor,
                MessageStrings.KeyframePropertyTypeMismatch_EasingApplied);
        }
        else
        {
            newKeyFrame.KeyTime.Value = Model.KeyTime.Value;
            int index = Animation.KeyFrames.IndexOf(Model);
            Animation.KeyFrames.Remove(Model);
            Animation.KeyFrames.Insert(index, (IKeyFrame)newKeyFrame);
            history.Commit(CommandNames.PasteKeyFrame);
        }
    }

    private void Remove()
    {
        if (!Parent.IsEditable) return;
        HistoryManager history = Timeline.EditorContext.GetRequiredService<HistoryManager>();
        AnimationOperations.RemoveKeyFrame(
            animation: Animation,
            keyframe: Model,
            logger: _logger);
        history.Commit(CommandNames.RemoveKeyFrame);
    }

    public void UpdateKeyTime()
    {
        if (!Parent.IsEditable) return;
        float scale = Timeline.Options.Value.Scale;
        Rational rate = Timeline.Scene.GetFrameRate();
        HistoryManager history = Timeline.EditorContext.GetRequiredService<HistoryManager>();

        MediaTime time = Left.Value.PixelToTime(scale).RoundToFrame(rate, MidpointRounding.AwayFromZero);
        SplineEasingHelper.Move(Animation, Model, time);
        history.Commit(CommandNames.MoveKeyFrame);

        Left.Value = time.TimeToPixel(scale);
    }

    // Where the key stops when dragged to a scene time: the targets of the timeline's other drags, element edges and the
    // keys of the other open rows, else a line of the BPM grid. Its own row's keys are no target, as a key dragged to a
    // frame beside its neighbour would land on it.
    internal SnapResult SnapTime(MediaTime time, bool disabled)
    {
        IEnumerable<MediaTime> keys = Timeline.Inlines
            .Where(row => !ReferenceEquals(row, Parent))
            .SelectMany(row => row.Items)
            .Select(item => item.Animation.ToScene(item.Model.KeyTime.Value));
        SnapResult snap = Timeline.SnapTime(time, Timeline.Options.Value.Scale, disabled, exclude: null, extra: keys);
        if (!snap.DidSnap) return snap;

        // Key times stay on the frames of their own clock, so with an origin between the scene's frames a key lands on
        // the frame nearest its target. It is shown there during the drag too, rather than moving on release.
        MediaTime origin = TimeOrigin;
        Rational rate = Timeline.Scene.GetFrameRate();
        return snap with { Time = origin + (snap.Time - origin).RoundToFrame(rate, MidpointRounding.AwayFromZero) };
    }

    // For a cancelled drag: restores only the view and leaves the model as it is.
    public void RestoreVisualFromModel()
    {
        float scale = Timeline.Options.Value.Scale;
        Left.Value = Model.KeyTime.Value.TimeToPixel(scale);
    }

    public void ReflectModelKeyTime()
    {
        float scale = Timeline.Options.Value.Scale;
        Rational rate = Timeline.Scene.GetFrameRate();

        MediaTime time = Left.Value.PixelToTime(scale).RoundToFrame(rate, MidpointRounding.AwayFromZero);

        Left.Value = time.TimeToPixel(scale);

        Model.KeyTime.Value = time;
    }

    public void Dispose()
    {
        _disposables.Dispose();
    }
}
