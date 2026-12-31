using Beutl.Engine.Expressions;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.Services;

// Where the file of a scene that is made for a project goes, and whether the project still needs it.
internal static class ProjectSceneFiles
{
    // A name that can be a file and that no scene of the project has, and the file for it.
    public static (string Name, Uri Uri) Reserve(Project project, string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        // Windows takes no name that ends with a dot, and the others hide one that starts with it.
        string stem = string.Concat(name.Select(letter => invalid.Contains(letter) || letter is '/' or '\\' or ':' ? ' ' : letter)).Trim(' ', '.');
        if (stem.Length == 0) stem = Strings.Scene;
        string directory = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        string unique = stem;
        for (int number = 2; Path.Exists(Path.Combine(directory, unique)) || project.Items.OfType<Scene>().Any(scene => scene.Name.Value == unique); number++)
            unique = $"{stem} {number}";
        return (unique, UriHelper.CreateFromPath(Path.Combine(directory, unique, $"{unique}.{EditorConstants.SceneFileExtension}")));
    }

    // Whether another scene of the project shows it.
    public static bool IsShownElsewhere(Project project, Scene scene)
        => project.Items.OfType<Scene>().Any(other => other != scene && Shows(other, scene));

    private static bool Shows(Scene scene, Scene shown)
        => ChildObjects.Walk(scene.Children, static obj => obj is Scene).OfType<CoreObject>().SelectMany(static obj => obj.Properties)
            .OfType<IExpressionProperty<Scene?>>().Any(property => property.Expression is IReferenceExpression reference && reference.ObjectId == shown.Id.Value);
}
