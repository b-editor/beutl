using Beutl.Serialization;

namespace Beutl.Editor.Components.Helpers;

// The shared media folders of this computer, for editor components that register or place a folder without depending
// on the app's service.
internal interface ISharedMediaFolderHost
{
    SharedMediaFolders Current { get; }

    string Add(string folderPath);

    void SetLocation(string name, string folderPath);
}
