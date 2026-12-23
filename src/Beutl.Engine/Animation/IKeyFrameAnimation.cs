using Beutl.Engine.Expressions;
using Beutl.Validation;

namespace Beutl.Animation;

// Where local time 0 falls in an evaluation, which ToScene cannot tell: a start handle being dragged moves it.
internal interface IKeyFrameTimeOrigin
{
    MediaTime GetTimeOrigin(EvaluationContext context);
}

// A KeyFrameAnimation<T> seen without its value type.
public interface IKeyFrameAnimation : IPropertyAnimation
{
    IListProperty<IKeyFrame> KeyFrames { get; }

    IProperty<bool> UseGlobalClock { get; }

    new Type ValueType { get; }

    MediaTime Duration { get; }

    MediaTime ToLocal(MediaTime sceneTime);

    MediaTime ToScene(MediaTime localTime);

    IValidator? Validator { get; set; }

    (IKeyFrame? Previous, IKeyFrame? Next) GetPreviousAndNextKeyFrame(IKeyFrame keyframe);

    (IKeyFrame? Previous, IKeyFrame? Next) GetPreviousAndNextKeyFrame(MediaTime timeSpan);
}
