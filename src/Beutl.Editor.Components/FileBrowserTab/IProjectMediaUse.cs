using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.FileBrowserTab;

// A file that a scene uses, with the element that does, or null for an input of the scene. The path is a full one.
internal readonly record struct MediaUse(string Path, Scene Scene, Element? Element);

// The media that the scenes of a project use, for the file browsers of its editors. Used on the UI thread.
internal interface IProjectMediaUse
{
    // Raised for each edit of a scene, whether it changes what is used or not, so a listener waits until none follows.
    event Action? Changed;

    // Looks again only at what has been edited since the last time, so it can be asked after an edit.
    IReadOnlyList<MediaUse> GetUses();
}
