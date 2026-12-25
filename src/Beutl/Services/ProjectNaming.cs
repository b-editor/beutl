using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.ViewModels.Dialogs;

namespace Beutl.Services;

// Names a project after what the user asked an agent for.
internal static class ProjectNaming
{
    // A scene's path has the project's name three times, and Windows takes no more than 260 characters.
    private const int MaxLength = 40;

    private static readonly char[] s_sentenceEnds = ['。', '！', '？', '!', '?'];

    // The first sentence of text as a name that nothing in location has yet, or the next free "Project1" when text says
    // nothing. Asks the disk (NewDocumentValidation.AskDiskAsync).
    public static string FindFree(string location, string text, CancellationToken cancellationToken)
    {
        if (FromText(text) is not { } name)
            return NewDocumentValidation.UniqueName(location, "Project", Path.Exists, cancellationToken);

        string free = name;
        for (int n = 2; Path.Exists(Path.Combine(location, free)); n++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            free = $"{name} {n}";
        }
        return free;
    }

    internal static string? FromText(string text)
    {
        if (AgentThreadTitleGenerator.MakeTitle(text) is not { } title)
            return null;

        int end = title.IndexOfAny(s_sentenceEnds);
        int period = title.IndexOf(". ", StringComparison.Ordinal);
        if (period >= 0 && (end < 0 || period < end))
            end = period;
        if (end > 0)
            title = title[..end];

        int[] characters = StringInfo.ParseCombiningCharacters(title);
        if (characters.Length > MaxLength)
        {
            title = title[..characters[MaxLength]];
            // Not in the middle of a word, where words have spaces between them.
            if (title.LastIndexOf(' ') is > MaxLength / 2 and var space)
                title = title[..space];
        }

        string name = SharedMediaFolderNaming.SanitizeName(title.TrimEnd('…').Trim());
        return PortableFileName.IsWindowsReservedName(name) ? $"_{name}" : name;
    }
}
