namespace Beutl.Editor.Components.OutputTab;

// An export that runs now, of an output profile or of an agent, as the editor lists them.
internal interface IRunningOutput
{
    // The scene's file, and what tells the export apart from others of that scene.
    string Title { get; }

    // Cancels the export, and starts no other where it is part of a run of the checked profiles.
    void StopWithItsRun();
}
