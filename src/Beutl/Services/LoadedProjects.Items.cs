using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// The files that the windows have open beside their project files: the scenes of their projects, and what an editor shows
// without a project. Two models of one file would be edited side by side, and the last save would win. So a window that is
// asked to open one asks here first, and opens nothing when another window has it.
//
// The question, the answer and the read of the file are one turn of the UI thread, so no window opens the file in between.
// A project that its window has been asked for, but has not read yet, has the files that its project file lists.
internal sealed partial class LoadedProjects
{
    // Raised when a window is asked for a file that another one has, and opens nothing. Whoever owns the windows shows the
    // file where it is. It gets the registry of that window, the project of the file there, which can be in the background or
    // on its way, and the file. The project is null for a file that the window shows without one.
    public event Action<ProjectSessionRegistry, string?, string>? ItemRequestedElsewhere;

    // False when no window other than asking has the file.
    internal bool TryRequestItemElsewhere(string file, ProjectSessionRegistry asking)
    {
        if (FindItemHolder(file, asking) is not { } holder)
            return false;

        _logger.LogInformation("Another window has the file. File: {File}", file);
        try
        {
            ItemRequestedElsewhere?.Invoke(holder.Window, holder.Project, file);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to show the window that has a file. File: {File}", file);
        }

        return true;
    }

    private (ProjectSessionRegistry Window, string? Project)? FindItemHolder(string file, ProjectSessionRegistry asking)
    {
        ProjectSessionRegistry[] others = [.. _registries.Where(registry => !ReferenceEquals(registry, asking))];
        if (others.Length == 0)
            return null;

        // Each folder on the way to the files is listed once.
        FilePathComparison.ResolutionContext paths = FilePathComparison.CreateResolutionContext();
        string wanted = paths.ResolveCanonicalPath(file);
        foreach (ProjectSessionRegistry window in others)
        {
            // Two projects of a window can have the same scene. The one that the window shows goes first.
            ProjectSession? active = window.ActiveSession.Value;
            if (
                window
                    .Sessions.OrderByDescending(session => ReferenceEquals(session, active))
                    .FirstOrDefault(session => session.Project.Items.Any(IsWantedItem)) is
                { } session
            )
            {
                return (window, session.FilePath);
            }

            if (
                window
                    .Services.SelectMany(static services => services.Editors.TabItems)
                    .Any(tab => IsWantedItem(tab.Context.Value?.Object))
            )
            {
                return (window, null);
            }
        }

        foreach (ProjectFileReservation reservation in GetFilesOfOthers(asking))
        {
            // A transition that has closed its project opens it again, mostly with the same files.
            if (
                reservation.ClosedProject is { } closed
                    ? closed.Items.Any(IsWantedItem)
                    : ReadItemFiles(reservation.File).Any(IsWanted)
            )
            {
                return (reservation.Registry, reservation.File);
            }
        }

        return null;

        bool IsWantedItem(CoreObject? item) => item?.Uri is { IsFile: true } uri && IsWanted(uri.LocalPath);

        bool IsWanted(string path)
        {
            try
            {
                return string.Equals(paths.ResolveCanonicalPath(path), wanted, StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // A path that cannot be looked up is not the one that was.
                return false;
            }
        }
    }

    // The files that the project file lists, none when it cannot be read: opening the project fails as well then.
    private IEnumerable<string> ReadItemFiles(string projectFile)
    {
        JsonArray items;
        try
        {
            using FileStream stream = new(
                projectFile,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            if ((JsonNode.Parse(stream) as JsonObject)?["items"] is not JsonArray array)
                return [];

            items = array;
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            _logger.LogInformation(ex, "Could not read what is in a project on its way. File: {File}", projectFile);
            return [];
        }

        Uri projectUri = UriHelper.CreateFromPath(projectFile);
        return items
            .OfType<JsonValue>()
            .Select(item => item.TryGetValue(out string? reference) ? reference : null)
            .Select(reference => TryResolve(reference, projectUri))
            .OfType<string>();

        static string? TryResolve(string? reference, Uri projectUri)
        {
            try
            {
                return UriHelper.ResolvePersistedReference(reference, projectUri) is { IsFile: true } uri
                    ? uri.LocalPath
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    // Whether another window is replacing files around this one, as restoring a version does. A project waits for that to
    // end. A file is refused instead, as it is while its own window does the same.
    internal bool IsReplacedByOthers(string file, ProjectSessionRegistry asking)
    {
        // Nobody else, and no folder to look up, with a single window.
        if (_registries.Count < 2)
            return false;

        string directory = ProjectFileReservation.ResolveDirectory(file);
        lock (WorkspaceSync)
        {
            return FindMutationOfOthers(directory, asking) is not null;
        }
    }
}
