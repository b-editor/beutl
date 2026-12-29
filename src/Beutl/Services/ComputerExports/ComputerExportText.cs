using Beutl.RemoteControl;

namespace Beutl.Services.ComputerExports;

// What the user is told when another computer cannot make an export.
internal static class ComputerExportText
{
    public static string Describe(RemoteComputerException error, string computer) => string.Format(error.Error switch
    {
        RemoteComputerError.NotLinked => ExportStrings.Computer_Unlinked,
        RemoteComputerError.Unsupported => ExportStrings.Computer_TooOld,
        RemoteComputerError.NoDirectConnection => ExportStrings.Computer_NotReached,
        RemoteComputerError.StorageFull => ExportStrings.Computer_NoSpace,
        RemoteComputerError.ContentsChanged => ExportStrings.Computer_FilesChanged,
        _ => ExportStrings.Computer_Offline,
    }, computer);

    // findExtension tells which extension brings a type, or null for one of Beutl.
    public static string Describe(RemoteComputerExportProblem problem, string computer, Func<string, PackagedExtension?> findExtension)
    {
        IReadOnlyList<string> names = problem.Names ?? [];
        PackagedExtension[] extensions = FindExtensions(problem, findExtension);
        return problem.Kind switch
        {
            RemoteComputerExportProblemKind.Types when extensions.Length > 0
                => string.Format(ExportStrings.Computer_NoExtension, computer, JoinNames(extensions)),
            RemoteComputerExportProblemKind.Types or RemoteComputerExportProblemKind.Outdated => string.Format(ExportStrings.Computer_CannotOpen, computer),
            RemoteComputerExportProblemKind.Component => string.Format(ExportStrings.Computer_NoFFmpeg, computer),
            RemoteComputerExportProblemKind.Format => string.Format(ExportStrings.Computer_NoFormat, computer),
            RemoteComputerExportProblemKind.Media when names.Count > 0 => string.Format(ExportStrings.Computer_NoMedia, computer, names[0]),
            RemoteComputerExportProblemKind.Storage => string.Format(ExportStrings.Computer_NoSpace, computer),
            _ => string.Format(ExportStrings.Computer_Failed, computer),
        };
    }

    // Those that the other computer lacks. None when some of the types are Beutl's own, which only another version of it has.
    public static PackagedExtension[] FindExtensions(RemoteComputerExportProblem problem, Func<string, PackagedExtension?> findExtension)
    {
        if (problem.Kind != RemoteComputerExportProblemKind.Types) return [];

        PackagedExtension?[] extensions = [.. (problem.Names ?? []).Select(findExtension).Distinct()];
        return extensions.Contains(null) ? [] : [.. extensions.OfType<PackagedExtension>()];
    }

    public static string JoinNames(IEnumerable<PackagedExtension> extensions)
        => string.Join(ExportStrings.Computer_Names, extensions.Select(extension => extension.Name));
}
