namespace Beutl.Animation;

// An animation at the bottom of a property's expression chain.
public interface IPropertyAnimation : IExpression, ICoreObject, INotifyEdited, IHierarchical
{
    Type ValueType { get; }

    // Adopts the settings of the property holding it, such as its validator. The property calls it on attachment
    // and whenever its validator changes.
    void Configure(IProperty owner);
}

public interface IPropertyAnimation<T> : IPropertyAnimation, IExpression<T>
{
    T EvaluateAt(MediaTime time);
}

public interface IComponentAnimation : IPropertyAnimation
{
    IReadOnlyList<IProperty> Components { get; }
}

public interface IComponentAnimation<T> : IComponentAnimation, IPropertyAnimation<T>
{
    // Each component's value at time, as an editor shows it: that of its keyframe there, or what its keyframes make.
    T GetEditingValue(MediaTime time);

    // Writes the components in which value differs from GetEditingValue, each to its keyframe at time. This adds none, so
    // a component without one there takes the value in its next keyframe, or else in its last.
    void SetValue(T value, MediaTime time);

    void TransformValues(Func<T, T> transform, MediaTime time);
}

// Separated components read and written in the keyframes that an editor picks, as it finds them by the frames of its
// scene and can add one.
internal interface IComponentKeyFrames<T>
{
    // Each component's value in the keyframe that pick gives of its animation, or what its keyframes make at the time that
    // toKeyTime gives on their clock where pick gives none. time is that of the timeline, for expressions.
    T GetEditingValue(MediaTime time, Func<IKeyFrameAnimation, MediaTime> toKeyTime, Func<IKeyFrameAnimation, IKeyFrame?> pick);

    // Writes the components in which value differs from shown, each to the keyframe that pick gives of its animation.
    void SetValue(T value, T shown, Func<IKeyFrameAnimation, IKeyFrame?> pick);
}

internal interface IComponentInterpolator<T>
{
    T Interpolate(KeyFrameAnimation<T> animation, float progress, T previous, T next, MediaTime previousTime, MediaTime nextTime, MediaTime time);

    // Whether Interpolate is the track's own linear interpolation, so arithmetic on the keys extends it exactly.
    bool InterpolatesLinearly => false;
}

// The owner of an animation whose interpolation brings each value to a form of its own before it blends them, as a mesh
// warp brings a mesh to its own divisions. How far the value rises between two keyframes is read in that form.
internal interface IInterpolationForm
{
    // value as the interpolation of animation takes it at time, which is on the animation's clock.
    object ToInterpolationForm(IKeyFrameAnimation animation, object value, MediaTime time);
}
