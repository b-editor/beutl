using System.ComponentModel;
using System.Text.Json.Nodes;

namespace Beutl.Media.Encoding;

public abstract partial class MediaEncoderSettings : CoreObject
{
    protected MediaEncoderSettings()
    {
        ScanProperties<MediaEncoderSettings>();
    }

    [Obsolete]
    public IProperty<JsonNode?> CodecOptions { get; } = Property.CreateValue<JsonNode?>(null);

    /// <summary>
    /// Whether the encoder takes notice of <paramref name="property"/> while the other settings are as they are now. The export
    /// panel leaves out those that it does not.
    /// </summary>
    public virtual bool IsUsed(IProperty property) => true;

    // A setting raises PropertyChanged under its name.
    internal override void OnPropertyValueChanged(IProperty property)
    {
        if (!IsOwnField(property))
            OnPropertyChanged(new PropertyChangedEventArgs(property.Name));
    }
}
