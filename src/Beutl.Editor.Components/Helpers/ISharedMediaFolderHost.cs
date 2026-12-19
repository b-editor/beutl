using Beutl.Api;
using Beutl.Serialization;

namespace Beutl.Editor.Components.Helpers;

// The result of cloning an absent shared media folder from its remote into this computer's folder.
internal abstract record SharedMediaCloneResult
{
    private SharedMediaCloneResult()
    {
    }

    public sealed record Cloned(string Location) : SharedMediaCloneResult;

    public sealed record SignInRequired : SharedMediaCloneResult;

    public sealed record Failed(string Reason) : SharedMediaCloneResult;
}

// The shared media folders of this computer, for editor components that register or place a folder without depending
// on the app's service.
internal interface ISharedMediaFolderHost
{
    SharedMediaFolders Current { get; }

    string Add(string folderPath);

    void SetLocation(string name, string folderPath);

    Task<SharedMediaCloneResult> CloneAsync(
        string name, string remote, BeutlApiApplication? api, CancellationToken cancellationToken);
}
