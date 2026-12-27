using Avalonia.Controls;
using Avalonia.Media;
using Beutl.Language;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

internal readonly record struct KeyFrameSpringValues(
    float Mass, float Stiffness, float Damping, float InitialVelocity);

internal sealed class KeyFrameSpringFlyout : KeyFrameEditFlyout<KeyFrameSpringValues>
{
    private readonly NumericUpDown _mass;
    private readonly NumericUpDown _stiffness;
    private readonly NumericUpDown _damping;
    private readonly NumericUpDown _initialVelocity;
    private readonly KeyFrameSpringValues _initialValues;
    private bool _massEdited;
    private bool _stiffnessEdited;
    private bool _dampingEdited;
    private bool _initialVelocityEdited;

    public KeyFrameSpringFlyout(KeyFrameSpringValues values) : base(Strings.GraphSpring)
    {
        _initialValues = values;
        _mass = Number("Mass", GraphicsStrings.SpringEasing_Mass, values.Mass, 0.001f, 1e9f, 0.1m);
        _stiffness = Number("Stiffness", GraphicsStrings.SpringEasing_Stiffness, values.Stiffness, 0.001f, 1e9f, 1m);
        _damping = Number("Damping", GraphicsStrings.SpringEasing_Damping, values.Damping, 0f, 1e9f, 0.1m);
        _initialVelocity = Number("InitialVelocity", GraphicsStrings.SpringEasing_InitialVelocity, values.InitialVelocity, -1e9f, 1e9f, 0.1m);
        SetColumns(
            Column(
                GraphicsStrings.SpringEasing_Mass, _mass,
                GraphicsStrings.SpringEasing_Damping, _damping),
            Column(
                GraphicsStrings.SpringEasing_Stiffness, _stiffness,
                GraphicsStrings.SpringEasing_InitialVelocity, _initialVelocity));
        _mass.ValueChanged += (_, _) => OnFieldChanged(ref _massEdited);
        _stiffness.ValueChanged += (_, _) => OnFieldChanged(ref _stiffnessEdited);
        _damping.ValueChanged += (_, _) => OnFieldChanged(ref _dampingEdited);
        _initialVelocity.ValueChanged += (_, _) => OnFieldChanged(ref _initialVelocityEdited);
    }

    public bool HasMassEdit => _massEdited;

    public bool HasStiffnessEdit => _stiffnessEdited;

    public bool HasDampingEdit => _dampingEdited;

    public bool HasInitialVelocityEdit => _initialVelocityEdited;

    public override KeyFrameSpringValues Values => new(
        _massEdited && _mass.Value is { } mass ? (float)mass : _initialValues.Mass,
        _stiffnessEdited && _stiffness.Value is { } stiffness ? (float)stiffness : _initialValues.Stiffness,
        _dampingEdited && _damping.Value is { } damping ? (float)damping : _initialValues.Damping,
        _initialVelocityEdited && _initialVelocity.Value is { } initialVelocity ? (float)initialVelocity : _initialValues.InitialVelocity);

    private void OnFieldChanged(ref bool edited)
    {
        if (!IsOpen) return;
        edited = true;
        RaiseValuesChanged();
    }

    private static StackPanel Column(string firstLabel, NumericUpDown first, string secondLabel, NumericUpDown second) => new()
    {
        Spacing = 6,
        Children =
        {
            new TextBlock { Text = firstLabel, TextWrapping = TextWrapping.Wrap },
            first,
            new TextBlock { Text = secondLabel, TextWrapping = TextWrapping.Wrap },
            second
        }
    };

    private static NumericUpDown Number(string name, string label, float value, float min, float max, decimal increment)
        => CreateNumber(name, label, (decimal)Math.Clamp(value, min, max), (decimal)min, (decimal)max, increment);
}
