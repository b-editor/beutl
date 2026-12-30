namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

internal enum FileConflictAnswer
{
    KeepBoth,
    Replace,
    Skip,
}

// A file that comes to a folder that has one of the same name. Remaining is how many more of them there are.
internal readonly record struct FileConflict(string Name, bool CanReplace, int Remaining);

internal readonly record struct FileConflictChoice(FileConflictAnswer Answer, bool ForRest = false);
