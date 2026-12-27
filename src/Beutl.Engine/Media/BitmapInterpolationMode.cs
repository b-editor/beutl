using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.Media;

/// <summary>
/// Controls the performance and quality of bitmap scaling.
/// </summary>
public enum BitmapInterpolationMode
{
    /// <summary>
    /// Uses the default behavior of the underling render backend.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.BitmapInterpolationMode_Default), ResourceType = typeof(GraphicsStrings))]
    Default,

    /// <summary>
    /// The best performance but worst image quality.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.BitmapInterpolationMode_LowQuality), ResourceType = typeof(GraphicsStrings))]
    LowQuality,

    /// <summary>
    /// Good performance and decent image quality.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.BitmapInterpolationMode_MediumQuality), ResourceType = typeof(GraphicsStrings))]
    MediumQuality,

    /// <summary>
    /// Highest quality but worst performance.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.BitmapInterpolationMode_HighQuality), ResourceType = typeof(GraphicsStrings))]
    HighQuality
}
