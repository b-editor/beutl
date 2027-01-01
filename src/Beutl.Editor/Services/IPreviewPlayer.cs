using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Beutl.Editor.Models;
using Beutl.Media;
using Beutl.Media.Source;
using Reactive.Bindings;

namespace Beutl.Editor.Services;

public interface IPreviewPlayer
{
    IReadOnlyReactiveProperty<Ref<Bitmap>?> PreviewImage { get; }

    /// <summary>
    /// Gets the frame for watching, without the onion skins and 3D gizmos the preview draws over it and with the
    /// effects that an editing stage hides, while <see cref="AcquireCleanPreview"/> is held. A player that adds
    /// nothing for editing gives <see cref="PreviewImage"/>.
    /// </summary>
    IReadOnlyReactiveProperty<Ref<Bitmap>?> CleanPreviewImage => PreviewImage;

    /// <summary>
    /// Keeps <see cref="CleanPreviewImage"/> up to date until the returned handle is disposed. Copying each frame
    /// clean costs the preview a little, so it is held only while something shows it.
    /// </summary>
    IDisposable AcquireCleanPreview() => Disposable.Empty;

    internal void RefreshNodePreview()
    {
    }

    IObservable<Unit> AfterRendered { get; }

    IReadOnlyReactiveProperty<bool> IsPlaying { get; }

    IObservable<AudioFrameSnapshot> AudioFramePushed => Observable.Empty<AudioFrameSnapshot>();

    Task<AudioFrameSnapshot?> ComposeAudioAsync(MediaTime start, MediaTime duration, CancellationToken ct = default)
        => Task.FromResult<AudioFrameSnapshot?>(null);

    // For a window that no request continues, such as a visualizer's: it reads no sound past the window's end.
    internal Task<AudioFrameSnapshot?> ComposeAudioWindowAsync(MediaTime start, MediaTime duration, CancellationToken ct = default)
        => ComposeAudioAsync(start, duration, ct);

    /// <summary>
    /// Starts playback from the playhead. Does nothing while it is already playing, or in a player without
    /// interactive playback.
    /// </summary>
    void Play()
    {
    }

    // Whether Escape now ends something of the preview, such as a comparison or rendering, which goes before a selection.
    internal bool UsesEscape => false;

    // Renders the selected range before it is played, or the time of the selected elements, or the scene from the playhead on.
    internal void RenderAndPlay()
    {
    }

    // Plays from the playhead to end, neither within the range that is looped nor again from the start, and says once it is over
    // whether it got there: not when it was paused on the way.
    internal Task<bool> PlayUntilAsync(MediaTime end)
    {
        Play();
        return Task.FromResult(false);
    }

    // Lets nothing of the scene be heard until the result is disposed. The playback keeps its pace.
    internal IDisposable Mute() => Disposable.Empty;

    /// <summary>
    /// Gets where playback is now, or <see langword="null"/> while it is not playing.
    /// </summary>
    /// <remarks>
    /// This follows the audio the user hears, and the wall clock when nothing is playing audio. Unlike the
    /// editor clock's current time, which moves when a rendered frame is shown, it does not step from frame to
    /// frame or fall behind a slow render. While playback is starting, and during fast or reverse playback,
    /// which plays no audio, it is the playhead.
    /// </remarks>
    MediaTime? GetPlaybackTime() => null;

    /// <summary>
    /// Pauses playback; the returned task completes once playback can no longer access scene state,
    /// so callers may then safely mutate it (e.g. the scene frame size). A native audio backend may
    /// finish shutting down later, but must not compose or publish into a retired session.
    /// No-op default for players without interactive playback.
    /// </summary>
    Task Pause() => Task.CompletedTask;
}
