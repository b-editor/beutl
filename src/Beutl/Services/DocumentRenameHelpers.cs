using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Beutl.Collections;
using Beutl.Configuration;
using FluentAvalonia.UI.Controls;

namespace Beutl.Services;

internal enum DocumentRenameOutcome
{
    Renamed,
    Missing,
    Changed,
    Conflict,
}

// Shared validation, filesystem moves, dialog creation and recent-list updates for renaming projects and scenes.
internal static class DocumentRenameHelpers
{
    private static readonly HashSet<string> s_windowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    // The scan of a folder for other projects or scenes skips links, since a move or deletion takes them along without
    // following them. A subfolder it cannot list could hold one, though, so it throws there instead of skipping, and
    // the folder counts as shared.
    internal static readonly EnumerationOptions s_folderScan = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MatchCasing = MatchCasing.CaseInsensitive,
        IgnoreInaccessible = false,
    };

    // Whether name is a valid single file/folder name on this platform (and portable against path separators).
    internal static bool IsValidFileSystemName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        if (!string.Equals(name, name.Trim(), StringComparison.Ordinal))
            return false;

        if (name is "." or ".." || name.EndsWith('.'))
            return false;

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name.Contains('/')
            || name.Contains('\\'))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            int dot = name.IndexOf('.');
            string baseName = dot >= 0 ? name[..dot] : name;
            if (s_windowsReservedNames.Contains(baseName))
                return false;
        }

        return true;
    }

    internal static (string? Error, bool CanConfirm) ValidateName(
        string? name,
        string currentName,
        Func<string, string> destinationFor,
        string sourcePath)
    {
        if (string.IsNullOrEmpty(name))
            return (null, false);

        if (!IsValidFileSystemName(name))
            return (MessageStrings.InvalidString, false);

        if (string.Equals(name, currentName, StringComparison.Ordinal))
            return (null, false);

        string destination;
        try
        {
            destination = destinationFor(name);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (MessageStrings.InvalidString, false);
        }

        if (HasPathConflict(sourcePath, destination))
            return (MessageStrings.AlreadyExists, false);

        return (null, true);
    }

    // True when destination already exists as a different entry from source (case-only renames on case-insensitive
    // file systems resolve to the same canonical path and are not conflicts).
    internal static bool HasPathConflict(string source, string destination)
    {
        if (!Path.Exists(destination))
            return false;

        try
        {
            return !FilePathComparison.AreSameCanonicalPath(source, destination);
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or ArgumentException
                                   or NotSupportedException)
        {
            return true;
        }
    }

    // The renamed file, and what moves to make it: path's folder renamed to newName around it, or the file alone.
    internal static (string NewFile, string NewPath) ComputeDestination(
        string file,
        string path,
        bool isFolder,
        string newName,
        string extension)
    {
        string newFileName = $"{newName}.{extension}";
        if (isFolder)
        {
            string parent = Path.GetDirectoryName(path)
                ?? throw new IOException($"Cannot determine parent directory of '{path}'.");
            string newFolder = Path.Combine(parent, newName);
            return (Path.Combine(newFolder, newFileName), newFolder);
        }
        else
        {
            string dir = Path.GetDirectoryName(file)
                ?? throw new IOException($"Cannot determine directory of '{file}'.");
            string newFile = Path.Combine(dir, newFileName);
            return (newFile, newFile);
        }
    }

    // Whether the rename would replace another entry: at the new path, or inside a moved folder at the file's new name.
    internal static bool HasRenameConflict(string file, string path, bool isFolder, string newFile, string newPath)
    {
        if (HasPathConflict(path, newPath))
            return true;

        return isFolder
            && HasPathConflict(
                Path.Combine(path, Path.GetFileName(file)),
                Path.Combine(path, Path.GetFileName(newFile)));
    }

    // Moves a file or directory, using a temporary sibling name for case-only renames on case-insensitive file systems.
    internal static void MoveEntry(string source, string destination, bool isDirectory)
    {
        if (string.Equals(source, destination, StringComparison.Ordinal))
            return;

        bool isCaseOnly = Path.Exists(destination)
            && FilePathComparison.AreSameCanonicalPath(source, destination);
        if (!isCaseOnly)
        {
            MoveCore(source, destination, isDirectory, overwrite: false);
            return;
        }

        string parent = Path.GetDirectoryName(source)
            ?? throw new IOException($"Cannot determine parent directory of '{source}'.");
        string temp = Path.Combine(parent, $".beutl-rename-{Guid.NewGuid():N}");
        MoveCore(source, temp, isDirectory, overwrite: false);
        try
        {
            MoveCore(temp, destination, isDirectory, overwrite: false);
        }
        catch
        {
            try
            {
                MoveCore(temp, source, isDirectory, overwrite: false);
            }
            catch
            {
                // Preserve the original failure.
            }

            throw;
        }
    }

    // Moves an optional sidecar file when it exists, tolerating case-only renames and overwriting stale sidecars.
    internal static bool TryMoveSidecarFile(string source, string destination)
    {
        if (!File.Exists(source) || string.Equals(source, destination, StringComparison.Ordinal))
            return false;

        bool isCaseOnly = File.Exists(destination)
            && FilePathComparison.AreSameCanonicalPath(source, destination);
        if (isCaseOnly)
        {
            MoveEntry(source, destination, isDirectory: false);
            return true;
        }

        if (Path.GetDirectoryName(destination) is { Length: > 0 } dir)
            Directory.CreateDirectory(dir);
        File.Move(source, destination, overwrite: true);
        return true;
    }

    // Writes bytes to a sibling temporary file and replaces destination only after the write completes,
    // so a failed rollback write never truncates an existing valid file.
    internal static void WriteBytesAtomically(string destination, byte[] bytes)
    {
        string dir = Path.GetDirectoryName(destination)
            ?? throw new IOException($"Cannot determine directory of '{destination}'.");
        string temp = Path.Combine(dir, $".beutl-rollback-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, destination, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
                // Preserve the original failure.
            }

            throw;
        }
    }

    private static void MoveCore(string source, string destination, bool isDirectory, bool overwrite)
    {
        if (isDirectory)
            Directory.Move(source, destination);
        else
            File.Move(source, destination, overwrite);
    }

    internal static bool IsLink(string path)
        => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    // Tells the user why a rename did not happen.
    internal static void ReportFailure(INotificationService notifications, string title, DocumentRenameOutcome outcome)
    {
        switch (outcome)
        {
            case DocumentRenameOutcome.Missing:
                notifications.ShowInformation(title, MessageStrings.FileDoesNotExist);
                break;
            case DocumentRenameOutcome.Conflict:
                notifications.ShowError(title, MessageStrings.AlreadyExists);
                break;
            case DocumentRenameOutcome.Changed:
                notifications.ShowError(title, MessageStrings.OperationFailed);
                break;
        }
    }

    internal static FAContentDialog CreateRenameDialog(
        string title,
        string description,
        string currentName,
        string sourcePath,
        Func<string, string> destinationFor,
        Func<string, string> previewPathFor,
        out TextBox nameBox)
    {
        var box = new TextBox { Text = currentName };
        nameBox = box;

        var errorText = new TextBlock
        {
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Avalonia.Application.Current?.TryGetResource("SystemFillColorCriticalBrush", null, out object? brush) == true
                ? brush as IBrush
                : Brushes.IndianRed,
        };

        var previewText = new SelectableTextBlock
        {
            Text = previewPathFor(currentName),
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.7,
        };

        var dialog = new FAContentDialog
        {
            Title = title,
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = description,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    box,
                    errorText,
                    previewText,
                },
            },
            PrimaryButtonText = Strings.Rename,
            CloseButtonText = Strings.Cancel,
            DefaultButton = FAContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };

        void UpdateState()
        {
            string candidate = box.Text ?? string.Empty;
            (string? error, bool canConfirm) = ValidateName(candidate, currentName, destinationFor, sourcePath);
            dialog.IsPrimaryButtonEnabled = canConfirm;
            errorText.Text = error ?? string.Empty;
            errorText.IsVisible = !string.IsNullOrEmpty(error);
            if (IsValidFileSystemName(candidate))
            {
                try
                {
                    previewText.Text = previewPathFor(candidate);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    previewText.Text = previewPathFor(currentName);
                }
            }
            else
            {
                previewText.Text = previewPathFor(currentName);
            }
        }

        box.GetObservable(TextBox.TextProperty).Subscribe(_ => UpdateState());
        // Enter can invoke PrimaryButtonClick even while the button is disabled.
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (!dialog.IsPrimaryButtonEnabled)
                args.Cancel = true;
        };
        dialog.Opened += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        UpdateState();
        return dialog;
    }

    internal static void UpdateRecentPathsForProjectRename(
        ViewConfig viewConfig,
        string oldProjectFile,
        string newProjectFile,
        bool isFolder)
    {
        Func<string, string?> mapPath = CreatePathMap(oldProjectFile, newProjectFile, isFolder);
        RewriteRecentList(viewConfig.RecentProjects, mapPath);
        RewriteRecentList(viewConfig.ProjectListOrder, mapPath);
        RewriteRecentList(viewConfig.RecentFiles, mapPath);
        RewriteRecentList(viewConfig.WindowProjectFiles, mapPath);
        if (viewConfig.LastOpenedProjectFile.Value is { } last && mapPath(last) is { } mappedLast)
            viewConfig.LastOpenedProjectFile.Value = mappedLast;
    }

    internal static void UpdateRecentPathsForSceneRename(
        ViewConfig viewConfig,
        string oldSceneFile,
        string newSceneFile)
        => RewriteRecentList(viewConfig.RecentFiles, CreatePathMap(oldSceneFile, newSceneFile, isFolder: false));

    // Maps oldFile to newFile, and with isFolder, what is under oldFile's folder to the same place under newFile's.
    internal static Func<string, string?> CreatePathMap(string oldFile, string newFile, bool isFolder)
    {
        string oldFull = Path.GetFullPath(oldFile);
        string newFull = Path.GetFullPath(newFile);
        string oldFolder = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(oldFull) ?? string.Empty);
        string newFolder = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(newFull) ?? string.Empty);
        string oldPrefix = oldFolder.EndsWith(Path.DirectorySeparatorChar)
            ? oldFolder
            : oldFolder + Path.DirectorySeparatorChar;

        return path =>
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            string full;
            try
            {
                full = Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }

            if (string.Equals(full, oldFull, PathBoundary.Comparison))
                return newFull;

            if (isFolder && oldFolder.Length > 0 && full.StartsWith(oldPrefix, PathBoundary.Comparison))
                return Path.Combine(newFolder, full[oldPrefix.Length..]);

            return null;
        };
    }

    // Rewrites entries in place while preserving list order and deduplicating if the target path already appeared.
    private static void RewriteRecentList(ICoreList<string> list, Func<string, string?> map)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (map(list[i]) is not { } mapped)
                continue;

            if (string.Equals(list[i], mapped, StringComparison.Ordinal))
                continue;

            int existing = FindPathIndex(list, mapped, exceptIndex: i);
            if (existing >= 0 && existing < i)
            {
                list.RemoveAt(i);
                i--;
            }
            else
            {
                list[i] = mapped;
                if (existing > i)
                {
                    list.RemoveAt(existing);
                }
            }
        }
    }

    private static int FindPathIndex(ICoreList<string> list, string target, int exceptIndex)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (i == exceptIndex)
                continue;

            try
            {
                if (string.Equals(Path.GetFullPath(list[i]), target, PathBoundary.Comparison))
                    return i;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                if (string.Equals(list[i], target, StringComparison.Ordinal))
                    return i;
            }
        }

        return -1;
    }
}
