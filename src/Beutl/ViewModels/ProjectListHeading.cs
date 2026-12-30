using Beutl.Editor.Components.OutputTab;
using Beutl.RemoteControl;
using Beutl.Services.ProjectSync;
using FluentIcons.Common;

namespace Beutl.ViewModels;

// Stands above the projects of one place in a list with those of several: a computer, or the cloud. Computer is null for this
// one and for the cloud.
internal sealed record ProjectListHeading(RemotePublicKey? Computer, string Name, bool IsOnline, string? Detail, bool IsCloud = false)
{
    public static ProjectListHeading Own { get; } = new(null, ExportStrings.ThisComputer, IsOnline: false, Detail: null);

    // The hosted repositories that have no copy here.
    public static ProjectListHeading Cloud { get; } = new(null, Strings.HostedGit_CloudProject, IsOnline: false, Detail: null, IsCloud: true);

    public Icon Icon => IsCloud ? Icon.Cloud : Icon.Desktop;

    // Whether both stand for the same place, whatever they say about it.
    public bool IsSamePlace(ProjectListHeading other) => IsCloud == other.IsCloud && Equals(Computer, other.Computer);

    public static ProjectListHeading Of(OtherComputer computer) => new(
        computer.Key, computer.Name, computer.IsOnline,
        computer.IsOnline ? null
            : computer.LastConnectedAt is { } at ? string.Format(SettingsStrings.OtherComputers_LastConnected, ExportFormat.Moment(at)) : SettingsStrings.OtherComputers_Offline);
}
