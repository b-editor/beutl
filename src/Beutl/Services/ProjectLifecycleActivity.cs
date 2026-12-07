namespace Beutl.Services;

/// <summary>
/// Slow project work that replaces the editor area with a progress view, so the user never sees
/// an editor that looks usable but is waiting on it.
/// </summary>
internal enum ProjectLifecycleActivity
{
    None,

    /// <summary>A new project is being created and its first version recorded before it opens.</summary>
    CreatingProject,

    /// <summary>A project that is not loaded is being read from its file to become the active one.</summary>
    OpeningProject,

    /// <summary>A version-controlled project is saving and recording its version before it closes.</summary>
    ClosingProject,

    /// <summary>
    /// Version control is being enabled for the open project, which is saved and has its first version
    /// recorded while its editors are suspended.
    /// </summary>
    EnablingVersionControl,

    CommittingVersion,
    RestoringVersion,
    SwitchingBranch,
    ApplyingPull,

    /// <summary>The project is being reset to a rewritten remote branch and reopened.</summary>
    ResettingVersion,

    /// <summary>Unused LFS objects are being removed from the local store.</summary>
    PruningLfsFiles,

    /// <summary>History is being rewritten to remove unused LFS files and the rewritten refs pushed.</summary>
    PurgingLfsHistory,

    /// <summary>A project is closing to rename its folder or file on disk and reopening at the new path.</summary>
    RenamingProject,

    /// <summary>A scene is being renamed on disk and its project reopened.</summary>
    RenamingScene,
}
