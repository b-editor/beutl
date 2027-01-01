using System.ComponentModel.DataAnnotations;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Serialization;

namespace Beutl.Graphics.Transformation;

[Display(Name = nameof(UndisplayableDataStrings.Item), ResourceType = typeof(UndisplayableDataStrings))]
public sealed partial class FallbackTransform : Transform, IFallback
{
    // A transform whose type did not load leaves its target where it is.
    public override Matrix CreateMatrix(CompositionContext context) => Matrix.Identity;
}

[SuppressResourceClassGeneration]
[FallbackType(typeof(FallbackTransform))]
[PresenterType(typeof(TransformPresenter))]
public abstract class Transform : EngineObject
{
    public abstract Matrix CreateMatrix(CompositionContext context);

    public override Resource ToResource(CompositionContext context)
    {
        var resource = new Resource();
        bool versionBumped = true;
        resource.Reconcile(this, context, ref versionBumped);
        return resource;
    }

    public new sealed class Resource : EngineObject.Resource
    {
        /// <summary>The matrix the transform applies, which is the identity while it is disabled.</summary>
        public Matrix Matrix { get; set; } = Matrix.Identity;

        public override void Reconcile(EngineObject obj, CompositionContext context, ref bool versionBumped)
        {
            base.Reconcile(obj, context, ref versionBumped);
            var transform = (Transform)obj;

            var oldMatrix = Matrix;
            // A disabled transform leaves its target where it is, as a disabled child of a group does (#4012).
            Matrix = IsEnabled ? transform.CreateMatrix(context) : Matrix.Identity;
            if (versionBumped) return;

            if (oldMatrix != Matrix)
            {
                versionBumped = true;
                Version++;
            }
        }
    }
}
