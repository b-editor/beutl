using System.Reactive.Linq;
using Beutl.Logging;
using Beutl.PackageTools.UI.Models;
using Beutl.Utilities;
using NuGet.Packaging.Core;
using Reactive.Bindings;

namespace Beutl.PackageTools.UI.ViewModels;

public record CleanPackage(PackageIdentity Package, ReactiveProperty<bool> Condition)
{
    public string DisplayName { get; } = $"{PackageDisplayNames.Default.GetName(Package.Id)} {Package.Version}";
}

public class CleanViewModel
{
    private readonly ILogger _logger = Log.CreateLogger<CleanViewModel>();
    private readonly PackageInstaller _installer;

    public CleanViewModel(BeutlApiApplication app)
    {
        _installer = app.GetResource<PackageInstaller>();
        PackageCleanContext context = _installer.PrepareForClean(null);
        RegistryUnavailable = context.RegistryUnavailable;

        Items = context
            .UnnecessaryPackages.Select(v => new CleanPackage(v, new(true)))
            .Do(v => v.Condition.Skip(1).Subscribe(c => ConditionChanged(v.Package, c)))
            .ToArray();

        if (RegistryUnavailable)
        {
            ErrorMessage.Value = Strings.Installed_package_registry_is_empty_or_incomplete;
        }

        SizeToBeReleased.Value = context.SizeToBeReleased;
        SizeToBeReleasedString = SizeToBeReleased
            .Select(v => StringFormats.ToHumanReadableSize(v))
            .ToReadOnlyReactiveProperty()!;

        Finished = Succeeded
            .CombineLatest(Failed, Canceled)
            .Select(t => t.First || t.Second || t.Third)
            .ToReadOnlyReactiveProperty();
    }

    private void ConditionChanged(PackageIdentity package, bool condition)
    {
        _logger.LogDebug("Condition changed for package {PackageId} to {Condition}.", package.Id, condition);
        long size = SizeToBeReleased.Value;

        string directory = Helper.ResolveInstalledDirectory(package);
        if (!Directory.Exists(directory))
        {
            _logger.LogWarning("Installed directory not found for package {PackageId}.", package.Id);
            return;
        }

        foreach (string file in Directory.GetFiles(directory, "*.*", SearchOption.AllDirectories))
        {
            if (condition)
            {
                size += new FileInfo(file).Length;
            }
            else
            {
                size -= new FileInfo(file).Length;
            }
        }

        SizeToBeReleased.Value = size;
        _logger.LogDebug("Updated SizeToBeReleased to {Size}.", size);
    }

    // The files that tell a package's name can be gone by now, so it comes from the list.
    private string FindDisplayName(string directory)
    {
        return Items.FirstOrDefault(v => Helper.ResolveInstalledDirectory(v.Package) == directory)?.DisplayName
            ?? Path.GetFileName(directory);
    }

    public CleanPackage[] Items { get; }

    public bool RegistryUnavailable { get; }

    public ReactiveProperty<long> SizeToBeReleased { get; } = new();

    public ReadOnlyReactiveProperty<string> SizeToBeReleasedString { get; }

    public ProgressState Progress { get; } = new();

    public ReactiveProperty<string> Message { get; } = new();

    public ReactiveProperty<string> ErrorMessage { get; } = new();

    public ReactiveProperty<bool> Succeeded { get; } = new();

    public ReactiveProperty<bool> Failed { get; } = new();

    public ReactiveProperty<bool> Canceled { get; } = new();

    public ReadOnlyReactiveProperty<bool> Finished { get; }

    public void Run(CancellationToken token)
    {
        try
        {
            if (RegistryUnavailable)
            {
                ErrorMessage.Value = Strings.Installed_package_registry_is_empty_or_incomplete;
                Failed.Value = true;
                return;
            }

            _logger.LogInformation("Starting to delete unnecessary packages.");

            PackageCleanContext context = _installer.PrepareForClean(
                Items.Where(v => !v.Condition.Value).Select(v => v.Package),
                token
            );

            Message.Value = Strings.Deleting_unnecessary_packages;
            _installer.Clean(context, Progress, token);
            Message.Value = Strings.Deleted_unnecessary_packages;

            if (context.FailedPackages?.Count > 0)
            {
                ErrorMessage.Value = $"""
                    {Strings.These_packages_were_not_deleted_successfully}
                    {string.Join('\n', context.FailedPackages.Select(i => $"- {FindDisplayName(i)}"))}
                    """;
                _logger.LogWarning(
                    "Some packages were not deleted successfully: {FailedPackages}",
                    context.FailedPackages
                );
                Failed.Value = true;
            }
            else
            {
                _logger.LogInformation("Successfully deleted all unnecessary packages.");
                Succeeded.Value = true;
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Operation was canceled.");
            ErrorMessage.Value = Strings.Operation_canceled;
            Canceled.Value = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception occurred while deleting packages.");
            ErrorMessage.Value = ex.Message;
            Failed.Value = true;
        }
    }
}
