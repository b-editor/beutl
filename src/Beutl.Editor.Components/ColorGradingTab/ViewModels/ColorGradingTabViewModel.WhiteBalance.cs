using System.Numerics;
using Beutl.Composition;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Graphics.Effects;
using Beutl.Logging;
using Beutl.Media;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Bitmap = Beutl.Media.Bitmap;
using BtlPoint = Beutl.Graphics.Point;

namespace Beutl.Editor.Components.ColorGradingTab.ViewModels;

// The eyedropper that sets the gain so that the place one clicks on the preview becomes gray, and stays as light as it was.
public sealed partial class ColorGradingTabViewModel
{
    private static readonly ILogger s_logger = Log.CreateLogger<ColorGradingTabViewModel>();
    private CancellationTokenSource? _whitePick;

    // On while the preview waits for the click. Turning it off ends that.
    public ReactivePropertySlim<bool> IsPickingWhite { get; } = new();

    // The pick that started last, for tests. It does not fail.
    internal Task PickingWhite { get; private set; } = Task.CompletedTask;

    private void InitializeWhiteBalance()
    {
        IsPickingWhite
            .Subscribe(picking =>
            {
                _whitePick?.Cancel();
                _whitePick = null;
                if (picking) PickingWhite = PickWhiteAsync();
            })
            .DisposeWith(Disposables);

        // The click is for the effect that was shown.
        Effect.Skip(1).Subscribe(_ => IsPickingWhite.Value = false).DisposeWith(Disposables);

        // Playback moves the frame away from the one being read.
        EditorContext.GetService<IPreviewPlayer>()?.IsPlaying
            .Where(static playing => playing)
            .Subscribe(_ => IsPickingWhite.Value = false)
            .DisposeWith(Disposables);
        Disposable.Create(() => _whitePick?.Cancel()).DisposeWith(Disposables);
    }

    private async Task PickWhiteAsync()
    {
        if (EditorContext.GetService<IPreviewEyedropper>() is not { } eyedropper || Effect.Value is not { } effect)
        {
            IsPickingWhite.Value = false;
            return;
        }

        var pick = new CancellationTokenSource();
        _whitePick = pick;
        try
        {
            // A click on nothing waits for another.
            while (await eyedropper.PickPointAsync(static _ => { }, pick.Token, Strings.ColorGrading_PickWhiteHint) is { } point
                   && !pick.IsCancellationRequested)
            {
                MediaTime time = CurrentTime;
                if (await eyedropper.DrawFrameReceivedBy(effect, pick.Token) is not var (frame, scale)) break;

                using (frame)
                {
                    if (pick.IsCancellationRequested) break;
                    // Another frame is shown by now, whose values and keyframe are not those of the click.
                    if (CurrentTime != time || ReadColor(frame, scale, point) is not { } color) continue;

                    Balance(effect, color, time);
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Picking the white balance failed.");
        }
        finally
        {
            // The source stays undisposed: a frame that is being drawn may still hold its token.
            if (_whitePick == pick)
            {
                _whitePick = null;
                IsPickingWhite.Value = false;
            }
        }
    }

    private MediaTime CurrentTime => EditorContext.GetService<IEditorClock>()?.CurrentTime.Value ?? default;

    private static Vector3? ReadColor(Bitmap frame, float scale, BtlPoint point)
        => PictureColors.ReadAt(frame, new Vector2(point.X * scale / frame.Width, point.Y * scale / frame.Height));

    // As the wheel writes it: to the value, or to the keyframe that is edited.
    private void Balance(ColorGrading effect, Vector3 color, MediaTime time)
    {
        if (GainEditor.Value is not GradingColorEditorViewModel { CanEdit.Value: true } editor) return;

        using ColorGrading.Resource values = effect.ToResource(new CompositionContext(time));
        Vector3 gain = ColorMatching.Neutralize(ColorMatching.BeforeGain(
            color, values.Exposure, values.Lift.ToVector3(), values.Gamma.ToVector3()));
        editor.SetValue(editor.Value.Value, GradingColor.FromVector3(gain));
    }
}
