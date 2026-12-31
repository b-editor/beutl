using Avalonia.Media.Imaging;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using Beutl.ViewModels.Dialogs;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

/// <summary>
/// The user's project templates: project packages, as the project export writes them, in a folder of BEUTL_HOME.
/// A template is named after its file.
/// </summary>
internal sealed class ProjectTemplateLibrary(string directoryPath)
{
    // A picture as wide as the dialog shows it at twice the scale.
    private const int ThumbnailDecodeWidth = 360;
    private static readonly ILogger s_logger = Log.CreateLogger<ProjectTemplateLibrary>();

    private readonly ProjectTemplateFolder _folder = new(directoryPath);

    public string DirectoryPath => _folder.DirectoryPath;

    public static ProjectTemplateLibrary CreateDefault()
        => new(ProjectTemplateFolder.Of(BeutlEnvironment.GetHomeDirectoryPath()).DirectoryPath);

    /// <summary>Reads the templates in the folder, by name. A package that cannot be read is left out.</summary>
    public Task<IReadOnlyList<ProjectTemplateItem>> LoadAsync(CancellationToken cancellationToken)
        => Task.Run(() => Load(cancellationToken), cancellationToken);

    /// <summary>The file a template named <paramref name="name"/> is saved to.</summary>
    public string GetPackagePath(string name) => _folder.GetPackagePath(name);

    /// <summary>A name for a template that no template has yet: <paramref name="baseName"/>, or with a number after it.</summary>
    public string UniqueName(string baseName) => _folder.UniqueName(baseName);

    /// <summary>Renames a template's file, and returns the renamed template, or null when the name cannot be used.</summary>
    public ProjectTemplateItem? Rename(ProjectTemplateItem template, string newName)
    {
        newName = newName.Trim();
        if (template.PackagePath is not { } packagePath
            || newName.Length == 0
            || newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return null;
        }

        string target = GetPackagePath(newName);
        if (File.Exists(target) && !string.Equals(target, packagePath, StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            File.Move(packagePath, target);
            return TryRead(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Failed to rename the project template {Template}.", packagePath);
            return null;
        }
    }

    public bool Delete(ProjectTemplateItem template)
    {
        if (template.PackagePath is not { } packagePath)
            return false;

        try
        {
            File.Delete(packagePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Failed to delete the project template {Template}.", packagePath);
            return false;
        }
    }

    private IReadOnlyList<ProjectTemplateItem> Load(CancellationToken cancellationToken)
    {
        var templates = new List<ProjectTemplateItem>();
        foreach (ProjectTemplatePackage package in _folder.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            templates.Add(Create(package));
        }

        templates.Sort((x, y) => StringComparer.CurrentCultureIgnoreCase.Compare(x.Name, y.Name));
        return templates;
    }

    // The size, rates and layout of the project's first scene, and the project's picture, read from the package
    // without unpacking it.
    internal static ProjectTemplateItem? TryRead(string packagePath)
        => ProjectTemplatePackage.TryRead(packagePath) is { } package ? Create(package) : null;

    private static ProjectTemplateItem Create(ProjectTemplatePackage package) => ProjectTemplateItem.FromPackage(
        package.PackagePath,
        package.Name,
        package.Width,
        package.Height,
        package.FrameRate is { } rate && FrameRateText.Parse(rate) is { } parsed ? FrameRateText.Format(parsed) : "30",
        package.SampleRate,
        package.Channels,
        package.ReadPicture(static stream => Bitmap.DecodeToWidth(stream, ThumbnailDecodeWidth, BitmapInterpolationMode.HighQuality)),
        package.DockLayout);
}
