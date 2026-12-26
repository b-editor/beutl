using Beutl.Editor;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels;

public sealed partial class EditViewModel
{
    private bool _fingerprintScanRequested;
    private bool _forceFingerprintScanRequested;
    private bool _fingerprintsFlushedForSave;
    private Task _fingerprintScanTask = Task.CompletedTask;
    private Task _fingerprintCaptureTask = Task.CompletedTask;
    private bool _finishFingerprintSaveSnapshot;
    private HashSet<string> _savedMediaUris = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MediaFileFingerprint> _savedMediaFingerprints = new(StringComparer.Ordinal);
    internal Func<Scene, CancellationToken, Task>? CaptureMediaFingerprints { get; set; }

    internal void ScheduleMediaFingerprints(bool finishSaveSnapshot = false, bool force = false)
    {
        if (_disposed)
            return;
        // Ordinary scans cannot request a Git snapshot or cancel a pending explicit save.
        _finishFingerprintSaveSnapshot |= finishSaveSnapshot;
        _forceFingerprintScanRequested |= force;
        _fingerprintScanRequested = true;
        if (_fingerprintScanTask.IsCompleted)
        {
            // The session is busy from the moment the scan is queued, through hashing and the wait for the
            // project's files, until the fingerprint file is written or the scan is abandoned.
            IDisposable activity = Workspace.Activity.Begin(SessionActivityKind.MediaFingerprints);
            try
            {
                _fingerprintScanTask = UpdateMediaFingerprintsInBackgroundAsync(activity);
            }
            catch
            {
                activity.Dispose();
                throw;
            }
        }
    }

    internal Task WaitForMediaFingerprintsAsync() => _fingerprintScanTask;

    private Task CaptureMediaFingerprintsAsync(Scene scene, bool force)
    {
        if (_fingerprintCaptureTask.IsCompleted)
            _fingerprintCaptureTask = CaptureMediaFingerprints?.Invoke(scene, _autoSaveCancellation.Token)
                ?? new MissingMediaService(
                    this.GetRequiredService<Beutl.Media.FontManager>(),
                    this.GetRequiredService<DecoderRegistry>()
                ).UpdateFingerprintsAsync(
                    scene,
                    _mediaReferences,
                    _autoSaveCancellation.Token,
                    force,
                    cacheHashes: true
                );
        return _fingerprintCaptureTask;
    }

    internal async Task FlushMediaFingerprintsAsync()
    {
        // Lifecycle saves reserve the workspace. Wait only for hashing, never
        // for the background metadata writer queued behind that reservation.
        try
        {
            if (!_fingerprintCaptureTask.IsCompleted)
                await _fingerprintCaptureTask;
            await CaptureMediaFingerprintsAsync(Scene, force: true);
            _forceFingerprintScanRequested = false;
            _fingerprintsFlushedForSave = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not flush media fingerprints.");
        }
    }

    private HashSet<string> CollectMediaUris() =>
        MissingMediaService
            .GetFileUris(_mediaReferences.GetReferences())
            .Select(uri => uri.AbsoluteUri)
            .ToHashSet(StringComparer.Ordinal);

    private void CaptureSavedMediaUris(
        HashSet<string>? savedUris = null,
        IReadOnlyDictionary<string, MediaFileFingerprint>? savedFingerprints = null
    )
    {
        _savedMediaUris = savedUris ?? CollectMediaUris();
        foreach (string key in _savedMediaFingerprints.Keys.Where(key => !_savedMediaUris.Contains(key)).ToArray())
            _savedMediaFingerprints.Remove(key);
        MergeSavedMediaFingerprints(savedFingerprints ?? Scene.MediaFingerprints);
    }

    private void MergeSavedMediaFingerprints(IReadOnlyDictionary<string, MediaFileFingerprint> fingerprints)
    {
        // Live scans may prune references removed by an unsaved edit. Keep the
        // saved graph's fingerprints until that graph change reaches disk.
        foreach (var pair in fingerprints.Where(pair => _savedMediaUris.Contains(pair.Key)))
            _savedMediaFingerprints[pair.Key] = pair.Value;
    }

    private async Task UpdateMediaFingerprintsInBackgroundAsync(IDisposable activity)
    {
        using IDisposable _ = activity;
        // Begin outside the SaveAsync call stack and its storage transaction.
        await Task.Yield();
        try
        {
            do
            {
                if (_disposed)
                    return;
                _fingerprintScanRequested = false;
                bool force = _forceFingerprintScanRequested;
                _forceFingerprintScanRequested = false;
                Scene scene = Scene;
                Uri[] before = MissingMediaService.GetFileUris(_mediaReferences.GetReferences());
                await CaptureMediaFingerprintsAsync(scene, force);
                if (_disposed)
                    return;
                Uri[] after = MissingMediaService.GetFileUris(_mediaReferences.GetReferences());
                if (!before.ToHashSet().SetEquals(after))
                    _fingerprintScanRequested = true;

                using var write = await Workspace.BeginProjectFileWriteAsync(_autoSaveCancellation.Token);
                if (_disposed || Workspace.IsWorktreeMutationActive || scene.Uri is not { IsFile: true } uri)
                    return;
                // A save or edit can request another scan while hashing or waiting
                // for admission. Keep its save intent until the final stable scan.
                if (_fingerprintScanRequested)
                    continue;
                MergeSavedMediaFingerprints(scene.MediaFingerprints);
                // Write the fingerprint file only; never serialize unsaved scene or element edits.
                bool changed = MediaFingerprintFile.Update(
                    uri,
                    scene.Id.Value,
                    _savedMediaFingerprints,
                    scene.FindHierarchicalParent<Project>()
                );
                bool finishSaveSnapshot = _finishFingerprintSaveSnapshot;
                _finishFingerprintSaveSnapshot = false;
                if (changed && finishSaveSnapshot && Workspace.VersionControlSession is { } session)
                    await session.NotifySavedAsync(write, _autoSaveCancellation.Token);
            } while (_fingerprintScanRequested);
        }
        catch (OperationCanceledException) when (_autoSaveCancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not update background media fingerprints.");
        }
    }
}
