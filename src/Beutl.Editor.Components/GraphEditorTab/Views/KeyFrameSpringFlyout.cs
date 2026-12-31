using Avalonia.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Language;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

internal readonly record struct KeyFrameSpringValues(
    float Mass, float Stiffness, float Damping, float InitialVelocity);

internal sealed class KeyFrameSpringFlyout : KeyFrameEditFlyout<KeyFrameSpringValues>
{
    private readonly NumberSliderEditor<double> _mass;
    private readonly NumberSliderEditor<double> _stiffness;
    private readonly NumberSliderEditor<double> _damping;
    private readonly NumberSliderEditor<double> _initialVelocity;
    private readonly KeyFrameSpringValues _initialValues;
    private bool _massEdited;
    private bool _stiffnessEdited;
    private bool _dampingEdited;
    private bool _initialVelocityEdited;

    public KeyFrameSpringFlyout(KeyFrameSpringValues values) : base(Strings.GraphSpring, 320)
    {
        _initialValues = values;
        _mass = CreateNumber("Mass", GraphicsStrings.SpringEasing_Mass, values.Mass, 0.001f, 1e9f, 0.1);
        _stiffness = CreateNumber("Stiffness", GraphicsStrings.SpringEasing_Stiffness, values.Stiffness, 0.001f, 1e9f);
        _damping = CreateNumber("Damping", GraphicsStrings.SpringEasing_Damping, values.Damping, 0, 1e9f, 0.1);
        _initialVelocity = CreateNumber(
            "InitialVelocity", GraphicsStrings.SpringEasing_InitialVelocity, values.InitialVelocity, -1e9f, 1e9f, 0.1);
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
        _massEdited ? (float)_mass.Value : _initialValues.Mass,
        _stiffnessEdited ? (float)_stiffness.Value : _initialValues.Stiffness,
        _dampingEdited ? (float)_damping.Value : _initialValues.Damping,
        _initialVelocityEdited ? (float)_initialVelocity.Value : _initialValues.InitialVelocity);

    // As in the property panel, two fields share a row where their names have the room.
    protected override Panel CreateFields()
    {
        var fields = new PropertyFieldsPanel();
        foreach (NumberSliderEditor<double> field in new[] { _mass, _stiffness, _damping, _initialVelocity })
        {
            PropertyFieldsPanel.SetSharedRow(field, new SharedRowField(field.Header, ValueWidth: 40));
            fields.Children.Add(field);
        }

        return fields;
    }

    private void OnFieldChanged(ref bool edited)
    {
        if (!IsOpen) return;
        edited = true;
        RaiseValuesChanged();
    }
}
