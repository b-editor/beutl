using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;
using AvaColor = Avalonia.Media.Color;
using AvaPoint = Avalonia.Point;
using Point = Beutl.Graphics.Point;

namespace Beutl.Views;

// While what a turn of an agent changed is played: its controls in place of the footer, and frames around what is different.
public partial class PlayerView
{
    // How long the frames stay, from the moment that the element is there.
    private static readonly MediaTime s_turnFrameTime = MediaTime.FromSeconds(2);
    private const double TurnFrameFadeSeconds = 0.4;

    // What is not there any more, or not yet, has no color of its own. It lies on the picture.
    private static readonly AvaColor s_turnBeforeColor = AvaColor.FromRgb(0xD9, 0xD9, 0xD9);

    private AgentTurnPlayback? _turnPlayback;
    private AgentTurnPlaybackBar? _turnBar;
    // What the marks were made of, which most frames leave as it was.
    private (string Text, AvaColor Color, AvaPoint[] Corners) _turnMarks = ("", default, []);

    private void SetupTurnPlaybackInput()
    {
        // The frame shows copies, so nothing in it can be picked. The hand and the middle button still move it.
        framePanel.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (DataContext is not PlayerViewModel { IsReviewing.Value: true, IsFrameOnlyView.Value: false, IsHandMode.Value: false }
                || e.GetCurrentPoint(framePanel).Properties.IsMiddleButtonPressed) return;

            framePanel.Focus(NavigationMethod.Pointer, e.KeyModifiers);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        // The menu opens on an unhandled right release.
        framePanel.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (DataContext is PlayerViewModel { IsReviewing.Value: true } && e.InitialPressMouseButton == MouseButton.Right) e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    private void SubscribeTurnPlayback(PlayerViewModel viewModel)
    {
        AgentTurnPlayback playback = _turnPlayback = viewModel.EditViewModel.GetRequiredService<AgentTurnPlayback>();
        viewModel.IsReviewing.Subscribe(reviewing =>
        {
            if (reviewing) FinishEditingInteraction();
            UpdateEditingOverlays();
        }).DisposeWith(_disposables);
        playback.State.Subscribe(state => ShowTurnPlayback(playback, state)).DisposeWith(_disposables);
        viewModel.EditViewModel.GetRequiredService<IEditorClock>().CurrentTime.Select(_ => 0)
            // A frame that is drawn while nothing plays comes after the playhead.
            .Merge(viewModel.AfterRendered.Select(_ => 0))
            .Where(_ => playback.State.Value is not null)
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                _turnBar?.ShowTime(viewModel.DisplayedTime);
                PlaceAgentMarks();
            })
            .DisposeWith(_disposables);
        Disposable.Create(() =>
        {
            _turnPlayback = null;
            ShowTurnPlayback(playback, null);
        }).DisposeWith(_disposables);
    }

    private void ShowTurnPlayback(AgentTurnPlayback playback, AgentTurnPlaybackState? state)
    {
        if (state is null)
        {
            _turnBar = null;
            Player.FooterCover = null;
        }
        else
        {
            _turnBar ??= new AgentTurnPlaybackBar(playback);
            _turnBar.Show(state, playback.IsSoundOnly(state.Current));
            if (DataContext is PlayerViewModel viewModel) _turnBar.ShowTime(viewModel.DisplayedTime);
            Player.FooterCover = _turnBar;
        }

        _turnMarks = ("", default, []);
        PlaceAgentMarks();
    }

    private void UpdateEditingOverlays()
    {
        bool isShown = DataContext is not PlayerViewModel { IsFrameOnlyView.Value: var frameOnly, IsReviewing.Value: var reviewing } || !(frameOnly || reviewing);
        editingOverlays.IsVisible = isShown;
        pathToolsHost.IsVisible = isShown;
    }

    // In place of the marks of what agents do now, which are those of another scene than the one shown. False while nothing is played.
    private bool PlaceTurnMarks()
    {
        if (_turnPlayback?.State.Value is not { } state || DataContext is not PlayerViewModel viewModel)
        {
            agentMarkOverlay.Opacity = 1;
            return false;
        }

        MediaTime time = viewModel.DisplayedTime;
        MediaTime first = state.Current.GetRange(state.ShowsBefore).Start;
        (AgentTurnChangePart Part, Point[] Corners, double Seconds)[] parts =
        [
            .. _turnPlayback.FindParts(time)
                .Select(item => (item.Part, item.Corners, Seconds: (time - Max(first, item.Part.GetRange(state.ShowsBefore).Start)).ToSeconds()))
                .Where(item => item.Seconds < s_turnFrameTime.ToSeconds()),
        ];
        // A turn can have changed the size of the frame.
        if (parts.Length == 0 || viewModel.SceneCopy is not { } copy
            || PlayerViewportTransform.Create(image.Bounds.Size, copy.Scene.FrameSize.Value) is not { } viewport || image.TransformToVisual(agentMarkOverlay) is not { } toOverlay)
        {
            _turnMarks = ("", default, []);
            agentMarkOverlay.Show([], [], []);
            return true;
        }

        agentMarkOverlay.Opacity = Math.Clamp((s_turnFrameTime.ToSeconds() - parts.Min(item => item.Seconds)) / TurnFrameFadeSeconds, 0, 1);
        bool isGone = parts.All(item => item.Part.Status == ElementChangeStatus.Removed);
        AvaColor color = state.ShowsBefore || isGone ? s_turnBeforeColor : AgentEditMarks.Colors[0];
        string text = state.ShowsBefore ? AgentStrings.SurfaceCompareBefore
            : parts is [var only] ? only.Part.Text
            : AgentElementEdit.Format(AgentStrings.EditMark_ElementsChanged, parts.Length);
        AvaPoint[][] corners = [.. parts.Select(item => Inflate([.. item.Corners.Select(corner => toOverlay.Transform(viewport.ToPreview(corner.ToAvaPoint())))]))];
        AvaPoint[] all = [.. corners.SelectMany(static item => item)];
        if (_turnMarks.Text == text && _turnMarks.Color == color && _turnMarks.Corners.SequenceEqual(all)) return true;

        _turnMarks = (text, color, all);
        bool isOfMany = parts.Length >= AgentEditMark.ManyCount;
        agentMarkOverlay.Show(
            [
                .. parts.Select((item, i) => new AgentMarkOverlay.Frame(color, corners[i],
                    item.Part.Status == ElementChangeStatus.Removed && !state.ShowsBefore ? AgentFrameStyle.Dashed
                    : isOfMany ? AgentFrameStyle.Faint : AgentFrameStyle.Strong)),
            ],
            [new AgentMarkOverlay.Tag(color, text, isOfMany ? null : FindBounds(corners[0]), IsBelow: false, Row: 0)], []);
        return true;

        static MediaTime Max(MediaTime a, MediaTime b) => a > b ? a : b;
    }
}
