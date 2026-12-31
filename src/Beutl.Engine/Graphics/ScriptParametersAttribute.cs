namespace Beutl.Graphics;

internal enum ScriptLanguage
{
    CSharp,
    Sksl,
    Glsl,
}

/// <summary>Says which language reads a list of <see cref="ScriptParameter"/>, which decides what a parameter can hold there.</summary>
[AttributeUsage(AttributeTargets.Property)]
internal sealed class ScriptParametersAttribute(ScriptLanguage language) : Attribute
{
    public ScriptLanguage Language { get; } = language;
}
