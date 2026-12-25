using Beutl.Editor;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.ViewModels.Dialogs;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// What a new project is made of. With PackagePath, the package of a user template, its scenes keep their own format.
internal sealed record NewProject(
    string Name, string Location, int Width, int Height, Rational FrameRate, int SampleRate, SpeakerLayout ChannelLayout,
    string? PackagePath)
{
    public DockLayoutOption? Layout { get; init; }

    public bool TracksHistory { get; init; }

    // Runs once the project's files are written, before it opens.
    public Func<Project, Task>? Written { get; init; }

    public static NewProject FromTemplate(ProjectTemplateItem template, string name, string location)
        => new(name, location, template.Width, template.Height, FrameRateText.Parse(template.FrameRate)!.Value,
            template.SampleRate, template.ChannelLayout, template.PackagePath);
}

// Makes a project for the new project dialog and for the start screen's composer: it opens with its layout and its first
// version in place.
internal sealed class NewProjectCreator(
    ProjectService projectService, IProjectVersionControlInitializer versionControlInitializer)
{
    private readonly ILogger _logger = Log.CreateLogger<NewProjectCreator>();

    // Whether Git is there to track a new project with.
    public async Task<bool> CanTrackHistoryAsync()
    {
        try
        {
            GitAvailability availability = await versionControlInitializer.GetAvailabilityAsync(CancellationToken.None);
            return availability.State == GitAvailabilityState.Installed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to detect Git while creating a project.");
            return false;
        }
    }

    // Null when there is no project. Creating surfaces failures to the user itself.
    public async Task<Project?> CreateAsync(NewProject newProject)
    {
        // The first version is recorded before the project opens, so the editor never appears while
        // it still has to wait for Git.
        INewProjectVersionControlSetup? versionControl =
            newProject.TracksHistory
                ? versionControlInitializer.BeginNewProject()
                : null;
        try
        {
            async Task BeforeOpening(Project project, CancellationToken cancellationToken)
            {
                if (newProject.Layout is { } layout)
                    WriteLayout(project, layout);
                if (newProject.Written is { } written)
                    await written(project);
                if (versionControl is not null)
                    await InitializeVersionControlAsync(versionControl, project, cancellationToken);
            }

            return newProject.PackagePath is { } packagePath
                ? await projectService.CreateProjectFromTemplate(
                    packagePath, newProject.Name, newProject.Location, BeforeOpening)
                : await projectService.CreateProject(
                    newProject.Width, newProject.Height,
                    newProject.FrameRate, newProject.SampleRate,
                    newProject.Name,
                    newProject.Location,
                    BeforeOpening,
                    newProject.ChannelLayout);
        }
        finally
        {
            if (versionControl is not null)
            {
                await versionControl.DisposeAsync();
            }
        }
    }

    // Opens the project's first scene in layout, with the project list open or closed as the layout has it. The
    // scene's view state is where the editor finds its layout; a layout that cannot be written leaves the default.
    private void WriteLayout(Project project, DockLayoutOption layout)
    {
        try
        {
            if (project.Items.OfType<Scene>().FirstOrDefault() is { Uri: { IsFile: true } sceneUri } scene)
            {
                bool isDefault = layout.BuiltIn is { } builtIn
                                 && builtIn == BuiltInDockLayouts.DefaultFor(scene.FrameSize.Value.Width, scene.FrameSize.Value.Height);
                string file = Path.Combine(
                    Path.GetDirectoryName(sceneUri.LocalPath)!,
                    EditorConstants.BeutlFolder,
                    EditorConstants.ViewStateFolder,
                    Path.GetFileNameWithoutExtension(sceneUri.LocalPath) + ".config");
                // A scene opens in the layout for its size without a view state, but one a template brought would
                // open the template's layout instead of the one picked.
                if (!isDefault || File.Exists(file))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    layout.CreateSceneViewState().JsonSave(file);
                }
            }

            // A layout that does not say leaves the project list as it was last used.
            if (layout.ShowsProjectList is { } expanded && project.Uri is { IsFile: true } projectUri)
                ProjectViewState.SaveProjectListExpanded(projectUri.LocalPath, expanded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to write the dock layout of the new project.");
        }
    }

    // A failed or canceled initialization still opens the project, untracked, so the user keeps what they
    // created.
    private async Task InitializeVersionControlAsync(
        INewProjectVersionControlSetup versionControl,
        Project project,
        CancellationToken cancellationToken)
    {
        try
        {
            await versionControl.InitializeAsync(project, cancellationToken);
        }
        catch (Exception ex)
        {
            await ex.Handle(projectService.Notifications);
        }
    }
}
