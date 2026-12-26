using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.ViewModels.Dialogs;

public sealed class CreateNewSceneViewModel : NewDocumentViewModel
{
    private readonly Project _proj;
    private readonly EditorService _editorService;

    public CreateNewSceneViewModel(ProjectService projectService, EditorService editorService)
        : this(projectService, editorService, directoryExists: null) { }

    internal CreateNewSceneViewModel(
        ProjectService projectService,
        EditorService editorService,
        Func<string, bool>? directoryExists = null
    )
        : this(
            projectService.CurrentProject.Value
                ?? throw new InvalidOperationException("A scene can be created only in an open project."),
            editorService,
            directoryExists
        ) { }

    private CreateNewSceneViewModel(Project project, EditorService editorService, Func<string, bool>? directoryExists)
        : base(Path.GetDirectoryName(project.Uri!.LocalPath)!, "Scene", directoryExists)
    {
        _editorService = editorService;
        _proj = project;

        Create.Subscribe(async () =>
        {
            // A worktree mutation, such as a branch switch or a project being deleted from disk, could
            // replace or remove the folder the scene goes to while it is written and its tab opens.
            using IDisposable? open = _editorService.TryBeginEditorFileOpen();
            if (open is null)
            {
                _editorService
                    .AppServices.GetRequiredService<INotificationService>()
                    .ShowWarning(Strings.CreateNewScene, MessageStrings.ProjectFilesBeingChanged);
                return;
            }

            Scene scene;
            try
            {
                if (_proj.FileGuard?.Check() == false)
                    return;

                scene = new Scene(Size.Value.Width, Size.Value.Height, Name.Value)
                {
                    FrameRate = { Value = FrameRateText.Parse(FrameRate.Value)!.Value },
                    SampleRate = { Value = SampleRate.Value },
                    ChannelLayout = { Value = ChannelLayout.Value },
                };
                CoreSerializer.StoreToUri(
                    scene,
                    UriHelper.CreateFromPath(
                        Path.Combine(Location.Value, Name.Value, $"{Name.Value}.{EditorConstants.SceneFileExtension}")
                    )
                );

                // Keep the source tab selected until the new editor can inherit its layout.
                using (_editorService.SuppressProjectItemActivation())
                {
                    ProjectPersistence.AddItemAndPersist(_proj, scene);
                }
            }
            catch (Exception ex)
            {
                // Surface a scene-write or persist failure. AddItemAndPersist has already rolled the
                // add back; awaited so Handle()'s API-error path runs instead of being dropped.
                await ex.Handle(_editorService.AppServices.GetRequiredService<INotificationService>());
                return;
            }

            // Activation is not part of persistence, so a failure here must not be reported as a
            // save failure — kept outside the try above.
            _editorService.ActivateNewScene(scene);
        });
    }
}
