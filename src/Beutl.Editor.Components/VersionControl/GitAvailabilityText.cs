using Beutl.Editor.VersionControl;

namespace Beutl.Editor.Components.VersionControl;

// What the version control tab and the clone dialog say when Git cannot be used, and where they send the user.
internal static class GitAvailabilityText
{
    public static readonly Uri DownloadsUri = new("https://git-scm.com/downloads");

    public static string Unavailable(GitAvailability availability)
    {
        string stateMessage = availability.State switch
        {
            GitAvailabilityState.VersionTooOld => string.Format(
                CultureInfo.CurrentCulture,
                Strings.VersionControl_GitTooOldFormat,
                availability.Version?.ToString() ?? "—"),
            _ => Strings.VersionControl_GitNotInstalled,
        };
        string installMessage = OperatingSystem.IsWindows()
            ? Strings.VersionControl_InstallGitWindows
            : OperatingSystem.IsMacOS()
                ? Strings.VersionControl_InstallGitMacOS
                : Strings.VersionControl_InstallGitLinux;
        return $"{stateMessage}\n\n{installMessage}";
    }
}
