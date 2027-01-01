using System.ComponentModel.DataAnnotations;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Serialization;

namespace Beutl.Graphics;

/// <summary>Where a drawable without a size of its own takes one from.</summary>
public enum DrawableSizing
{
    /// <summary>It is as large as the scene.</summary>
    [Display(Name = nameof(GraphicsStrings.DrawableSizing_Scene), ResourceType = typeof(GraphicsStrings))]
    Scene,

    /// <summary>Its width and its height say how large it is.</summary>
    [Display(Name = nameof(GraphicsStrings.DrawableSizing_Custom), ResourceType = typeof(GraphicsStrings))]
    Custom,
}

internal static class DrawableSizingExtensions
{
    // 0 was the scene's size before there was a choice, and still is where only one of the two was set.
    public static float Resolve(this DrawableSizing sizing, float extent, float available)
    {
        float resolved = sizing == DrawableSizing.Scene || extent == 0 ? available : extent;
        return float.IsFinite(resolved) ? Math.Max(resolved, 0) : 0;
    }

    // What was saved before there was a choice has a size of its own when it has one that is not 0.
    public static void ReadSizing(
        this ICoreSerializationContext context, IProperty<DrawableSizing> sizing, params IExpressionProperty<float>[] extents)
    {
        if (context.Contains(sizing.Name)) return;

        if (extents.Any(extent => PersistedMembers.Has(context, extent.Name)
                && (extent.Value != 0 || extent.HasExpression || extent.GetPropertyAnimation() is not null)))
        {
            sizing.Value = DrawableSizing.Custom;
        }
    }
}
