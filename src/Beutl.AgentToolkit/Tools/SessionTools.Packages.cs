using System.ComponentModel;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

// NotIncluded names the files and fonts that the package lacks, because they could not be read.
public sealed record ProjectPackageResponse(string OutputPath, long Bytes, IReadOnlyList<string> NotIncluded);

public sealed record ProjectTemplateSummary(string Name, int Width, int Height, string? FrameRate, string PackagePath);

public sealed record ProjectTemplatesResponse(IReadOnlyList<ProjectTemplateSummary> Templates);

public sealed record SaveProjectTemplateResponse(string Name, string PackagePath, IReadOnlyList<string> NotIncluded);

public sealed record PlacedProjectResponse(string ProjectFile, OpenProjectResponse Opened);

// Projects as one file: .beutl packages, and the templates, which are packages in a folder of the profile.
public sealed partial class SessionTools
{
    [McpServerTool(Name = "export_project_package")]
    [Description("Writes the whole project into one .beutl package, with every media file and font that it uses, to open it on another computer or keep it. Unsaved edits are saved first. This is not a video; export_video makes one.")]
    public ValueTask<ToolResult<ProjectPackageResponse>> ExportProjectPackage(
        [Description("Absolute path of the package. A path without an extension gets .beutl.")]
        string outputPath,
        bool confirmOverwrite = false,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            string path = NormalizePackagePath(outputPath, nameof(outputPath));
            destructiveGuard.EnsureOverwriteAllowed(path, confirmOverwrite);
            IReadOnlyList<string> notIncluded = await WritePackageAsync(sessions.RequireSession(), path, cancellationToken).ConfigureAwait(false);
            return new ProjectPackageResponse(path, new FileInfo(path).Length, notIncluded);
        });

    [McpServerTool(Name = "import_project_package")]
    [Description("Unpacks a .beutl package into a new folder below destinationDirectory, named after the package, and opens its project as open_project does.")]
    public ValueTask<ToolResult<PlacedProjectResponse>> ImportProjectPackage(
        [Description("Absolute path of the .beutl package.")]
        string path,
        [Description("Absolute path of the folder to put the project's folder in.")]
        string destinationDirectory,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            string package = RequirePackage(ToolPaths.RequireAbsolute(path, nameof(path)), nameof(path));
            string destination = ToolPaths.RequireAbsolute(destinationDirectory, nameof(destinationDirectory));
            // It gives no reason for a package that it cannot read.
            string file = (await ProjectPackageService.Current.ImportAsync(package, destination, cancellationToken: cancellationToken).ConfigureAwait(false))
                ?.Uri?.LocalPath ?? throw ReconcileException.Rejected($"'{package}' holds no project that could be unpacked into '{destination}'.", nameof(path));
            return new PlacedProjectResponse(file, DescribeOpened(await projects.OpenProjectAsync(file, cancellationToken).ConfigureAwait(false)));
        });

    [McpServerTool(Name = "list_project_templates", ReadOnly = true)]
    [Description("Lists the project templates that the user saved, with the size and the frame rate of each one's first scene. create_project_from_template makes a project of one. They are packages in a folder: rename or delete the file at packagePath to rename or delete a template.")]
    public ToolResult<ProjectTemplatesResponse> ListProjectTemplates()
        => Execute(() => new ProjectTemplatesResponse(
        [
            .. (templates?.Folder.Read() ?? []).OrderBy(template => template.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(template => new ProjectTemplateSummary(template.Name, template.Width, template.Height, template.FrameRate, template.PackagePath)),
        ]));

    [McpServerTool(Name = "save_project_template")]
    [Description("Saves the project as a template, which the New Project dialog and create_project_from_template offer. A template is a copy: later edits of the project do not change it.")]
    public ValueTask<ToolResult<SaveProjectTemplateResponse>> SaveProjectTemplate(
        [Description("Name of the template. Omit for the name of the project, with a number when a template has it.")]
        string? name = null,
        [Description("Required when a template of that name exists, which it replaces.")]
        bool confirmOverwrite = false,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            ProjectTemplateFolder folder = RequireTemplates();
            IEditingSession session = sessions.RequireSession();
            name = name is null
                ? folder.UniqueName(session.ReadOnSession(() => GetProjectName(session)))
                : RequireFileName(name, nameof(name));
            string path = folder.GetPackagePath(name);
            destructiveGuard.EnsureOverwriteAllowed(path, confirmOverwrite);
            return new SaveProjectTemplateResponse(name, path, await WritePackageAsync(session, path, cancellationToken).ConfigureAwait(false));
        });

    [McpServerTool(Name = "create_project_from_template")]
    [Description("Creates a project as a copy of a project template, in a new folder with the project's name, and opens it as create_project does. create_project makes an empty one.")]
    public ValueTask<ToolResult<PlacedProjectResponse>> CreateProjectFromTemplate(
        [Description("Name of the template, from list_project_templates, or the absolute path of any .beutl package.")]
        string template,
        [Description("Name of the new project and its folder.")]
        string name,
        [Description("Absolute path of the folder to put the project's folder in.")]
        string directory,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            string package = Path.IsPathFullyQualified(template)
                ? RequirePackage(template, nameof(template))
                : FindTemplate(template);
            name = RequireFileName(name, nameof(name));
            string location = ToolPaths.RequireAbsolute(directory, nameof(directory));
            if (Path.Exists(Path.Combine(location, name)))
                throw ReconcileException.Rejected($"'{Path.Combine(location, name)}' exists already.", nameof(name), "Choose another name.");

            string file = await ProjectPackageService.Current.CreateFromTemplateAsync(package, location, name, cancellationToken).ConfigureAwait(false);
            return new PlacedProjectResponse(file, DescribeOpened(await projects.OpenProjectAsync(file, cancellationToken).ConfigureAwait(false)));
        });

    private async Task<IReadOnlyList<string>> WritePackageAsync(IEditingSession session, string path, CancellationToken cancellationToken)
    {
        if (projects is not IProjectPackageGateway gateway || decoders is null) throw new SessionUnavailableException();

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        ExportResult result = await gateway.ExportPackageAsync(session, decoders, path, cancellationToken).ConfigureAwait(false);
        return result.Success
            ? result.FailedResources
            : throw new ReconcileException(new ToolError(ErrorCode.OutputNotPublished, $"The package could not be written to '{path}'.", path));
    }

    private ProjectTemplateFolder RequireTemplates()
        => templates?.Folder ?? throw ReconcileException.Rejected("This host has no project templates.");

    private string FindTemplate(string name)
    {
        ProjectTemplatePackage[] all = [.. RequireTemplates().Read()];
        return (all.FirstOrDefault(template => template.Name == name)
                ?? all.FirstOrDefault(template => string.Equals(template.Name, name, StringComparison.OrdinalIgnoreCase)))?.PackagePath
               ?? throw ReconcileException.Rejected($"There is no project template '{name}'.", "template", "list_project_templates lists them.");
    }

    private static string GetProjectName(IEditingSession session)
        => Path.GetFileNameWithoutExtension((session is FileEditingSession file ? file.Project : (session.Root as Scene)?.FindHierarchicalParent<Project>())?.Uri?.LocalPath)
           ?? throw new SessionUnavailableException();

    private static string RequirePackage(string path, string target)
        => File.Exists(path) ? path : throw new ReconcileException(new ToolError(ErrorCode.MediaNotFound, $"Package not found: {path}", target));

    // A name that is a path would put the file somewhere else.
    internal static string RequireFileName(string name, string target)
    {
        name = name.Trim();
        return name.Length > 0 && name is not ("." or "..") && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name.IndexOfAny(['/', '\\', ':']) < 0
            ? name
            : throw ReconcileException.Rejected("Give a name that a file can have, and not a path.", target);
    }

    private static string NormalizePackagePath(string requestedPath, string target)
    {
        const string Extension = $".{EditorConstants.ProjectPackageExtension}";
        string path = ToolPaths.RequireAbsolute(requestedPath, target);
        if (Path.GetExtension(path).Length == 0) path += Extension;
        if (!string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase))
            throw ReconcileException.Rejected($"A project package has the extension '{Extension}'.", target);

        return ToolPaths.ResolveForWrite(path, target);
    }
}
