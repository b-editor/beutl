using Beutl.Engine;

namespace Beutl.Media;

internal static class ProjectFolder
{
    // The folder of the outermost file that item is saved in, which is the project's, or a scene's that is open on its own. What takes
    // long to make for the project is kept in it.
    public static string? Find(IHierarchical item)
    {
        string? folder = null;
        for (IHierarchical? current = item; current != null; current = current.HierarchicalParent)
        {
            if (current is CoreObject { Uri: { IsFile: true } uri })
                folder = Path.GetDirectoryName(uri.LocalPath);
        }

        return folder;
    }
}
