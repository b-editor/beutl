using System.Runtime.Loader;
using Beutl.Language;
using Beutl.Serialization;

namespace Beutl.Editor.Services;

internal enum MissingContentCause
{
    Extension,
    NewerBeutl,
    Broken,
    Beutl1,
}

// Why something in a project cannot be shown, by what the user can do about it. PackageId is that of the extension which has it, as
// far as it is known.
internal readonly record struct MissingContent(MissingContentCause Cause, string? PackageId = null)
{
    public static MissingContent Of(IFallback fallback)
        => fallback.Reason == FallbackReason.DeserializationFailed ? new(MissingContentCause.Broken)
            : OfType(fallback.TryGetTypeName(out string? typeName) ? typeName : null);

    // Of a type that was not found, by its name as it is saved.
    public static MissingContent OfType(string? typeName)
    {
        // An extension is called as its assembly.
        return typeName?.IndexOf('[') is 0 && typeName.IndexOf(']') is > 1 and var end
            ? OfAssembly(typeName[1..end].Split(',')[0].Trim())
            : new(MissingContentCause.Extension);
    }

    public static MissingContent OfAssembly(string? assembly)
        => assembly is not null && IsPartOfBeutl(assembly)
            ? new(MissingContentCause.NewerBeutl)
            : new(MissingContentCause.Extension, assembly);

    // What can be said without asking the store.
    public string Describe()
        => this switch
        {
            { Cause: MissingContentCause.Extension, PackageId: { } id } => string.Format(UndisplayableDataStrings.NeedsExtension, id),
            { Cause: MissingContentCause.Extension } => UndisplayableDataStrings.NeedsUnknownExtension,
            { Cause: MissingContentCause.NewerBeutl } => UndisplayableDataStrings.NeedsNewerBeutl,
            { Cause: MissingContentCause.Broken } => UndisplayableDataStrings.Broken,
            _ => UndisplayableDataStrings.LegacyContent,
        };

    // Extensions are loaded in contexts of their own.
    private static bool IsPartOfBeutl(string assembly)
        => AssemblyLoadContext.Default.Assemblies.Any(loaded => loaded.GetName().Name == assembly)
           || File.Exists(Path.Combine(AppContext.BaseDirectory, assembly + ".dll"));
}
