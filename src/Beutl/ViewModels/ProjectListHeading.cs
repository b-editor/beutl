using Beutl.Editor.Components.OutputTab;
using Beutl.RemoteControl;
using Beutl.Services.ProjectSync;

namespace Beutl.ViewModels;

// Stands above the projects of a computer in a list with those of several. Computer is null for this one.
internal sealed record ProjectListHeading(RemotePublicKey? Computer, string Name, bool IsOnline, string? Detail)
{
    public static ProjectListHeading Own { get; } = new(null, ExportStrings.ThisComputer, IsOnline: false, Detail: null);

    public static ProjectListHeading Of(OtherComputer computer) => new(
        computer.Key, computer.Name, computer.IsOnline,
        computer.IsOnline ? null
            : computer.LastConnectedAt is { } at ? string.Format(SettingsStrings.OtherComputers_LastConnected, ExportFormat.Moment(at)) : SettingsStrings.OtherComputers_Offline);
}
