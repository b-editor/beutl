using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Beutl.Controls.PropertyEditors;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

internal readonly record struct KeyFrameVelocityValues(
    double IncomingSpeed, double IncomingInfluence, double OutgoingSpeed, double OutgoingInfluence);

// What comes into the keyframe is on the left, and what goes out on the right.
internal sealed class KeyFrameVelocityFlyout : KeyFrameEditFlyout<KeyFrameVelocityValues>
{
    private readonly NumberSliderEditor<double> _incomingSpeed;
    private readonly NumberSliderEditor<double> _incomingInfluence;
    private readonly NumberSliderEditor<double> _outgoingSpeed;
    private readonly NumberSliderEditor<double> _outgoingInfluence;

    public KeyFrameVelocityFlyout(KeyFrameVelocityValues values, bool hasIncoming, bool hasOutgoing)
        : base(Strings.GraphVelocityTitle, 360)
    {
        _incomingSpeed = CreateNumber("IncomingSpeed", Strings.GraphIncoming, values.IncomingSpeed, -1e12, 1e12);
        _outgoingSpeed = CreateNumber("OutgoingSpeed", Strings.GraphOutgoing, values.OutgoingSpeed, -1e12, 1e12);
        _incomingInfluence = CreateInfluence("IncomingInfluence", Strings.GraphIncoming, values.IncomingInfluence);
        _outgoingInfluence = CreateInfluence("OutgoingInfluence", Strings.GraphOutgoing, values.OutgoingInfluence);
        _incomingSpeed.IsEnabled = _incomingInfluence.IsEnabled = hasIncoming;
        _outgoingSpeed.IsEnabled = _outgoingInfluence.IsEnabled = hasOutgoing;
        foreach (NumberSliderEditor<double> number in new[] { _incomingSpeed, _incomingInfluence, _outgoingSpeed, _outgoingInfluence })
        {
            number.ValueChanged += (_, _) =>
            {
                if (IsOpen) RaiseValuesChanged();
            };
        }
    }

    public override KeyFrameVelocityValues Values => new(
        _incomingSpeed.Value, _incomingInfluence.Value / 100, _outgoingSpeed.Value, _outgoingInfluence.Value / 100);

    // Always side by side, as the sides tell what the fields are for.
    protected override Panel CreateFields() => new UniformGrid
    {
        Columns = 2,
        ColumnSpacing = 8,
        RowSpacing = 8,
        Children = { _incomingSpeed, _outgoingSpeed, _incomingInfluence, _outgoingInfluence },
    };

    // Both have the same name, which the side they are on tells apart.
    private static NumberSliderEditor<double> CreateInfluence(string name, string side, double influence)
    {
        NumberSliderEditor<double> number = CreateNumber(name, Strings.GraphInfluence, influence * 100, 0.1, 99.9);
        number.UnitSymbol = "%";
        AutomationProperties.SetName(number, $"{side} / {Strings.GraphInfluence}");
        return number;
    }
}
