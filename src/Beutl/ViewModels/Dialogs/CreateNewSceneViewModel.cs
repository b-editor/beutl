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
        : this(projectService, editorService, current: null)
    {
    }

    // current is the scene that is open where the dialog is asked for. The new one starts with its settings, as the scenes of a
    // project are mostly made for the same video.
    internal CreateNewSceneViewModel(
        ProjectService projectService, EditorService editorService, Scene? current, Func<string, bool>? directoryExists = null)
        : this(
            projectService.CurrentProject.Value
                ?? throw new InvalidOperationException("A scene can be created only in an open project."),
            editorService,
            current,
            directoryExists)
    {
    }

    private CreateNewSceneViewModel(
        Project project, EditorService editorService, Scene? current, Func<string, bool>? directoryExists)
        : base(Path.GetDirectoryName(project.Uri!.LocalPath)!, "Scene", directoryExists)
    {
        _editorService = editorService;
        _proj = project;
        if (current is not null)
        {
            Size.Value = new(current.FrameSize.Value.Width, current.FrameSize.Value.Height);
            FrameRate.Value = FrameRateText.Format(current.FrameRate.Value);
            SampleRate.Value = current.SampleRate.Value;
            ChannelLayout.Value = current.ChannelLayout.Value;
        }

        Create.Subscribe(async () =>
        {
            // A worktree mutation, such as a branch switch or a project being deleted from disk, could
            // replace or remove the folder the scene goes to while it is written and its tab opens.
            using IDisposable? open = _editorService.TryBeginEditorFileOpen();
            if (open is null)
            {
                _editorService.AppServices.GetRequiredService<INotificationService>().ShowWarning(Strings.CreateNewScene, MessageStrings.ProjectFilesBeingChanged);
                return;
            }

            Scene scene;
            try
            {
                if (_proj.FileGuard?.Check() == false) return;

                scene = new Scene(Size.Value.Width, Size.Value.Height, Name.Value)
                {
                    FrameRate = { Value = FrameRateText.Parse(FrameRate.Value)!.Value },
                    SampleRate = { Value = SampleRate.Value },
                    ChannelLayout = { Value = ChannelLayout.Value },
                };
                CoreSerializer.StoreToUri(scene,
                    UriHelper.CreateFromPath(Path.Combine(Location.Value, Name.Value,
                        $"{Name.Value}.{EditorConstants.SceneFileExtension}")));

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
