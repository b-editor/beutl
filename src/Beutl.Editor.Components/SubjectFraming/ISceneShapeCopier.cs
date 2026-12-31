using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.SubjectFraming;

// Makes a copy of a scene in a frame of another shape, puts it into the project, and opens it. The copy is on its own from then on.
internal interface ISceneShapeCopier
{
    // ratio is the shape as people write it, such as 9:16. The copy is named after it.
    Task CopyAsync(Scene scene, PixelSize frame, string ratio);
}
