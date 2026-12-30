using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Xaml.Interactivity;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.TimelineTab.Views;

public sealed partial class ElementView
{
    private sealed class _SelectBehavior : Behavior<ElementView>
    {
        private enum ModifierSelection
        {
            Toggle,
            Extend,
            ExtendAdditive
        }

        private bool _pressedWithModifier;
        private bool _collapseOnRelease;
        private bool _plainClick;
        private ModifierSelection _modifierSelection;
        private Point _pressPosition;
        private Thickness _snapshot;

        protected override void OnAttached()
        {
            base.OnAttached();
            if (AssociatedObject == null) return;

            AssociatedObject.AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
            AssociatedObject.border.AddHandler(PointerPressedEvent, OnBorderPointerPressed);
            AssociatedObject.border.AddHandler(PointerMovedEvent, OnBorderPointerMoved);
            AssociatedObject.border.AddHandler(PointerReleasedEvent, OnBorderPointerReleased);
        }

        protected override void OnDetaching()
        {
            base.OnDetaching();
            if (AssociatedObject == null) return;

            AssociatedObject.RemoveHandler(PointerPressedEvent, OnPointerPressed);
            AssociatedObject.border.RemoveHandler(PointerPressedEvent, OnBorderPointerPressed);
            AssociatedObject.border.RemoveHandler(PointerMovedEvent, OnBorderPointerMoved);
            AssociatedObject.border.RemoveHandler(PointerReleasedEvent, OnBorderPointerReleased);
        }

        private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (AssociatedObject is not { } obj) return;

            if (!obj.textBox.IsFocused)
            {
                obj.Focus();
            }
        }

        private void Select(ElementView obj, TimelineTabViewModel timeline)
        {
            var selection = timeline.EditorContext.GetRequiredService<IEditorSelection>();
            // Clicking the selected clip again still tells the editor, which reopens a closed property tab on it.
            selection.Select(obj.ViewModel.Model, notifyIfSelected: true);
        }

        private bool IsSelected(ElementView obj, TimelineTabViewModel timeline)
        {
            var selection = timeline.EditorContext.GetRequiredService<IEditorSelection>();
            return selection.SelectedObject.Value == obj.ViewModel.Model
                || timeline.SelectedElements.Contains(obj.ViewModel);
        }

        private void OnBorderPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (TimelineHelper.IsTouchOrPen(e))
            {
                return;
            }

