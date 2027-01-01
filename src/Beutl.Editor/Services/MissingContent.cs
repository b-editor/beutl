using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Beutl.Engine;
using Beutl.Language;
using Beutl.ProjectSystem;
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
internal readonly partial record struct MissingContent(MissingContentCause Cause, string? PackageId = null)
{
    // The assemblies that come with Beutl.
    private static readonly Lazy<HashSet<string>> s_shipped = new(() =>
        [.. Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll").Select(file => Path.GetFileNameWithoutExtension(file))]);

    public static MissingContent Of(IFallback fallback)
        => fallback is FallbackEngineObject old && ElementMigration.IsUnmigratedContent(old) ? new(MissingContentCause.Beutl1)
            : fallback.Reason == FallbackReason.DeserializationFailed ? new(MissingContentCause.Broken)
            : OfType(fallback.TryGetTypeName(out string? typeName) ? typeName : null);

    // Of a type that was not found, by its name as it is saved. An extension is called as its assembly.
    public static MissingContent OfType(string? typeName)
    {
        if (typeName?.StartsWith('[') is not true) return new(MissingContentCause.Extension);

        // A type of Beutl can be made of one that an extension brings, as in "[Beutl.Engine]Foo<[Some.Extension]Bar>".
        MissingContent[] parts = [.. AssemblyPattern().Matches(typeName).Select(part => OfAssembly(part.Groups[1].Value.Trim()))];
        return parts.Length == 0 ? new(MissingContentCause.Extension)
            : parts.FirstOrDefault(part => part.Cause != MissingContentCause.NewerBeutl, parts[0]);
    }

    [GeneratedRegex(@"\[([^\[\],]+)[^\[\]]*\]")]
    private static partial Regex AssemblyPattern();

    public static MissingContent OfAssembly(string? assembly)
        // The name is what a project file says, so it is no more than a name, and never a path.
        => assembly is null || !IsName(assembly) ? new(MissingContentCause.Extension)
            : IsPartOfBeutl(assembly) ? new(MissingContentCause.NewerBeutl)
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
           || s_shipped.Value.Contains(assembly);

    private static bool IsName(string assembly)
        => assembly.Length <= 100 && assembly.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '.' or '_' or '-');
}
