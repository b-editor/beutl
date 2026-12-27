using Beutl.Animation.Easings;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

public partial class GraphEditorView
{
    internal KeyFrameSpringFlyout? SpringFlyout { get; private set; }

    internal void ShowSpringFlyout()
    {
        if (SpringFlyout?.IsOpen == true) return;
        if (DataContext is not GraphEditorViewModel { CanEdit.Value: true, SelectedView.Value: { } channel } model) return;
        var springs = channel.KeyFrames
            .Where(x => x.IsSelected.Value)
            .Select(x => x.Model.Easing.Value)
            .OfType<SpringEasing>()
            .Distinct()
            .ToArray();
        if (springs.Length == 0) return;
        var originals = springs.ToDictionary(
            spring => spring,
            spring => new KeyFrameSpringValues(spring.Mass, spring.Stiffness, spring.Damping, spring.InitialVelocity));
        var first = originals[springs[0]];
        var flyout = new KeyFrameSpringFlyout(first);
        var initialValues = flyout.Values;
        SpringFlyout = flyout;
        ShowEditFlyout(
            flyout, SpringButton, model, channel,
            isUnedited: values => springs.Length == 1 && values == initialValues,
            Apply, Restore,
            isChanged: () => originals.Any(pair => Snapshot(pair.Key) != pair.Value),
            closed: () =>
            {
                if (SpringFlyout == flyout) SpringFlyout = null;
            });

        void Apply(KeyFrameSpringValues values)
        {
            if (!SpringEasing.IsValid(values.Mass, values.Stiffness, values.Damping, values.InitialVelocity)) return;
            foreach (var spring in springs)
            {
                if (flyout.HasMassEdit) spring.Mass = values.Mass;
                if (flyout.HasStiffnessEdit) spring.Stiffness = values.Stiffness;
                if (flyout.HasDampingEdit) spring.Damping = values.Damping;
                if (flyout.HasInitialVelocityEdit) spring.InitialVelocity = values.InitialVelocity;
            }
        }

        void Restore()
        {
            foreach (var (spring, values) in originals)
            {
                spring.Mass = values.Mass;
                spring.Stiffness = values.Stiffness;
                spring.Damping = values.Damping;
                spring.InitialVelocity = values.InitialVelocity;
            }
        }

        static KeyFrameSpringValues Snapshot(SpringEasing spring)
            => new(spring.Mass, spring.Stiffness, spring.Damping, spring.InitialVelocity);
    }
}
