using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// A scene made only to be drawn. Its elements need paths for the scene to relate them to its own, though nothing is
// read from or written to them.
internal static class DetachedScene
{
    public static Scene Create(
        string directoryName,
        string sceneFileName,
        PixelSize frameSize,
        MediaTime duration,
        params ReadOnlySpan<Element> elements
    )
    {
        string directory = Path.Combine(Path.GetTempPath(), directoryName);
        var scene = new Scene(frameSize.Width, frameSize.Height, string.Empty)
        {
            Duration = { Value = duration },
            Uri = ObjectTemplateItem.ToFileUri(Path.Combine(directory, sceneFileName)),
        };
        foreach (Element element in elements)
        {
            element.Uri = ObjectTemplateItem.ToFileUri(Path.Combine(directory, $"{element.Id.Value}.belm"));
            scene.Children.Add(element);
        }

        return scene;
    }
}
