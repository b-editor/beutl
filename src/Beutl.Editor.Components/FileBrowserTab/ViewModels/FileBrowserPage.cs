namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

/// <summary>What the file browser shows.</summary>
public enum FileBrowserPage
{
    /// <summary>The media of the project.</summary>
    Project,

    /// <summary>The favorites, the shared media folders and the locations of this device.</summary>
    Places,

    /// <summary>A folder of this device.</summary>
    Folder,

    /// <summary>A storage service.</summary>
    Storage,

    /// <summary>What collects the media of the project and moves unused files aside.</summary>
    ProjectAssets,
}

/// <summary>The order of the files.</summary>
public enum FileBrowserSort
{
    /// <summary>The files that came last are first.</summary>
    Added,

    Name,

    /// <summary>The largest files are first.</summary>
    Size,
}
