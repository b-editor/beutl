using Avalonia.Controls;

using Beutl.Animation.Easings;
using Beutl.Language;

namespace Beutl.Controls.PropertyEditors;

// The fields for the parameters of a spring, which every template of EasingEditor has below the curve.
internal sealed class SpringParametersPanel : StackPanel
{
    private readonly (NumberEditor<float> Editor, string Parameter)[] _fields =
    [
        (CreateEditor("PART_SpringMassEditor", GraphicsStrings.SpringEasing_Mass, 0.1f), nameof(SpringEasing.Mass)),
        (CreateEditor("PART_SpringStiffnessEditor", GraphicsStrings.SpringEasing_Stiffness, 1f), nameof(SpringEasing.Stiffness)),
        (CreateEditor("PART_SpringDampingEditor", GraphicsStrings.SpringEasing_Damping, 0.1f), nameof(SpringEasing.Damping)),
        (CreateEditor("PART_SpringInitialVelocityEditor", GraphicsStrings.SpringEasing_InitialVelocity, 0.1f), nameof(SpringEasing.InitialVelocity)),
    ];

    public SpringParametersPanel()
    {
        Children.AddRange(Editors);
    }

    public IEnumerable<NumberEditor<float>> Editors => _fields.Select(item => item.Editor);

    protected override Type StyleKeyOverride => typeof(StackPanel);

    public string? ParameterOf(object? editor)
        => Array.Find(_fields, item => ReferenceEquals(item.Editor, editor)).Parameter;

    public void Show(SpringEasing spring)
    {
        foreach ((NumberEditor<float> editor, string parameter) in _fields)
        {
            if (spring.TryGetParameter(parameter, out float value)) editor.Value = value;
        }
    }

    private static NumberEditor<float> CreateEditor(string name, string header, float smallChange)
        => new() { Name = name, Header = header, SmallChange = smallChange, ConfirmPreviewedValue = true };
}
