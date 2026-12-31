namespace Beutl.Matting;

// The folders of a project in which what took long to make for it is kept. Git leaves .beutl out, and so do the versions of the project.
internal static class ProjectCache
{
    // A project can come from anyone. Links in it must not have files written outside of it, so there is none for one with links.
    public static string? GetFolder(string? project, string name)
    {
        if (project == null)
            return null;

        string own = Path.Combine(project, ".beutl");
        string folder = Path.Combine(own, name);
        return new DirectoryInfo(own).LinkTarget == null && new DirectoryInfo(folder).LinkTarget == null ? folder : null;
    }
}
