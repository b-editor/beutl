using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Editor.Components.Views;

internal sealed class BpmEstimateFlyout : FAPickerFlyoutBase
{
    private readonly BpmEstimateView _view;
    private readonly Scene _scene;
    private readonly Element _element;
    private readonly FontManager _fonts;
    private readonly DecoderRegistry? _decoders;
    private readonly Action<BpmGridOptions> _apply;
    private DraggablePickerFlyoutPresenter? _presenter;
    private CancellationTokenSource? _cancellation;

    public BpmEstimateFlyout(
        Scene scene,
        Element element,
        FontManager fonts,
        DecoderRegistry? decoders,
        BpmGridOptions current,
        Action<BpmGridOptions> apply)
    {
        _scene = scene;
        _element = element;
        _fonts = fonts;
        _decoders = decoders;
        _apply = apply;
        _view = new BpmEstimateView(current);
        _view.StateChanged += (_, _) => UpdateConfirmButton();
        Closed += (_, _) => _cancellation?.Cancel();
    }

    internal BpmEstimateView EstimateView => _view;

    internal Button? ConfirmButton => FindButton("AcceptButton");

    internal Button? DismissButton => FindButton("DismissButton");

    protected override Control CreatePresenter()
    {
        _presenter = new DraggablePickerFlyoutPresenter
        {
            // The label of the menu, whose ellipsis stands for this popup.
            Title = Strings.EstimateBpmMenu.TrimEnd('…'),
            Width = 300,
            ShowHideButtons = true,
            Content = _view,
        };
        _presenter.Confirmed += (_, _) => OnConfirmed();
        _presenter.Dismissed += (_, _) => Hide();
        return _presenter;
    }

    protected override void OnOpened()
    {
        base.OnOpened();
        UpdateConfirmButton();
        // The template can apply after this callback; recheck once the popup has laid out.
        Dispatcher.UIThread.Post(UpdateConfirmButton, DispatcherPriority.Background);
    }

    protected override void OnConfirmed()
    {
        if (PopupFields.CanConfirm(_view) && _view.TryCreateOptions(out BpmGridOptions options))
        {
            _apply(options);
            Hide();
        }
    }

    public async Task AnalyzeAsync()
    {
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        _view.ShowAnalyzing();
        try
        {
            BpmEstimate? estimate = await BpmEstimateService.AnalyzeAsync(
                _scene, _element, _fonts, _decoders, cancellation.Token,
                new Progress<int>(_view.ShowProgress));
            if (!IsOpen)
            {
                return;
            }

            if (estimate is { } result)
            {
                _view.ShowResult(result.Bpm, result.FirstBeatOffsetSeconds);
            }
            else
            {
                _view.ShowError(Strings.BpmEstimate_NoBeats);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (IsOpen)
            {
                _view.ShowError(string.Format(Strings.BpmEstimate_Failed, ex.Message));
            }
        }
        finally
        {
            if (ReferenceEquals(_cancellation, cancellation))
            {
                _cancellation = null;
            }
        }
    }

    private void UpdateConfirmButton()
    {
        if (FindButton("AcceptButton") is { } button)
            button.IsEnabled = _view.CanConfirm;
    }

    private Button? FindButton(string name)
    {
        return _presenter?
            .GetVisualDescendants()
            .OfType<Button>()
            .FirstOrDefault(button => button.Name == name);
    }
}
