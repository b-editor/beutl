# Software an extension installs

An extension that needs a program or a library too large to ship in its package can have Beutl install it. Users then find it under **Settings > Additional Components**, beside FFmpeg and the other software Beutl installs itself, where they install, update and uninstall it. The title bar shows its progress, and why it failed.

Derive from `RuntimeComponentExtension` (in `Beutl.Extensibility`) and describe the software with a `RuntimeComponent` (in `Beutl.Core`, namespace `Beutl.RuntimeComponents`):

```csharp
using System.Security.Cryptography;
using Beutl;
using Beutl.Extensibility;
using Beutl.RuntimeComponents;

[Export]
public sealed class WaveToolExtension : RuntimeComponentExtension
{
    // The settings show it beside the software, as what needs it.
    public override string DisplayName => "Wave Tools";

    public override RuntimeComponent GetComponent() => new WaveTool();
}

internal sealed class WaveTool : RuntimeComponent
{
    private const string Version = "1.4.0";

    private static string Folder => Path.Combine(BeutlEnvironment.GetExtensionDirectoryPath("Vendor.WaveTools"), "wavetool");

    public override string Id => "vendor.wavetool";

    public override string DisplayName => "wavetool";

    public override RuntimeComponentFailure? FindObstacle()
        => OperatingSystem.IsWindows()
            ? null
            : new RuntimeComponentFailure(RuntimeComponentFailureKind.Unsupported, "There is no wavetool for this system.");

    public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
        => Task.FromResult(File.Exists(Path.Combine(Folder, "wavetool.exe")) ? new RuntimeComponentInfo(Version, Folder) : null);

    public override async Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
    {
        string work = context.CreateWorkDirectory(Path.GetDirectoryName(Folder)!);
        string archive = Path.Combine(work, "wavetool.zip");
        await context.DownloadAsync(
            new RuntimeComponentDownload($"https://example.com/wavetool/{Version}/wavetool.zip")
            {
                Checksum = RuntimeComponentChecksum.FromHex(HashAlgorithmName.SHA256, "<the checksum of the archive>"),
            },
            archive, cancellationToken);
        string files = Path.Combine(work, "files");
        await context.ExtractAsync(archive, files, cancellationToken);
        await context.MoveIntoPlaceAsync(files, Folder, cancellationToken);
    }

    public override Task UninstallAsync(CancellationToken cancellationToken)
        => RuntimeComponentFiles.DeleteDirectoryAsync(Folder, cancellationToken);
}
```

## Asking for it

One installer serves everything that needs the software, so ask that one and never call the methods of the component yourself. Take the `RuntimeComponentManager` from `IExtensionContext.Services` in `Load`, from the `GetService` of an editor context, or from `McpToolCall.Services` in a tool:

```csharp
RuntimeComponentInstaller installer = context.Services.GetRequiredService<RuntimeComponentManager>().Find("vendor.wavetool")!;
RuntimeComponentResult result = await installer.EnsureInstalledAsync(cancellationToken);
if (!result.IsInstalled)
    return McpToolResult.Error(result.Failure!.Message);
```

- `EnsureInstalledAsync` installs the software if it is not there, and waits. A failure is the result, not an exception. Canceling the token stops the wait; the installation goes on.
- `Start` does the same without waiting, for what can go on without the software for now. `Installed` is raised once it is there.
- `InstallAsync` is for a button of your own, which the user has clicked. It tries at once, also after a failure.
- After a failure, `EnsureInstalledAsync` and `Start` answer with the same failure for five minutes instead of trying again. Once the user has canceled the installation or uninstalled the software, they answer `Declined` until the user installs it or Beutl starts again. Software that is installed `AtStartup` stays away after a restart, too, once the user has uninstalled it, and `Never` always leaves it to them. After an update that failed or was canceled, the version before is used.
- `Status` and `StatusChanged` say what is under way. The events are raised on threads of the pool.

## When it is installed

`AutoInstall` says when Beutl installs it without being asked:

| Value | Installed |
| --- | --- |
| `WhenNeeded` (default) | When something calls `EnsureInstalledAsync` or `Start` |
| `AtStartup` | When Beutl starts or loads the extension, unless the user has uninstalled it |
| `Never` | Only when the user installs it |

Prefer `WhenNeeded`. `AtStartup` downloads it for everyone who has the extension, whether or not they use it.

If frames that are already drawn, or files that are already open, can look different once it is installed, override `Refresh`: `Frames` has open editors draw again, and `Media` has them open their media again as well, as a decoder needs.

## What users see

- **The row in the settings** shows the name of the software, the `DisplayName` of the extension, the version and the size of the folder. Its menu offers what `FindInstalledAsync` returned allows: an origin other than `Beutl` cannot be uninstalled there, and `Bundled` has nothing to install.
- **Updates and the size of the download** come from `FindReleaseAsync`. Beutl calls it only while the settings show the row, so it may ask a server. Return `IsUpdate: true` to offer an update, which is installed with `InstallAsync` over what is there.
- **Failures** are said in the user's language where `RuntimeComponentException.Kind` names one Beutl knows. The message is shown for the kind `Other` and goes to agents and the log, so write it for a person. `DownloadAsync`, `ExtractAsync` and `MoveIntoPlaceAsync` throw with the right kind.
- **When the extension is uninstalled**, its software stays. The settings then list it as not used, with a button that deletes it. That works for a folder below the Beutl home that `RuntimeComponentInfo.Directory` named with the origin `Beutl`, and not for a sideloaded extension.

## Rules

- `Id` is saved and must be unique among all extensions, so begin it with the ID of your package. Registering a second component with the same `Id` throws.
- `FindInstalledAsync` is called whenever something needs the software, where that asks for it, which can be the UI thread. Look at the files and return a completed task; do not start a program or ask a server there if you can help it. When it throws, the software counts as not installed.
- Install below `BeutlEnvironment.GetExtensionDirectoryPath` with the ID of your package, not in a folder of your own directly in the Beutl home.
- Prepare everything in the folder of `CreateWorkDirectory` and end with `MoveIntoPlaceAsync`. An installation that fails or is canceled then leaves nothing behind, and what was there before stays. On Windows, a file that is held open keeps its folder from being replaced or removed, which fails with the kind `InUse`. A program that runs from the folder does not: it goes on with the old files, which are deleted later.
- Give a checksum whenever the publisher has one. Without it, only the connection vouches for the file, and a download that breaks off starts again from the beginning. With it, `DownloadAsync` goes on from there, if the server knows range requests.
- The other methods run on threads of the pool, not on the UI thread.
- The installed MCP server loads the `RuntimeComponentExtension`s of packages that offer [MCP tools](mcp-tools.md), so a tool can ask for its software there too. It installs nothing at its start, whatever `AutoInstall` says.
