namespace Beutl.Engine;

/// <summary>
/// What a setting of an object is about. The settings of one element are pasted on others by it, and offered in this order.
/// </summary>
public enum SettingKind
{
    /// <summary>
    /// What the object shows or plays, such as its file, how that file is read, its text or where its media begin. It is never
    /// pasted.
    /// </summary>
    Content,

    /// <summary>
    /// A setting that only objects of its type have, and what a setting is about when nothing says otherwise.
    /// </summary>
    Own,

    /// <summary>
    /// The look of a text.
    /// </summary>
    Text,

    /// <summary>
    /// How loud a sound is, and where it comes from.
    /// </summary>
    Volume,

    /// <summary>
    /// Where an object is, how large it is and how it is turned.
    /// </summary>
    Placement,

    /// <summary>
    /// The opacity, the blend mode, the fill and the stroke.
    /// </summary>
    Appearance,

    /// <summary>
    /// The effects.
    /// </summary>
    Effects,

    /// <summary>
    /// How fast media play, and whether they repeat.
    /// </summary>
    Speed,
}

/// <summary>
/// Says what a setting is about where its group in the property panel does not. On a class it is said of all of the
/// settings that would be <see cref="SettingKind.Own"/>.
/// </summary>
/// <remarks>
/// On a property of an effect, <see cref="SettingKind.Content"/> says that the value belongs to the media the effect is
/// used on, as the subjects that were picked in a video do. A pasted effect does not bring it.
/// </remarks>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
public sealed class SettingKindAttribute(SettingKind kind) : Attribute
{
    public SettingKind Kind { get; } = kind;
}