            if (AssociatedObject is { _timeline.ViewModel: { } timelineVm } obj)
            {
                if (timelineVm.IsRazorMode.Value && e.GetCurrentPoint(obj.border).Properties.IsLeftButtonPressed)
                {
                    SplitAtPointer(obj, timelineVm, e);
                    e.Handled = true;
                    return;
                }

                PointerPoint point = e.GetCurrentPoint(obj.border);
                if (point.Properties.IsLeftButtonPressed)
                {
                    // A release that was lost outside leaves nothing to toggle on the next press.
                    _pressedWithModifier = false;
                    _collapseOnRelease = false;
                    _plainClick = false;
                    bool onEditPoint = obj._resizeBehavior?.IsOnEditPoint(e) == true && !IsAmongSeveralSelected(obj.ViewModel);
                    bool changesLink = onEditPoint && timelineVm.IsEditPointLinked();
                    obj._isDoubleClickTaken = false;
                    // A transition does nothing for a sound, whose cut is the one that is moved alone.
                    if (e.ClickCount == 2 && !(changesLink && obj.ViewModel.HasOnlySounds()) && obj.HandleTransitionDoubleClick(e))
                    {
                        // The transition of a cut comes before what a second click does to its edit point.
                        obj._isDoubleClickTaken = true;
                    }
                    else if (onEditPoint && (e.ClickCount != 2 || changesLink))
                    {
                        // A click there chooses the edit point, and not the element.
                        timelineVm.FollowWithoutSelecting(obj.ViewModel.Model);
                    }
                    else if (e.ClickCount == 2)
                    {
                        if (obj.ViewModel is { IsEditable.Value: true })
                        {
                            obj.BeginRename();
                        }

                        obj._isDoubleClickTaken = true;
                    }
                    else
                    {
                        _pressPosition = e.GetPosition(obj.border);
                        Thickness margin = obj.ViewModel.Margin.Value;
                        Thickness borderMargin = obj.ViewModel.BorderMargin.Value;
                        _snapshot = new Thickness(borderMargin.Left, margin.Top, 0, 0);
                        if (e.KeyModifiers is KeyModifiers.None or KeyModifiers.Alt)
                        {
                            // A plain click on one of several selected clips keeps them selected while the pointer
                            // is down, so a drag moves the set; released without a drag, it selects that clip alone.
                            _plainClick = true;
                            _collapseOnRelease = e.KeyModifiers == KeyModifiers.None
                                && timelineVm.SelectedElements.Count > 1
                                && timelineVm.SelectedElements.Contains(obj.ViewModel);
                            Select(obj, timelineVm);
                        }
                        else
                        {
                            // Shift measures a range from the last plain click; Ctrl/Cmd adds or removes one clip.
                            KeyModifiers commandModifier = KeyGestureHelper.GetCommandModifier();
                            bool command = (e.KeyModifiers & commandModifier) == commandModifier;
                            _modifierSelection = e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                                ? (command ? ModifierSelection.ExtendAdditive : ModifierSelection.Extend)
                                : ModifierSelection.Toggle;
                            _pressedWithModifier = true;
                        }
                    }
                }
                else if (point.Properties.IsRightButtonPressed)
                {
                    if (!IsSelected(obj, obj._timeline.ViewModel))
                    {
                        Select(obj, obj._timeline.ViewModel);
                    }

                    timelineVm.SetSelectionAnchor(obj.ViewModel.Model);
                }
            }
        }

        private static void SplitAtPointer(ElementView obj, TimelineTabViewModel timelineVm, PointerPressedEventArgs e)
        {
            if (obj.ViewModel is { } elementVm && elementVm.IsEditable.Value)
            {
                PointerPoint pt = e.GetCurrentPoint(obj.border);
                float scale = timelineVm.Options.Value.Scale;
                MediaTime clickedTime = elementVm.Model.Start.Value + pt.Position.X.PixelToTime(scale);
                elementVm.SplitAt(clickedTime);
            }
        }

        private void OnBorderPointerMoved(object? sender, PointerEventArgs e)
        {
            // A press that moves is a drag; keep the clip's selection as the drag began with it. A locked clip
            // takes no drag, but the same distance keeps its press from changing the selection on release.
            if ((!_pressedWithModifier && !_collapseOnRelease && !_plainClick) || AssociatedObject is null)
                return;

            Point point = e.GetPosition(AssociatedObject.border);
            if (TimelineHelper.IsBeyondDragThreshold(_pressPosition, point))
            {
                _pressedWithModifier = false;
                _collapseOnRelease = false;
                // Even when the drag comes back to where it started, it is not a click.
                _plainClick = false;
            }
        }

        private void OnBorderPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (AssociatedObject is { _timeline.ViewModel: not null } obj)
            {
                Thickness margin = obj.ViewModel.Margin.Value;
                Thickness borderMargin = obj.ViewModel.BorderMargin.Value;
                // ReSharper disable CompareOfFloatsByEqualityOperator
                bool selectionUnchanged = borderMargin.Left == _snapshot.Left
                    && margin.Top == _snapshot.Top;

                if (_pressedWithModifier)
                {
                    if (selectionUnchanged)
                    {
                        TimelineTabViewModel timeline = obj.ViewModel.Timeline;
                        switch (_modifierSelection)
                        {
                            case ModifierSelection.Toggle:
                                timeline.SwitchSelectedElement(obj.ViewModel);
                                break;
                            case ModifierSelection.Extend:
                                timeline.ExtendSelectionTo(obj.ViewModel.Model, additive: false);
                                break;
                            case ModifierSelection.ExtendAdditive:
                                timeline.ExtendSelectionTo(obj.ViewModel.Model, additive: true);
                                break;
                        }
                    }

                    _pressedWithModifier = false;
                }
                else if (_collapseOnRelease && selectionUnchanged)
                {
                    obj.ViewModel.Timeline.SelectSingleElement(obj.ViewModel.Model);
                }
                else if (_plainClick && selectionUnchanged)
                {
                    obj.ViewModel.Timeline.SetSelectionAnchor(obj.ViewModel.Model);
                }
                // ReSharper restore CompareOfFloatsByEqualityOperator

                _collapseOnRelease = false;
                _plainClick = false;
            }
        }
    }
}
