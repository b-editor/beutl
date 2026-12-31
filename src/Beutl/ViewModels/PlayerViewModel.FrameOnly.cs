using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Source;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

// The frame-only view shows the frame across the whole preview tab, for watching rather than editing: the preview
// shows what the presentation window does, without gizmos, onion skin or the editing overlays.
public partial class PlayerViewModel
{
    private IDisposable? _frameOnlyCleanPreview;
    private Matrix _frameMatrixBeforeFrameOnly = Matrix.Identity;

    internal ReactivePropertySlim<bool> IsFrameOnlyView { get; } = new();

    // What the preview tab shows: the editor's image, or the clean one in the frame-only view once it has come.
    internal ReadOnlyReactivePropertySlim<Ref<Bitmap>?> ShownPreviewImage { get; private set; } = null!;

    private void InitializeFrameOnlyView()
    {
        ShownPreviewImage = IsFrameOnlyView.CombineLatest(CleanPreviewImage, EditorPreviewImage,
                static (frameOnly, clean, editor) => frameOnly && clean is not null ? clean : editor)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        IsFrameOnlyView.DisposeWith(_disposables);
        Disposable.Create(this, static player =>
            {
                player._frameOnlyCleanPreview?.Dispose();
                player._frameOnlyCleanPreview = null;
            })
            .DisposeWith(_disposables);
    }

    internal void ToggleFrameOnlyView() => SetFrameOnlyView(!IsFrameOnlyView.Value);

    internal void SetFrameOnlyView(bool frameOnly)
    {
        if (_isDisposing || IsFrameOnlyView.Value == frameOnly)
            return;

        if (frameOnly)
        {
            // Both edit through the frame, which the view no longer takes clicks for.
            EndEffectComparison();
            StopPuppetPinPlacement();
            // The view starts at fit, and the editor's own pan and zoom come back after it.
            _frameMatrixBeforeFrameOnly = FrameMatrix.Value;
            FrameMatrix.Value = Matrix.Identity;
            _frameOnlyCleanPreview = AcquireCleanPreview();
        }
        else
        {
            _frameOnlyCleanPreview?.Dispose();
            _frameOnlyCleanPreview = null;
            FrameMatrix.Value = _frameMatrixBeforeFrameOnly;
        }

        IsFrameOnlyView.Value = frameOnly;
    }

    // Takes back a zoom that was only for a while, also where the frame-only view keeps it for the editor. One that was changed since stays.
    internal void EndTemporaryZoom(Matrix temporary, Matrix before)
    {
        if (FrameMatrix.Value == temporary)
            FrameMatrix.Value = before;
        else if (IsFrameOnlyView.Value && _frameMatrixBeforeFrameOnly == temporary)
            _frameMatrixBeforeFrameOnly = before;
    }
}
