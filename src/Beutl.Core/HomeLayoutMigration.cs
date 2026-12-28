using System.Collections.Frozen;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Beutl;

// What a start did to a home from an earlier version. It runs before there is a log, so the caller logs it later.
internal sealed record HomeLayoutMigrationResult(
    IReadOnlyList<string> Placed, bool IsPostponed, IReadOnlyList<(string Entry, Exception Error)> Failures)
{
    public void Log(ILogger logger)
    {
        if (Placed.Count > 0)
            logger.LogInformation("Moved into the folders of the Beutl home: {Entries}", string.Join(", ", Placed));
        if (IsPostponed)
            logger.LogInformation("The files in the Beutl home stay where they are, as another Beutl is running. The next start moves them.");
        foreach ((string entry, Exception error) in Failures)
            logger.LogWarning(error, "Could not move or delete {Entry} in the Beutl home.", entry);
    }
}

// Moves what earlier versions kept directly in the Beutl home into the folders of HomeLayout.
internal static class HomeLayoutMigration
{
    // Earlier versions that still run on the home find these where they were. From then on each has its own, so a change made
    // in one is not seen in the other.
    private static readonly FrozenSet<string> s_copied = FrozenSet.Create(
        StringComparer.Ordinal,
        HomeLayout.Settings, HomeLayout.Preferences, HomeLayout.Keymap, HomeLayout.OutputPresets, HomeLayout.DockLayoutPresets);

    // Moving the files takes a moment, and the system gives up the lock of a process that ended. So the wait is long: a start
    // that went on while another one moves the files would use the old places.
    private static readonly TimeSpan s_lockTimeout = TimeSpan.FromSeconds(30);

    // Runs when the application starts, before anything asks HomeLayout for a path. Only tests give more than the home.
    public static HomeLayoutMigrationResult Run(string home, Func<bool>? isInUse = null, Action? beforeMoves = null)
    {
        var moved = new List<string>();
        var failures = new List<(string, Exception)>();
        bool isPostponed = false;
        Exception? unrecorded = null;
        try
        {
            if (HomeLayout.ReadMarker(home) is { } marker && HomeLayout.Entries.All(marker.Contains))
                return new HomeLayoutMigrationResult(moved, isPostponed, failures);

            // Waits for another start that is moving the files, so that this one does not look for them in between.
            using FileStream? gate = Lock(home);
            IReadOnlySet<string>? known = HomeLayout.ReadMarker(home);
            HashSet<string> placed = [.. known ?? FrozenSet<string>.Empty];
            // What an interrupted start had moved and not recorded any more. This process has to use it there even when it
            // moves nothing itself: it would begin new files in the old places.
            string[] found = [.. HomeLayout.Entries.Where(entry => !placed.Contains(entry)
                && !Path.Exists(Path.Combine(home, entry)) && Path.Exists(HomeLayout.GetPlacedPath(home, entry)))];
            placed.UnionWith(found);
            if (gate is not null && found.Length > 0)
                Record(placed);

            string[] left = [.. HomeLayout.Entries.Where(entry => !placed.Contains(entry))];
            // A Beutl that runs has worked out its paths already, and would begin new files in the old places.
            isPostponed = gate is null
                || (left.Any(entry => Path.Exists(Path.Combine(home, entry)))
                    && (IsWindowOpen(home) || (isInUse ?? IsAnotherBeutlRunning)()));
            if (isPostponed)
                return new HomeLayoutMigrationResult(moved, isPostponed, failures);

            // Before anything moves: where the record cannot be written, everything has to stay.
            HomeLayout.WriteMarker(home, placed);
            beforeMoves?.Invoke();
            foreach (string entry in left)
            {
                try
                {
                    bool isMoved = Place(home, entry);
                    placed.Add(entry);
                    if (isMoved)
                    {
                        moved.Add(entry);
                        Record(placed);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failures.Add((entry, ex));
                }
            }

            Record(placed);
            if (unrecorded is not null)
                failures.Add(("home-layout.json", unrecorded));
            if (known is null)
                DeleteAiLeftovers(home, failures);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures.Add(("home-layout.json", ex));
        }

        return new HomeLayoutMigrationResult(moved, isPostponed, failures);

        // When this fails, the process still uses the new places, and the next start finds the files there.
        void Record(IReadOnlyCollection<string> placed)
        {
            try
            {
                HomeLayout.WriteMarker(home, placed);
                unrecorded = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unrecorded = ex;
            }
        }
    }

    private static bool Place(string home, string entry)
    {
        string former = Path.Combine(home, entry);
        string placed = HomeLayout.GetPlacedPath(home, entry);
        // It is there already when an earlier start was interrupted.
        if (!Path.Exists(former) || Path.Exists(placed))
            return false;

        Directory.CreateDirectory(Path.GetDirectoryName(placed)!);
        if (s_copied.Contains(entry))
        {
            // Renamed at the end, as half a file would be taken for the whole one after an interruption.
            string temporary = $"{placed}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.Copy(former, temporary);
                File.Move(temporary, placed);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        else if (Directory.Exists(former))
        {
            Directory.Move(former, placed);
        }
        else
        {
            File.Move(former, placed);
        }

        return true;
    }

    // What the AI features that were removed on 2026-12-23 left. Prompts and drafts of captions are the user's own words, so
    // their folders go only when nothing but locks is in them.
    private static void DeleteAiLeftovers(string home, List<(string, Exception)> failures)
    {
        foreach (string name in (string[])["ai", "ai-prompts.migrated", "ai-prompts.migrated.lock", "ai-prompts", "ai-caption-drafts"])
        {
            string path = Path.Combine(home, name);
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                else if (Directory.Exists(path)
                    && (name == "ai" || Directory.EnumerateFileSystemEntries(path).All(file => Path.GetExtension(file) == ".lock")))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add((name, ex));
            }
        }
    }

    private static FileStream? Lock(string home)
    {
        string directory = Path.GetDirectoryName(HomeLayout.GetMarkerPath(home))!;
        Directory.CreateDirectory(directory);
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(
                    Path.Combine(directory, "home-layout.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (waited.Elapsed < s_lockTimeout)
            {
                Thread.Sleep(50);
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    // Whether a window of 2.0.0-preview.23 or later is open on this home, whatever its process is called: `dotnet Beutl.dll`,
    // as a debugger starts it, does not have the name of Beutl.
    private static bool IsWindowOpen(string home)
        => IsHeld(Path.Combine(home, HomeLayout.AgentAttachmentsLock))
            || IsHeld(Path.Combine(
                Path.GetDirectoryName(HomeLayout.GetPlacedPath(home, HomeLayout.AgentThreads))!, HomeLayout.AgentAttachmentsLock));

    private static bool IsHeld(string path)
    {
        try
        {
            using FileStream _ = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    // Also the MCP server, the workers and the package tools, whose names begin the same. One that uses another home counts
    // too, as that cannot be seen from here; the files are then moved at a later start.
    private static bool IsAnotherBeutlRunning()
    {
        using Process current = Process.GetCurrentProcess();
        bool isRunning = false;
        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    isRunning |= process.Id != current.Id
                        && process.ProcessName.StartsWith("Beutl", StringComparison.OrdinalIgnoreCase)
                        // Another user of the computer has another home.
                        && (!OperatingSystem.IsWindows() || process.SessionId == current.SessionId);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // It has ended, or the system does not tell about it.
                }
            }
        }

        return isRunning;
    }
}
