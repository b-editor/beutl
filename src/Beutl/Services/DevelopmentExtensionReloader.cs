using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Avalonia.Threading;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Serialization;
using Beutl.ViewModels;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// Reloads a development build of an extension into the running editor without closing the project, so an agent can
// build an extension in the Agent tab and try it at once (b-editor/beutl#5386). In order: the build's tool tabs are
// released and the package is unloaded; its objects in the scenes become fallbacks, and the undo histories that held
// them are cleared; once the old load context is collected, the new build loads from a fresh copy; the objects and the
// tabs come back. A build that fails to load leaves the fallbacks in place, so a later reload puts them back.
internal sealed class DevelopmentExtensionReloader(
    PackageManager packages,
    InstalledPackageRepository installed,
    EditorService editors,
    INotificationService? notifications,
    string? developmentRoot = null
)
{
    private static readonly ILogger s_logger = Log.CreateLogger<DevelopmentExtensionReloader>();
    private static readonly SemaphoreSlim s_gate = new(1, 1);
    private readonly string _root = developmentRoot ?? DevelopmentExtensions.Root;

    // Where the copies of the development builds are.
    internal string Root => _root;

    // Raised on the UI thread after a reload or a removal, whatever its result, so that the extension settings list the
    // builds that load at the next start.
    internal static event Action? BuildsChanged;

    public async Task<DevelopmentReloadReport> ReloadAsync(
        string buildOutput,
        string? name = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(buildOutput);
        if (!Directory.Exists(buildOutput))
            throw new DevelopmentReloadException(
                "build_not_found",
                $"The build output folder '{buildOutput}' does not exist."
            );
        name ??= InferName(buildOutput);
        // The name becomes a folder under the development root, which copies and cleanups work in.
        if (!IsPlainName(name))
            throw new DevelopmentReloadException("build_not_found", $"'{name}' is not an assembly name.");
        if (!File.Exists(Path.Combine(buildOutput, $"{name}.dll")))
            throw new DevelopmentReloadException("build_not_found", $"'{name}.dll' is not in '{buildOutput}'.");

        await s_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RequireNoConflict(name);
            string copy = await Task.Run(
                    () => DevelopmentExtensions.CopyBuild(_root, buildOutput, name),
                    cancellationToken
                )
                .ConfigureAwait(false);
            return await Dispatcher.UIThread.InvokeAsync(() => ReloadOnUiThreadAsync(name, copy));
        }
        finally
        {
            s_gate.Release();
        }
    }

    // Removes a development build, as the extension settings do (b-editor/beutl#5431). A loaded build unloads as it
    // does for a reload, but no new build follows: its objects stay as fallbacks and its tool tabs close. Then its
    // copies are deleted, so it no longer loads at startup.
    public async Task<DevelopmentRemoveReport> RemoveAsync(string name, CancellationToken cancellationToken = default)
    {
        if (!IsPlainName(name))
            throw new DevelopmentReloadException("build_not_found", $"'{name}' is not an assembly name.");

        await s_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Dispatcher.UIThread.InvokeAsync(() => RemoveOnUiThreadAsync(name));
        }
        finally
        {
            s_gate.Release();
        }
    }

    private async Task<DevelopmentRemoveReport> RemoveOnUiThreadAsync(string name)
    {
        LocalPackage? old = packages
            .FindLoadedPackage(name)
            .SingleOrDefault(package => DevelopmentExtensions.IsDevelopmentBuild(_root, package));
        var report = new DevelopmentRemoveReport
        {
            Name = name,
            WasLoaded = old is not null,
            OldBuildCollected = true,
        };
        if (old is not null)
        {
            WeakReference oldContext = HoldTabs(old, out HeldToolTabs tabs);
            await packages.Unload(old);
            if (packages.FindLoadedPackage(name).Contains(old))
            {
                LoadedToolTabSwap.PutBack(tabs);
                throw new DevelopmentReloadException(
                    "extension_unload_failed",
                    $"'{name}' could not be unloaded; see the Beutl log."
                );
            }

            (report.ObjectsTakenOut, report.ObjectsNotTakenOut, report.HistoriesCleared) = await TakeOutObjectsAsync(
                oldContext
            );
            // With the extension gone, every held tab closes in its place.
            report.TabsClosed = LoadedToolTabSwap.PutBack(tabs).Count;
            report.OldBuildCollected = await IsCollectedAsync(oldContext);
        }

        // A copy still in memory cannot be deleted on Windows; it is marked so that it does not load at the next start.
        await Task.Run(() => DevelopmentExtensions.DeleteAll(_root, name));
        NotifyRemoved(report);
        BuildsChanged?.Invoke();
        return report;
    }

    private static bool IsPlainName(string name) =>
        name.Length > 0
        && !name.StartsWith('.')
        && Path.GetFileName(name) == name
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && name.IndexOfAny(['/', '\\']) < 0;

    // The project's assembly: the one the build's deps.json is named after, or the only assembly in the folder.
    internal static string InferName(string buildOutput)
    {
        string[] deps = Directory.GetFiles(buildOutput, "*.deps.json");
        string[] names =
            deps.Length > 0
                ? [.. deps.Select(file => Path.GetFileName(file)[..^".deps.json".Length])]
                :
                [
                    .. Directory
                        .GetFiles(buildOutput, "*.dll")
                        .Select(Path.GetFileNameWithoutExtension)
                        .OfType<string>(),
                ];
        names = [.. names.Where(candidate => File.Exists(Path.Combine(buildOutput, $"{candidate}.dll")))];
        return names.Length == 1
            ? names[0]
            : throw new DevelopmentReloadException(
                "build_ambiguous",
                "Name the extension's assembly: the folder does not show which one it is."
            );
    }

    // A package installed from the store, or a sideload, keeps its name; a development build may not take it over.
    private void RequireNoConflict(string name)
    {
        if (installed.GetLocalPackages(name).Any())
        {
            throw new DevelopmentReloadException(
                "extension_version_conflict",
                $"'{name}' is installed from the Beutl Store; uninstall it first."
            );
        }

        foreach (LocalPackage loaded in packages.FindLoadedPackage(name))
        {
            if (!DevelopmentExtensions.IsDevelopmentBuild(_root, loaded))
            {
                throw new DevelopmentReloadException(
                    "extension_version_conflict",
                    $"'{name}' is already loaded from elsewhere than a development build."
                );
            }
        }

        if (packages.GetSideLoadPackages().Any(package => StringComparer.OrdinalIgnoreCase.Equals(package.Name, name)))
        {
            throw new DevelopmentReloadException(
                "extension_version_conflict",
                $"'{name}' is in the sideload directory; remove it from there first."
            );
        }
    }

    private async Task<DevelopmentReloadReport> ReloadOnUiThreadAsync(string name, string copy)
    {
        LocalPackage? old = packages.FindLoadedPackage(name).SingleOrDefault();
        var report = new DevelopmentReloadReport
        {
            Name = name,
            LoadedFrom = copy,
            FirstLoad = old is null,
        };
        HeldToolTabs? tabs = null;
        if (old is not null)
        {
            WeakReference oldContext = HoldTabs(old, out tabs);
            // Unloading also waits for the context to go, which it cannot while the scenes hold its objects; the swap
            // below lets it go.
            await packages.Unload(old);
            if (packages.FindLoadedPackage(name).Contains(old))
            {
                // The package refused to unload, so its tools come back as they were, and the new copy goes.
                report.TabsMissing = Names(LoadedToolTabSwap.PutBack(tabs));
                await Task.Run(() => DevelopmentExtensions.DeleteFailedCopy(copy));
                throw new DevelopmentReloadException(
                    "extension_unload_failed",
                    $"'{name}' could not be unloaded; see the Beutl log."
                );
            }

            (report.ObjectsTakenOut, report.ObjectsNotTakenOut, report.HistoriesCleared) = await TakeOutObjectsAsync(
                oldContext
            );
            report.OldBuildCollected = await IsCollectedAsync(oldContext);
        }

        LocalPackage package = DevelopmentExtensions.Create(name, copy);
        try
        {
            packages.Load(package);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "The development build of {PackageName} failed to load.", name);
            report.LoadError = ex.Message;
        }

        if (report.LoadError is null && packages.GetLoadContext(package) is { } context)
        {
            LoadedSceneSwapResult putBack = await LoadedSceneObjectSwap.PutBackAsync(editors, type =>
                ReferenceEquals(AssemblyLoadContext.GetLoadContext(type.Assembly), context)
            );
            report.ObjectsPutBack = putBack.Objects.Swapped.Count;
            report.ObjectsNotPutBack = TypeNames(putBack.Objects.Left);
            report.HistoriesCleared += putBack.HistoryCleared.Count;
        }

        if (tabs is not null)
        {
            IReadOnlyList<HeldToolTab> missing = LoadedToolTabSwap.PutBack(tabs);
            report.TabsMissing = Names(missing);
            report.TabsReopened = tabs.Editors.Sum(editor => editor.Tabs.Count) - missing.Count;
        }

        // A copy that failed to load goes, and every other stays, so the next start loads the last build that loaded,
        // however many failed since. Once a build loads, the earlier copies go, except the old one while it is still
        // in memory. Inside the reload's gate, so the cleanup never sees the copy of a reload that follows.
        if (report.LoadError is not null)
        {
            await Task.Run(() => DevelopmentExtensions.DeleteFailedCopy(copy));
        }
        else
        {
            string[] keep = !report.OldBuildCollected && old?.InstalledPath is { } oldCopy ? [copy, oldCopy] : [copy];
            await Task.Run(() => DevelopmentExtensions.DeleteCopiesExcept(_root, name, keep));
        }
        Notify(report);
        BuildsChanged?.Invoke();
        return report;
    }

    // In a method of its own, so nothing on this frame keeps the old context alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference HoldTabs(LocalPackage old, out HeldToolTabs tabs)
    {
        PluginLoadContext? context = packages.GetLoadContext(old);
        tabs = LoadedToolTabSwap.TakeOut(editors, type =>
            context is not null && ReferenceEquals(AssemblyLoadContext.GetLoadContext(type.Assembly), context)
        );
        return new WeakReference(context, trackResurrection: true);
    }

    // Returns only counts and names: the swap's result holds the old objects, and a frame that awaited it can keep it
    // until the frame ends.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<(int TakenOut, string[] Left, int HistoriesCleared)> TakeOutObjectsAsync(WeakReference context)
    {
        LoadedSceneSwapResult result = await LoadedSceneObjectSwap.TakeOutAsync(editors, type =>
            ReferenceEquals(AssemblyLoadContext.GetLoadContext(type.Assembly), context.Target)
        );
        return (result.Objects.Swapped.Count, TypeNames(result.Objects.Left), result.HistoryCleared.Count);
    }

    // Lets go what still holds the old objects for a moment: the views of the swapped objects and tabs, which detach
    // as the window renders, and the auto-save of the swap, whose progress reports hold its operations until it
    // finishes. A headless test, whose dispatcher and windows run only when told, runs them here.
    internal Func<Task> WaitForViews { get; init; } = static () => Task.Delay(100);

    private async Task<bool> IsCollectedAsync(WeakReference context)
    {
        for (int i = 0; context.IsAlive && i < 50; i++)
        {
            await WaitForViews();
            // The auto-save of the swap holds the old objects until it is written; a slow disk gets a few seconds.
            if (i < 40 && IsAutoSaving())
                continue;
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        return !context.IsAlive;
    }

    private bool IsAutoSaving() =>
        LoadedSceneObjectSwap
            .SceneEditors(editors.TabItemsOfEveryWindow)
            .Any(editor => editor.Workspace.Activity.CountOf(SessionActivityKind.AutoSave) > 0);

    private void Notify(DevelopmentReloadReport report)
    {
        if (notifications is null)
            return;
        if (report.LoadError is not null)
        {
            notifications.ShowWarning(
                ExtensionsStrings.PackageInstaller,
                string.Format(
                    report.HistoriesCleared > 0
                        ? ExtensionsStrings.DevelopmentBuild_LoadFailedHistoryCleared
                        : ExtensionsStrings.DevelopmentBuild_LoadFailed,
                    report.Name,
                    report.LoadError
                )
            );
        }
        else
        {
            notifications.ShowInformation(
                ExtensionsStrings.PackageInstaller,
                report.HistoriesCleared > 0
                    ? string.Format(ExtensionsStrings.DevelopmentBuild_ReloadedHistoryCleared, report.Name)
                    : string.Format(ExtensionsStrings.DevelopmentBuild_Reloaded, report.Name)
            );
        }
    }

    private void NotifyRemoved(DevelopmentRemoveReport report)
    {
        notifications?.ShowInformation(
            ExtensionsStrings.PackageInstaller,
            string.Format(
                report.HistoriesCleared > 0
                    ? ExtensionsStrings.DevelopmentBuild_RemovedHistoryCleared
                    : ExtensionsStrings.DevelopmentBuild_Removed,
                report.Name
            )
        );
    }

    private static string[] TypeNames(IEnumerable<ICoreSerializable> objects) =>
        [.. objects.Select(FallbackHelper.GetTypeName)];

    private static string[] Names(IEnumerable<HeldToolTab> tabs) => [.. tabs.Select(tab => tab.Name)];
}

