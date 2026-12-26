using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Beutl.Editor.Components.AgentTab.Views;

// Calls attach with a control's DataContext as T while the control is in the visual tree and with null once it leaves,
// skipping a view model it already has.
internal static class AgentViewModelTracker
{
    public static void Track<T>(Control control, Action<T?> attach)
        where T : class
    {
        bool attached = false;
        T? current = null;
        control.AttachedToVisualTree += (_, _) =>
        {
            attached = true;
            Set(control.DataContext as T);
        };
        control.DetachedFromVisualTree += (_, _) =>
        {
            attached = false;
            Set(null);
        };
        control.DataContextChanged += (_, _) =>
        {
            if (attached)
                Set(control.DataContext as T);
        };

        void Set(T? viewModel)
        {
            if (ReferenceEquals(current, viewModel))
                return;
            current = viewModel;
            attach(viewModel);
        }
    }
}

// Calls changed each time a visual ancestor of visual is shown or hidden, until the result is disposed. Avalonia does
// not tell a control that it went out of sight when an ancestor hides.
internal static class AgentAncestorVisibility
{
    public static IDisposable Watch(Visual visual, Action changed)
    {
        var subscriptions = new CompositeDisposable();
        foreach (Visual ancestor in visual.GetVisualAncestors())
            subscriptions.Add(
                ancestor.GetPropertyChangedObservable(Visual.IsVisibleProperty).Subscribe(_ => changed())
            );
        return subscriptions;
    }
}
