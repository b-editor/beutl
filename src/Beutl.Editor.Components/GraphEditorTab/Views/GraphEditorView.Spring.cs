using Beutl.Animation.Easings;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

public partial class GraphEditorView
{
    internal KeyFrameSpringFlyout? SpringFlyout { get; private set; }

    internal void ShowSpringFlyout()
    {
        if (SpringFlyout?.IsOpen == true)
            return;
        if (DataContext is not GraphEditorViewModel { CanEdit.Value: true, SelectedView.Value: { } channel } model)
            return;
        var springs = channel
            .KeyFrames.Where(x => x.IsSelected.Value)
            .Select(x => x.Model.Easing.Value)
            .OfType<SpringEasing>()
            .Distinct()
            .ToArray();
        if (springs.Length == 0)
            return;
        var originals = springs.ToDictionary(
            spring => spring,
            spring => new KeyFrameSpringValues(spring.Mass, spring.Stiffness, spring.Damping, spring.InitialVelocity)
        );
        var first = originals[springs[0]];
        var flyout = new KeyFrameSpringFlyout(first);
        EditSession? session = null;
        bool opening = false;
        bool finished = false;
        var initialValues = flyout.Values;
        var subscriptions = new CompositeDisposable();
        SpringFlyout = flyout;
        flyout.ValuesChanged += (_, values) =>
        {
            if (finished)
                return;
            if (DataContext != model || model.SelectedView.Value != channel)
            {
                flyout.Hide();
                return;
            }
            if (session is null)
            {
                opening = true;
                try
                {
                    model.HistoryManager.FlushPendingMutations();
                    // Edits the flush ran may have closed the flyout or changed the graph under it.
                    if (
                        !finished
                        && DataContext == model
                        && model.SelectedView.Value == channel
                        && !model.HistoryManager.IsEditing
                    )
                        session = model.HistoryManager.BeginEdit(CommandNames.EditKeyFrame);
                }
                finally
                {
                    opening = false;
                }
                if (finished)
                {
                    // Nothing would end a session opened after the flyout closed.
                    session?.Cancel();
                    session = null;
                    return;
                }
                // Another gesture holds history, or the graph changed, so this one cannot preview.
                if (session is null)
                {
                    flyout.Hide();
                    return;
                }
            }
            InvalidateGraphPreview(model);
            using (session.Enter())
            {
                if (springs.Length == 1 && values == initialValues)
                    Restore();
                else
                    Apply(values);
            }
            model.RefreshVerticalRange();
            UpdateSelectionAdorner();
        };
        flyout.Closed += (_, _) => Finish();
        HideOnGraphChange(flyout, model, channel, includeEdits: false, ownMutation: () => opening)
            .DisposeWith(subscriptions);
        try
        {
            flyout.ShowAt(SpringButton);
        }
        catch
        {
            Finish();
            throw;
        }

        void Apply(KeyFrameSpringValues values)
        {
            if (!SpringEasing.IsValid(values.Mass, values.Stiffness, values.Damping, values.InitialVelocity))
                return;
            foreach (var spring in springs)
            {
                if (flyout.HasMassEdit)
                    spring.Mass = values.Mass;
                if (flyout.HasStiffnessEdit)
                    spring.Stiffness = values.Stiffness;
                if (flyout.HasDampingEdit)
                    spring.Damping = values.Damping;
                if (flyout.HasInitialVelocityEdit)
                    spring.InitialVelocity = values.InitialVelocity;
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

        static KeyFrameSpringValues Snapshot(SpringEasing spring) =>
            new(spring.Mass, spring.Stiffness, spring.Damping, spring.InitialVelocity);

        void Finish()
        {
            if (finished)
                return;
            finished = true;
            subscriptions.Dispose();
            try
            {
                if (session is { IsOpen: true })
                {
                    // Disposing cancels the session unless a confirmed change completed it.
                    using (session)
                    {
                        InvalidateGraphPreview(model);
                        bool changed = originals.Any(pair => Snapshot(pair.Key) != pair.Value);
                        if (
                            changed
                            && flyout.IsConfirmed
                            && DataContext == model
                            && model.SelectedView.Value == channel
                        )
                        {
                            using (session.Enter())
                                Apply(flyout.Values);
                            session.Complete();
                        }
                    }
                }
            }
            finally
            {
                if (SpringFlyout == flyout)
                    SpringFlyout = null;
                if (DataContext == model)
                {
                    model.RefreshVerticalRange();
                    UpdateSelectionAdorner();
                    if (flyout.IsConfirmed)
                        Focus();
                }
            }
        }
    }
}
