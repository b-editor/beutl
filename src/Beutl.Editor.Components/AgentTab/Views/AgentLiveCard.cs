using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.AgentTab.ViewModels;

namespace Beutl.Editor.Components.AgentTab.Views;

// A card bound to live objects of the Agent tab's scene. It is built each time it is shown, and built again after a watched
// object leaves or comes back, or once a target it never found can be found after the scene changes.
internal abstract class AgentLiveCard : Border
{
    private readonly List<IHierarchical> _watched = [];
    private readonly List<IDisposable> _retries = [];
    private bool _rebindPending;

    // Builds the card for the tab that shows it, releasing what it built before.
    protected abstract void Build(AgentTabViewModel? owner);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Build(FindOwner());
    }

    protected AgentTabViewModel? FindOwner() => FindOwner(this);

    // By the data context, which every host of a card passes down: the timeline and the background work flyout, which
    // the overlay layer draws outside the timeline.
    internal static AgentTabViewModel? FindOwner(Visual card) =>
        card.GetVisualAncestors()
            .OfType<Control>()
            .Select(control => control.DataContext)
            .OfType<AgentTabViewModel>()
            .FirstOrDefault();

    // attached watches for the object coming back, otherwise for it leaving.
    protected void Watch(IHierarchical item, bool attached)
    {
        if (attached)
            item.AttachedToHierarchy += OnHierarchyChanged;
        else
            item.DetachedFromHierarchy += OnHierarchyChanged;
        _watched.Add(item);
    }

    // After changes, builds the card again once canResolve finds the missing target. One search waits at a time, since
    // adding many elements at once reports each of them.
    protected void RetryOn(IObservable<System.Reactive.Unit> changes, Func<bool> canResolve)
    {
        int waiting = 0;
        _retries.Add(
            changes.Subscribe(_ =>
            {
                if (Interlocked.Exchange(ref waiting, 1) != 0)
                    return;
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        Interlocked.Exchange(ref waiting, 0);
                        if (this.IsAttachedToVisualTree() && canResolve())
                            ScheduleRebuild();
                    },
                    DispatcherPriority.Background
                );
            })
        );
    }

    protected void Unwatch()
    {
        foreach (IDisposable retry in _retries)
            retry.Dispose();
        _retries.Clear();
        foreach (IHierarchical item in _watched)
        {
            item.AttachedToHierarchy -= OnHierarchyChanged;
            item.DetachedFromHierarchy -= OnHierarchyChanged;
        }
        _watched.Clear();
    }

    // A removal or its undo can be part of a larger change, so the card is built again once it has finished.
    private void OnHierarchyChanged(object? sender, HierarchyAttachmentEventArgs e) => ScheduleRebuild();

    private void ScheduleRebuild()
    {
        if (_rebindPending)
            return;
        _rebindPending = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _rebindPending = false;
                if (this.IsAttachedToVisualTree())
                    Build(FindOwner());
            },
            DispatcherPriority.Background
        );
    }
}
