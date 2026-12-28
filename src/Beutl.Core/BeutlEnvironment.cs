#if !Beutl_ExceptionHandler
namespace Beutl;
#else
namespace Beutl.ExceptionHandler;
#endif

public static class BeutlEnvironment
{
    public const string HomeVariable = "BEUTL_HOME";

    internal const string ExtensionsFolderName = "extensions";

    public static string GetHomeDirectoryPath()
    {
        string? dir = Environment.GetEnvironmentVariable(HomeVariable);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            // Made here when it is missing: the default home instead would let a run that was meant to stay apart write
            // to the user's own settings.
            Directory.CreateDirectory(dir);
            return dir;
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".beutl");
    }

    public static string GetPackagesDirectoryPath()
    {
        return Path.Combine(GetHomeDirectoryPath(), "packages");
    }

    public static string GetSideloadsDirectoryPath()
    {
        return Path.Combine(GetHomeDirectoryPath(), "sideloads");
    }

    public static string GetTemplatesDirectoryPath()
    {
        return Path.Combine(GetHomeDirectoryPath(), "templates");
    }

    public static string GetMaterialsDirectoryPath()
    {
        return Path.Combine(GetHomeDirectoryPath(), "materials");
    }

    /// <summary>
    /// The folder below the Beutl home for the files of one extension package: its own data, and software that it downloads.
    /// </summary>
    /// <remarks>
    /// The folder is not created here. Beutl keeps it when the package is updated or uninstalled.
    /// </remarks>
    /// <param name="packageId">The ID of the extension's NuGet package.</param>
    /// <exception cref="ArgumentException"><paramref name="packageId"/> is not a package ID.</exception>
    public static string GetExtensionDirectoryPath(string packageId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        // The ID becomes the name of the folder, so it must not lead to another one.
        if (packageId.Trim('.').Length == 0 || !packageId.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_'))
            throw new ArgumentException($"'{packageId}' is not a package ID.", nameof(packageId));

        return Path.Combine(GetHomeDirectoryPath(), ExtensionsFolderName, packageId);
    }
}
