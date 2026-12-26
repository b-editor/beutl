using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tools;

public sealed partial class RenderTools
{
    // The session's fonts are captured with the snapshot: a render or background job that runs after the session
    // is replaced, or its project closes, still resolves that project's fonts.
    internal Scene RequireSceneSnapshot(out Media.FontManager fonts)
    {
        IEditingSession session = sessions.RequireSession();
        fonts = session.Fonts;
        return CreateSceneSnapshot(session);
    }

    internal Scene RequireSceneSnapshot(out Media.FontManager fonts, out UnloadedObjectSceneCapture unloadedObjects)
    {
        IEditingSession session = sessions.RequireSession();
        fonts = session.Fonts;
        return CreateSceneSnapshot(session, out unloadedObjects);
    }

    internal static Scene CreateSceneSnapshot(IEditingSession session) => CreateSceneSnapshot(session, out _);

    internal static Scene CreateSceneSnapshot(IEditingSession session, out UnloadedObjectSceneCapture unloadedObjects)
    {
        ArgumentNullException.ThrowIfNull(session);

        (Scene Snapshot, UnloadedObjectSceneCapture UnloadedObjects) rendered = session.ReadOnSession(() =>
        {
            if (session.Root is not Scene scene)
            {
                throw new ReconcileException(
                    new ToolError(
                        ErrorCode.ValidationRejected,
                        "The current editing session is not attached to a scene."
                    )
                );
            }

            // Read the unloaded objects before making the clone: SuppressedStorageSource is not part of the snapshot, and
            // this stays on the scene's thread so a concurrent edit cannot change either half mid-read.
            UnloadedObjectSceneCapture captured = UnloadedObjectDiagnostics.Capture(scene);

            // Renders and analyzers run after ReadOnSession releases the dispatch lock, so a
            // concurrent apply_edit can mutate the live scene mid-render for ANY session source;
            // every snapshot must be an isolated clone.
            return (SceneSnapshot.Create(scene), captured);
        });
        unloadedObjects = rendered.UnloadedObjects;
        return rendered.Snapshot;
    }
}
