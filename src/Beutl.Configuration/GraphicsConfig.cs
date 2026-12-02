using System.ComponentModel;

namespace Beutl.Configuration;

// The GPU is this machine's.
[SyncScope(SettingSyncScope.PerEnvironment)]
public sealed partial class GraphicsConfig : ConfigurationBase
{
    public GraphicsConfig()
    {
        ScanProperties<GraphicsConfig>();
    }

    // Chosen from the machine's own GPUs, so only that machine sets it.
    [SyncScope(SettingSyncScope.PerEnvironment, OwnEnvironmentOnly = true)]
    public IProperty<string?> SelectedGpuName { get; } = Property.CreateValue<string?>(null);

    // Read once at startup, so a change has to reach settings.json before Beutl next starts.
    protected override void OnPropertyChanged(PropertyChangedEventArgs args)
    {
        base.OnPropertyChanged(args);
        if (args.PropertyName is not (nameof(Id) or nameof(Name)))
        {
            OnChanged();
        }
    }
}
