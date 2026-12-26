using System.CodeDom.Compiler;
using Beutl.Api.Services;
using Beutl.Services;

namespace Beutl.Services.StartupTasks;

// Reports the extensions that failed to load.
public sealed class AfterLoadingExtensionsTask : StartupTask
{
    private readonly Startup _startup;

    public AfterLoadingExtensionsTask(Startup startup)
    {
        _startup = startup;
        Task = Task.Run(async () =>
        {
            LoadInstalledExtensionTask t1 = _startup.GetTask<LoadInstalledExtensionTask>();
            LoadPrimitiveExtensionTask t2 = _startup.GetTask<LoadPrimitiveExtensionTask>();
            await Task.WhenAll(t1.Task, t2.Task);

            // CheckForPackageUpdatesTask reports the API mismatches, once it knows which of them have an update.
            ShowFailures(
                _startup.Notifications,
                [.. t1.Failures.Where(failure => failure.Item2 is not PackageApiMismatchException), .. t2.Failures]
            );
        });
    }

    public override Task Task { get; }

    internal static void ShowFailures(
        INotificationService notifications,
        IReadOnlyList<(LocalPackage, Exception)> failures
    )
    {
        foreach ((_, Exception exception) in failures)
        {
            if (exception is PackageApiMismatchException mismatch)
                ShowMismatch(notifications, ExtensionsStrings.PackageNotLoaded, mismatch);
        }

        (LocalPackage, Exception)[] others =
        [
            .. failures.Where(failure => failure.Item2 is not PackageApiMismatchException),
        ];
        if (others.Length == 0)
            return;

        notifications.ShowError(
            MessageStrings.FailedToLoadPackage,
            string.Format(MessageStrings.FailedToLoadNPackages, others.Length),
            actions: [new(Strings.Details, () => ShowPackageLoadingError(others))]
        );
    }

    // A package built for another Beutl version is named, with the APIs it uses that this Beutl lacks.
    // titleFormat says what did not happen to it: the load, the install or the update.
    internal static void ShowMismatch(
        INotificationService notifications,
        string titleFormat,
        PackageApiMismatchException mismatch
    )
    {
        LocalPackage package = mismatch.Package;
        string examples = string.Join(", ", mismatch.Problems.Take(3).Select(problem => problem.Api));
        notifications.ShowError(
            string.Format(titleFormat, PackageDisplayNames.Default.GetName(package)),
            package.TargetVersion is { } target
                ? string.Format(
                    ExtensionsStrings.PackageUsesMissingApisForVersion,
                    target,
                    mismatch.Problems.Count,
                    BeutlApplication.Version,
                    examples
                )
                : string.Format(
                    ExtensionsStrings.PackageUsesMissingApis,
                    mismatch.Problems.Count,
                    BeutlApplication.Version,
                    examples
                ),
            actions: [new(Strings.Details, () => ShowPackageLoadingError([(package, mismatch)]))]
        );
    }

    // ユーザー向けのテキストファイルを生成して、デフォルトのテキストエディタで表示する。
    private static async void ShowPackageLoadingError(IReadOnlyList<(LocalPackage, Exception)> failures)
    {
        string file = Path.GetTempFileName();
        file = Path.ChangeExtension(file, ".txt");

        using (StreamWriter baseWriter = File.CreateText(file))
        using (var writer = new IndentedTextWriter(baseWriter, "  "))
        {
            baseWriter.AutoFlush = false;
            writer.WriteLine(string.Format(MessageStrings.FailedToLoadNPackages, failures.Count));
            writer.WriteLine();
            foreach ((LocalPackage pkg, Exception ex) in failures)
            {
                writer.WriteLine("Package:");
                writer.Indent++;
                writer.WriteLine($"Name: '{pkg.Name}'");
                writer.WriteLine($"DisplayName: '{pkg.DisplayName}'");
                writer.WriteLine($"Version: '{pkg.Version}'");
                writer.WriteLine($"Publisher: '{pkg.Publisher}'");
                writer.WriteLine($"WebSite: '{pkg.WebSite}'");
                writer.WriteLine($"Description: '{pkg.Description}");
                writer.WriteLine($"ShortDescription: '{pkg.ShortDescription}'");
                writer.WriteLine($"Tags: '{string.Join(',', pkg.Tags)}'");
                writer.WriteLine($"InstalledPath: '{pkg.InstalledPath}'");
                writer.Indent--;
                writer.WriteLine(ex.ToString());
                writer.WriteLine();
            }

            await writer.FlushAsync();
        }

        Process.Start(new ProcessStartInfo(file) { UseShellExecute = true, Verb = "open" });
    }
}
