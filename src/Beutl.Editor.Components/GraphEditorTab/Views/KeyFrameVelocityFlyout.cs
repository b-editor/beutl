using Avalonia.Controls;
using Avalonia.Media;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

internal readonly record struct KeyFrameVelocityValues(
    double IncomingSpeed, double IncomingInfluence, double OutgoingSpeed, double OutgoingInfluence);

internal sealed class KeyFrameVelocityFlyout : KeyFrameEditFlyout<KeyFrameVelocityValues>
{
    private readonly NumericUpDown _incomingSpeed;
    private readonly NumericUpDown _incomingInfluence;
    private readonly NumericUpDown _outgoingSpeed;
    private readonly NumericUpDown _outgoingInfluence;

    public KeyFrameVelocityFlyout(KeyFrameVelocityValues values, bool hasIncoming, bool hasOutgoing)
        : base(Strings.GraphVelocityTitle)
    {
        _incomingSpeed = Number("IncomingSpeed", Strings.GraphIncoming, values.IncomingSpeed, -1e12, 1e12);
        _outgoingSpeed = Number("OutgoingSpeed", Strings.GraphOutgoing, values.OutgoingSpeed, -1e12, 1e12);
        _incomingInfluence = Number("IncomingInfluence", $"{Strings.GraphIncoming} / {Strings.GraphInfluence}", values.IncomingInfluence * 100, 0.1, 99.9);
        _outgoingInfluence = Number("OutgoingInfluence", $"{Strings.GraphOutgoing} / {Strings.GraphInfluence}", values.OutgoingInfluence * 100, 0.1, 99.9);
        SetColumns(
            Column(Strings.GraphIncoming, _incomingSpeed, _incomingInfluence, hasIncoming),
            Column(Strings.GraphOutgoing, _outgoingSpeed, _outgoingInfluence, hasOutgoing));
        foreach (var number in new[] { _incomingSpeed, _incomingInfluence, _outgoingSpeed, _outgoingInfluence })
            number.ValueChanged += (_, _) =>
            {
                if (IsOpen) RaiseValuesChanged();
            };
    }

    public override KeyFrameVelocityValues Values => new(
        (double)(_incomingSpeed.Value ?? 0), (double)(_incomingInfluence.Value ?? 33.333m) / 100,
        (double)(_outgoingSpeed.Value ?? 0), (double)(_outgoingInfluence.Value ?? 33.333m) / 100);

    private static StackPanel Column(string label, NumericUpDown speed, NumericUpDown influence, bool enabled) => new()
    {
        Spacing = 6,
        IsEnabled = enabled,
        Children =
        {
            new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, speed,
            new TextBlock { Text = Strings.GraphInfluence, TextWrapping = TextWrapping.Wrap }, influence
        }
    };

    private static NumericUpDown Number(string name, string label, double value, double min, double max)
        => CreateNumber(name, label, (decimal)Math.Clamp(value, min, max), (decimal)min, (decimal)max, 1);
}
