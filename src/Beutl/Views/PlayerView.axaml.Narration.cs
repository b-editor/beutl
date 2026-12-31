using Avalonia.Controls;
using Beutl.Editor.Components.Narration;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;

namespace Beutl.Views;

public partial class PlayerView
{
    private NarrationCountView? _narrationCount;

    // Over all of the preview, so that zooming the picture leaves the seconds as large as they are.
    private void SubscribeNarration(PlayerViewModel viewModel)
    {
        if (viewModel.EditViewModel.GetService<NarrationSession>() is not { } session) return;

        if (_narrationCount is null && previewRenderErrorOverlay.Parent is Panel preview)
            preview.Children.Insert(preview.Children.IndexOf(previewRenderErrorOverlay), _narrationCount = new NarrationCountView());
        _narrationCount?.Follow(session).DisposeWith(_disposables);
    }
}
