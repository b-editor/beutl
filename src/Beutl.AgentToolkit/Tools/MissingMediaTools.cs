using System.ComponentModel;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record MissingMediaItem(string Kind, string Name, string? OriginalPath, IReadOnlyList<string> ElementIds);

public sealed record MissingFolderItem(
    string Name,
    string ExpectedLocation,
    IReadOnlyList<string> MissingPaths,
    string? Remote
);

public sealed record ScanMissingMediaResponse(
    IReadOnlyList<MissingMediaItem> Missing,
    IReadOnlyList<MissingFolderItem> Folders
);

public sealed record MediaRelinkPair(string MissingPath, string NewPath);

public sealed record MediaFolderPair(string Name, string FolderPath);

public sealed record RelinkedMedia(MissingMediaItem Media, string NewPath);

public sealed record MediaRelinkIssue(string? OriginalPath, string NewPath, string Message);

public sealed record RelinkMissingMediaResponse(
    IReadOnlyList<RelinkedMedia> Relinked,
    IReadOnlyList<MissingMediaItem> RemainingMissing,
    IReadOnlyList<MediaRelinkIssue> Issues
);

[McpServerToolType]
public sealed class MissingMediaTools(
    AgentSessionManager sessions,
    DecoderRegistry decoders,
    GlobalConfiguration configuration
) : ToolBase
{
    [McpServerTool(Name = "scan_missing_media", ReadOnly = true)]
    [Description(
        "Scans the target scene for missing or unreadable media and fonts. Returns the resource kind, original file path when available, and element IDs, and the shared media folders absent on this computer with their expected locations, missing paths and remotes. A folder with a remote can be cloned to its expected location with git."
    )]
    public ValueTask<ToolResult<ScanMissingMediaResponse>> ScanMissingMedia(
        CancellationToken cancellationToken = default
    ) =>
        ExecuteAsync(async () =>
        {
            var (scene, detector, missing) = await ScanAsync(sessions.RequireSession(), cancellationToken)
                .ConfigureAwait(false);
            return new ScanMissingMediaResponse(
                missing.Select(Describe).ToArray(),
                DescribeFolders(detector.FindMissingFolders(scene, missing))
            );
        });

    [McpServerTool(Name = "relink_missing_media")]
    [Description(
        "Repairs and saves the target scene's missing media using replacement files, a folder search, or the locations of shared media folders. Reports the applied repairs and everything still missing. Repairs are outside edit history, as in the Missing Media tab."
    )]
    public ValueTask<ToolResult<RelinkMissingMediaResponse>> RelinkMissingMedia(
        [Description("Pairs of absolute missingPath and newPath. Use missing paths returned by scan_missing_media.")]
            MediaRelinkPair[]? replacements = null,
        [Description(
            "Absolute folder to search recursively for matching media and fonts. Supply this, replacements, or folders."
        )]
            string? searchFolder = null,
        [Description(
            "Pairs of shared media folder name and absolute folder path. Supply this, replacements, or searchFolder."
        )]
            MediaFolderPair[]? folders = null,
        CancellationToken cancellationToken = default
    ) =>
        ExecuteAsync(async () =>
        {
            int supplied =
                (replacements is { Length: > 0 } ? 1 : 0)
                + (searchFolder is not null ? 1 : 0)
                + (folders is { Length: > 0 } ? 1 : 0);
            if (supplied != 1)
                throw ReconcileException.Rejected(
                    "Supply exactly one of replacement pairs, a search folder, or shared media folder locations.",
                    nameof(replacements)
                );

            IEditingSession session = sessions.RequireSession();
            var (scene, detector, missing) = await ScanAsync(session, cancellationToken).ConfigureAwait(false);
            var issues = new List<MediaRelinkIssue>();
            var candidates = new List<MediaRepairSelection>();
            var relinked = new List<RelinkedMedia>();
            if (folders is { Length: > 0 })
            {
                (relinked, missing) = await RelinkFoldersAsync(
                        session,
                        scene,
                        detector,
                        folders,
                        missing,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            else if (searchFolder is not null)
            {
                string folder = ReadAbsolutePath(searchFolder, nameof(searchFolder));
                if (!Directory.Exists(folder))
                    throw ReconcileException.Rejected("The search folder does not exist.", folder);
                if (missing.Count > 0)
                {
                    var matches = await detector
                        .FindMatchesAsync(missing, folder, cancellationToken)
                        .ConfigureAwait(false);
                    candidates.AddRange(
                        matches.Select(match => new MediaRepairSelection(match.Key, match.Value[0], match.Value))
                    );
                }
            }
            else
            {
                var paths = new Dictionary<string, string>(StringComparer.FromComparison(PathBoundary.Comparison));
                var missingByPath = missing
                    .Where(media => media.ExpectedUri is not null)
                    .ToLookup(media => media.ExpectedUri!.LocalPath, paths.Comparer);
                foreach (MediaRelinkPair pair in replacements!)
                {
                    string original = ReadAbsolutePath(pair?.MissingPath, nameof(MediaRelinkPair.MissingPath));
                    string replacement = ReadAbsolutePath(pair?.NewPath, nameof(MediaRelinkPair.NewPath));
                    if (!paths.TryAdd(original, replacement) && !paths.Comparer.Equals(paths[original], replacement))
                        throw ReconcileException.Rejected("A missing path has more than one replacement.", original);
                }

                foreach (var (original, replacement) in paths)
                {
                    var matches = missingByPath[original];
                    if (!matches.Any())
                        issues.Add(
                            new MediaRelinkIssue(original, replacement, "The path is not missing in this scene.")
                        );
                    candidates.AddRange(matches.Select(media => new MediaRepairSelection(media, replacement)));
                }
            }

            var selected = new List<MediaRepairSelection>();
            foreach (MediaRepairSelection candidate in candidates)
            {
                try
                {
                    await detector
                        .ValidateAsync(candidate.Media, candidate.NewPath, cancellationToken)
                        .ConfigureAwait(false);
                    selected.Add(candidate);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    issues.Add(
                        new MediaRelinkIssue(
                            candidate.Media.ExpectedUri?.LocalPath,
                            candidate.NewPath,
                            $"The replacement could not be opened as {candidate.Media.Kind.ToString().ToLowerInvariant()} media."
                        )
                    );
                }
            }

            MediaRepairSelection[] applied = [];
            if (selected.Count > 0)
            {
                (applied, missing) = session switch
                {
                    LiveEditingSession { MediaRepair: { } live } => await live.ApplyMediaRepairsAsync(
                            scene,
                            selected,
                            LiveEditingSession.EditSessionWait,
                            cancellationToken
                        )
                        .ConfigureAwait(false),
                    FileEditingSession file => await ApplyFileRepairsAsync(
                            file,
                            scene,
                            detector,
                            selected,
                            cancellationToken
                        )
                        .ConfigureAwait(false),
                    _ => throw new SessionUnavailableException(),
                };
            }

            return new RelinkMissingMediaResponse(
                [.. relinked, .. applied.Select(item => new RelinkedMedia(Describe(item.Media), item.NewPath))],
                missing.Select(Describe).ToArray(),
                issues
            );
        });

    private async Task<(Scene Scene, MissingMediaService Detector, IReadOnlyList<MissingMedia> Missing)> ScanAsync(
        IEditingSession session,
        CancellationToken token
    )
    {
        var (scene, detector, scan) = session.ReadOnSession(() =>
        {
            Scene scene = RequireSceneRoot(session);
            ILiveMediaRepairBinding? live = (session as LiveEditingSession)?.MediaRepair;
            MissingMediaService detector = live?.MissingMediaDetector
                ?? new MissingMediaService(session.Fonts, decoders);
            var references = live?.MediaReferencesForRepair
                ?? new MediaReferenceIndex(scene).GetReferences(includeSharedReferences: true);
            return (scene, detector, detector.FindMissingAsync(scene, references, token, revalidateExisting: true));
        });
        return (scene, detector, await scan.ConfigureAwait(false));
    }

    private async Task<(List<RelinkedMedia> Relinked, IReadOnlyList<MissingMedia> Missing)> RelinkFoldersAsync(
        IEditingSession session,
        Scene scene,
        MissingMediaService detector,
        MediaFolderPair[] folders,
        IReadOnlyList<MissingMedia> beforeMissing,
        CancellationToken token
    )
    {
        var entries = new List<(string Name, string Path)>();
        foreach (MediaFolderPair? pair in folders)
        {
            string? name = pair?.Name;
            if (!SharedMediaFolders.IsValidName(name))
                throw ReconcileException.Rejected(
                    "Supply a valid shared media folder name.",
                    nameof(MediaFolderPair.Name)
                );
            string path = ReadAbsolutePath(pair?.FolderPath, nameof(MediaFolderPair.FolderPath));
            entries.Add((name!, path));
        }

        // On the session's thread, which owns the project: the UI thread for a project open in the editor. There the
        // setting's change has every loaded project moved at once, this one included, and Relocate finds nothing left.
        (SharedMediaFolders previous, SharedMediaFolders current) = session.EditOnSession(
            () =>
            {
                Project project =
                    session.Root as Project
                    ?? (session.Root as IHierarchical)?.FindHierarchicalParent<Project>()
                    ?? throw new SessionUnavailableException();
                SharedMediaFolders before = project.SharedMediaFolders;
                foreach ((string name, string path) in entries)
                    configuration.EditorConfig.SharedMediaFolders[name] = path;

                SharedMediaFolders after = configuration.EditorConfig.CreateSharedMediaFolders();
                if (!SameLocations(project.SharedMediaFolders, after))
                    SharedMediaFolderRelocation.Relocate(project, project.SharedMediaFolders, after, session.History);
                project.SharedMediaFolders = after;
                return (before, after);
            },
            token
        );

        var (_, _, remaining) = await ScanAsync(session, token).ConfigureAwait(false);
        var remainingKeys = remaining.Select(media => (media.Kind, media.ExpectedUri?.AbsoluteUri)).ToHashSet();
        var relinked = new List<RelinkedMedia>();
        foreach (MissingMedia media in beforeMissing)
        {
            if (media.ExpectedUri is not { IsFile: true } expectedUri)
                continue;
            string oldPath = expectedUri.LocalPath;
            if (!previous.TryGetFolder(oldPath, out string? name, out string? oldLocation))
                continue;
            string newLocation = current.GetLocation(name);
            if (
                string.Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldLocation)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(newLocation)),
                    PathBoundary.Comparison
                )
            )
            {
                continue;
            }

            string newPath = Path.Combine(newLocation, Path.GetRelativePath(oldLocation, oldPath));
            if (remainingKeys.Contains((media.Kind, UriHelper.CreateFromPath(newPath).AbsoluteUri)))
                continue;
            relinked.Add(new RelinkedMedia(Describe(media), newPath));
        }

        return (relinked, remaining);
    }

    private static bool SameLocations(SharedMediaFolders left, SharedMediaFolders right)
    {
        if (left.Locations.Count != right.Locations.Count)
            return false;
        foreach ((string name, string location) in left.Locations)
        {
            if (
                !right.Locations.TryGetValue(name, out string? other)
                || !string.Equals(location, other, PathBoundary.Comparison)
            )
            {
                return false;
            }
        }

        return true;
    }

    private static MissingFolderItem[] DescribeFolders(IReadOnlyList<MissingMediaFolder> folders) =>
        [
            .. folders.Select(folder => new MissingFolderItem(
                folder.Name,
                folder.ExpectedLocation,
                [
                    .. folder
                        .Missing.Select(media => media.ExpectedUri!.LocalPath)
                        .Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal),
                ],
                folder.Remote
            )),
        ];

    private static async Task<(MediaRepairSelection[], IReadOnlyList<MissingMedia>)> ApplyFileRepairsAsync(
        FileEditingSession session,
        Scene scene,
        MissingMediaService detector,
        IReadOnlyList<MediaRepairSelection> selections,
        CancellationToken token
    )
    {
        // File sessions use a synchronous dispatch lock. Run the repair there on a worker, including
        // the copy and save, so concurrent scene changes cannot get between them.
        var (applied, scan) = await Task.Run(
                () =>
                    session.EditOnSession(
                        () =>
                        {
                            if (!ReferenceEquals(scene, session.Scene))
                                throw SceneChanged();
                            var validated = selections
                                .Select(selection =>
                                    MissingMediaRepair
                                        .ValidateAsync(detector, selection, token)
                                        .GetAwaiter()
                                        .GetResult()
                                )
                                .ToArray();
                            using var repair = MissingMediaRepair.Create(
                                scene,
                                session.History,
                                session.Fonts,
                                () => session.Fonts.LoadProjectFonts(session.Project),
                                new MediaReferenceIndex(scene).GetReferences(includeSharedReferences: true),
                                validated
                            ) ?? throw SceneChanged();
                            if (repair.Applied.Length > 0)
                            {
                                repair.ApplyAsync(token).GetAwaiter().GetResult();
                                token.ThrowIfCancellationRequested();
                                using var write = StorageWriteTransaction.Begin();
                                // Relinking edits sources in place without an operation. Write every owning element,
                                // including those sharing a source. Installing fonts changes no element file.
                                session.SaveWithAdditionalElements(
                                    repair
                                        .Applied.Where(item => item.Media.ExpectedUri is not null)
                                        .SelectMany(item => item.Media.References)
                                        .Select(reference => reference.Element)
                                        .OfType<Element>()
                                );
                                write.Commit();
                                repair.Commit();
                            }

                            var references = new MediaReferenceIndex(scene).GetReferences(
                                includeSharedReferences: true
                            );
                            return (
                                repair.Applied,
                                detector.FindMissingAsync(scene, references, token, revalidateExisting: true)
                            );
                        },
                        token
                    ),
                token
            )
            .ConfigureAwait(false);
        return (applied, await scan.ConfigureAwait(false));
    }

    private static MissingMediaItem Describe(MissingMedia media) =>
        new(
            media.Kind.ToString().ToLowerInvariant(),
            media.Name,
            media.ExpectedUri?.LocalPath,
            media
                .References.Select(reference => reference.Element)
                .OfType<Element>()
                .Select(element => element.Id.Value.ToString())
                .Distinct()
                .ToArray()
        );

    internal static string ReadAbsolutePath(string? path, string target)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw ReconcileException.Rejected("Supply an absolute filesystem path.", target);
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw ReconcileException.Rejected("Supply a valid filesystem path.", target);
        }
    }

    internal static ReconcileException SceneChanged() =>
        new(
            new ToolError(
                ErrorCode.StaleHandle,
                "The scene changed during media repair.",
                null,
                "Run scan_missing_media again and retry."
            )
        );
}
