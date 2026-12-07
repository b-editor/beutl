namespace Beutl.Editor.VersionControl;

internal static class GitRefName
{
    // The branch name a person sees in messages: origin branches drop the remote prefix, local
    // branches drop refs/heads, and anything else is shown in full.
    internal static string GetShortName(string refName)
    {
        const string Origin = "refs/remotes/origin/";
        if (refName.StartsWith(Origin, StringComparison.Ordinal))
        {
            return refName[Origin.Length..];
        }

        const string Local = "refs/heads/";
        return refName.StartsWith(Local, StringComparison.Ordinal)
            ? refName[Local.Length..]
            : refName;
    }
}
