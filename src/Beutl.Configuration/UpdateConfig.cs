using System.ComponentModel;

namespace Beutl.Configuration;

public enum ExtensionUpdateMode
{
    NotifyOnly,
    WithAppUpdate,
    Always,
}

// How the user likes to receive updates; a user can still split it per environment.
[SyncScope(SettingSyncScope.Shared)]
public sealed partial class UpdateConfig : ConfigurationBase
{
    public UpdateConfig()
    {
        ScanProperties<UpdateConfig>();
    }

    // Whether an update found at startup downloads in the background without being asked. Installing it still waits
    // for the user.
    public IProperty<bool> AutoDownload { get; } = Property.CreateValue(true);

    public IProperty<ExtensionUpdateMode> ExtensionUpdates { get; } = Property.CreateValue(ExtensionUpdateMode.Always);

    public bool ShouldUpdateExtensions(bool appUpdate)
        => ExtensionUpdates.Value == ExtensionUpdateMode.Always
           || (appUpdate && ExtensionUpdates.Value == ExtensionUpdateMode.WithAppUpdate);

    protected override void OnPropertyChanged(PropertyChangedEventArgs args)
    {
        base.OnPropertyChanged(args);
        if (args.PropertyName is not (nameof(Id) or nameof(Name)))
        {
            OnChanged();
        }
    }
}