// What a reload did. OldBuildCollected is false when something outside the swapped objects and tabs still holds the
// old build, which then stays in memory beside the new one until Beutl restarts.
internal sealed class DevelopmentReloadReport
{
    public required string Name { get; init; }

    public required string LoadedFrom { get; init; }

    public bool FirstLoad { get; init; }

    public bool OldBuildCollected { get; set; }

    public int ObjectsTakenOut { get; set; }

    public IReadOnlyList<string> ObjectsNotTakenOut { get; set; } = [];

    public int ObjectsPutBack { get; set; }

    public IReadOnlyList<string> ObjectsNotPutBack { get; set; } = [];

    public int TabsReopened { get; set; }

    public IReadOnlyList<string> TabsMissing { get; set; } = [];

    public int HistoriesCleared { get; set; }

    public string? LoadError { get; set; }
}

// What a removal did. A build that was not loaded, as after a start in the restricted mode, only had its copies deleted.
internal sealed class DevelopmentRemoveReport
{
    public required string Name { get; init; }

    public bool WasLoaded { get; init; }

    public bool OldBuildCollected { get; set; }

    public int ObjectsTakenOut { get; set; }

    public IReadOnlyList<string> ObjectsNotTakenOut { get; set; } = [];

    public int TabsClosed { get; set; }

    public int HistoriesCleared { get; set; }
}

internal sealed class DevelopmentReloadException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
