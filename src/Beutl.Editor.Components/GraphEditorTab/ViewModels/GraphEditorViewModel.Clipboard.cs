using Beutl.Animation;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.Services;
using Beutl.Editor.Services;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.GraphEditorTab.ViewModels;

public sealed partial class GraphEditorViewModel
{
    private int _clipboardContextVersion;
    private bool _clipboardContextActive = true;
    private Func<bool> _isClipboardViewActive = static () => true;

    internal bool IsClipboardContextActive => !_disposed && _clipboardContextActive && _isClipboardViewActive();

    internal void DeactivateClipboardContext()
    {
        _clipboardContextActive = false;
        _clipboardContextVersion++;
    }

    internal void SetClipboardViewContext(Func<bool>? isActive)
    {
        _isClipboardViewActive = isActive ?? (static () => false);
        _clipboardContextVersion++;
    }

    private void OnClipboardSelectionChanged(object? sender, EventArgs e) => _clipboardContextVersion++;

    private Func<bool> CapturePasteContext()
    {
        int version = _clipboardContextVersion;
        var channel = SelectedView.Value;
        return () =>
            CanEdit.Value
            && IsClipboardContextActive
            && version == _clipboardContextVersion
            && ReferenceEquals(SelectedView.Value, channel);
    }

    internal async Task<bool> CopySelectionAsync(IClipboardGateway? clipboard = null)
    {
        clipboard ??= AvaloniaClipboardGateway.Resolve(EditorContext);
        if (!IsClipboardContextActive || SelectedView.Value is not { } channel || clipboard == null)
            return false;
        var selected = channel.KeyFrames.Where(x => x.IsSelected.Value).Select(x => x.Model).ToArray();
        if (selected.Length == 0)
            return false;
        try
        {
            var copy = (IKeyFrameAnimation)Activator.CreateInstance(Animation.GetType())!;
            foreach (var key in selected)
            {
                ObjectRegenerator.Regenerate(key, key.GetType(), out var clone);
                copy.KeyFrames.Add((IKeyFrame)clone);
            }
            ObjectRegenerator.Regenerate(copy, out string json);
            List<ClipboardEntry> entries =
            [
                new(BeutlClipboardFormats.Text, json),
                new(BeutlClipboardFormats.KeyFrameSelection, json),
            ];
            if (selected.Length == 1)
            {
                ObjectRegenerator.Regenerate(copy.KeyFrames[0], out string keyJson);
                entries.Add(new(BeutlClipboardFormats.KeyFrame, keyJson));
            }
            return await clipboard.SetAsync(entries);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to copy selected keyframes");
            EditorContext
                .GetRequiredService<INotificationService>()
                .ShowError(Strings.Copy, MessageStrings.FailedToCopyKeyframe);
            return false;
        }
    }

    internal async Task PasteSelectionAsync(IClipboardGateway? clipboard = null, IKeyFrame? target = null)
    {
        clipboard ??= AvaloniaClipboardGateway.Resolve(EditorContext);
        if (!IsClipboardContextActive || clipboard == null || SelectedView.Value == null)
            return;
        var canPaste = CapturePasteContext();
        MediaTime start = target?.KeyTime.Value ?? ConvertKeyTime(CurrentTime.Value);
        try
        {
            string? json = await clipboard.TryGetStringAsync(BeutlClipboardFormats.KeyFrameSelection)
                ?? await clipboard.TryGetStringAsync(BeutlClipboardFormats.KeyFrameAnimation)
                ?? await clipboard.TryGetStringAsync(BeutlClipboardFormats.KeyFrame);
            if (!canPaste())
                return;
            PasteSelection(json, start, target);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to paste selected keyframes");
            if (canPaste())
                EditorContext
                    .GetRequiredService<INotificationService>()
                    .ShowError(Strings.Paste, MessageStrings.FailedToPasteKeyframe);
        }
    }

    private void PasteSelection(string? json, MediaTime start, IKeyFrame? target = null)
    {
        if (
            !IsClipboardContextActive
            || SelectedView.Value is not { } channel
            || target != null && !Animation.KeyFrames.Contains(target)
        )
            return;
        if (start < MediaTime.Zero)
            start = MediaTime.Zero;
        if (KeyFrameSelectionClipboard.Read(json) is not { } source || source.Keys.Length == 0)
        {
            EditorContext
                .GetRequiredService<INotificationService>()
                .ShowWarning(Strings.Paste, MessageStrings.InvalidKeyframeDataFormat);
            return;
        }
        var (type, copied) = source;
        if (type != Animation.GetType() && type != typeof(KeyFrame<>).MakeGenericType(Animation.ValueType))
        {
            if (target != null && copied.Length == 1)
            {
                HistoryManager.ExecuteInTransaction(
                    () => target.Easing.Value = copied[0].Easing.Value,
                    CommandNames.PasteKeyFrame
                );
                EditorContext
                    .GetRequiredService<INotificationService>()
                    .ShowWarning(Strings.GraphEditor, MessageStrings.KeyframePropertyTypeMismatch_EasingApplied);
            }
            else
                EditorContext
                    .GetRequiredService<INotificationService>()
                    .ShowWarning(Strings.Paste, MessageStrings.InvalidKeyframeDataFormat);
            return;
        }
        var pasted = KeyFrameSelectionClipboard.Paste(Animation, copied, start, HistoryManager);
        channel.SetSelection(pasted);
    }
}
