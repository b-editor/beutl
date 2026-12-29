internal static class BuildOutputCleaner
{
    public static void Clean(string rootDirectory)
    {
        var root = new DirectoryInfo(rootDirectory);
        if (root.Exists && !root.Attributes.HasFlag(FileAttributes.ReparsePoint))
            CleanChildren(root);
    }

    private static void CleanChildren(DirectoryInfo parent)
    {
        foreach (DirectoryInfo child in parent.EnumerateDirectories())
        {
            if (child.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || child.Name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                continue;

            if (child.Name.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || child.Name.Equals("obj", StringComparison.OrdinalIgnoreCase))
            {
                DeleteOutput(child);
            }
            else
            {
                CleanChildren(child);
            }
        }
    }

    private static void DeleteOutput(DirectoryInfo output)
    {
        // Match Nuke's read-only file handling without changing files through links.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
        };
        foreach (FileInfo file in output.EnumerateFiles("*", options))
        {
            if (file.IsReadOnly)
                file.IsReadOnly = false;
        }

        output.Delete(recursive: true);
    }
}
