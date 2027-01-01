using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Graphics.Effects;

/// <summary>Which part <see cref="DiagonalClipping"/> keeps.</summary>
public enum DiagonalClippingKeep
{
    /// <summary>What is on one side of the line.</summary>
    [Display(Name = nameof(GraphicsStrings.DiagonalClippingKeep_OneSide), ResourceType = typeof(GraphicsStrings))]
    OneSide,

    /// <summary>A band along the line.</summary>
    [Display(Name = nameof(GraphicsStrings.DiagonalClippingKeep_InsideBand), ResourceType = typeof(GraphicsStrings))]
    InsideBand,

    /// <summary>Everything but a band along the line.</summary>
    [Display(Name = nameof(GraphicsStrings.DiagonalClippingKeep_OutsideBand), ResourceType = typeof(GraphicsStrings))]
    OutsideBand,
}
