namespace Beutl.Services;

// What Beutl is started with besides beutl:// links: the project files to show (#5308). An option, which starts with a dash,
// is not a file, and neither is a link that Beutl does not know.
internal static class LaunchArguments
{
    public static bool IsProjectFile(string argument)
        => !string.IsNullOrWhiteSpace(argument)
           && !argument.StartsWith('-')
           && !argument.StartsWith("beutl:", StringComparison.OrdinalIgnoreCase);

    // The arguments with the project files as full paths. A relative path is relative to the working directory of the process
    // that was started, and a running process that is asked to show the file has another one.
    public static string[] Resolve(IEnumerable<string> arguments)
        => [.. arguments.Select(static argument => IsProjectFile(argument) ? ToFullPath(argument) : argument)];

    public static string[] GetProjectFiles(IEnumerable<string> arguments)
        => [.. arguments.Where(IsProjectFile).Select(ToFullPath)];

    // A path that cannot be made full is left as it is, and opening it tells the user that the file does not exist.
    private static string ToFullPath(string file)
    {
        try
        {
            return Path.GetFullPath(file);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return file;
        }
    }
}
