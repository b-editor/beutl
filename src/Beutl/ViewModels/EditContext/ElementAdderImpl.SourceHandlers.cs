using System.Collections.Immutable;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Editor.Html;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Helpers;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels;

internal sealed partial class ElementAdderImpl
{
    private DecoderRegistry Decoders => _context.GetRequiredService<DecoderRegistry>();

    private static Element CreateElementFor<TValue>(
        ElementDescription description,
        string fileName,
        out TValue value)
        where TValue : EngineObject, new()
    {
        value = new TValue();
        return ElementDescriptionMaterializer.CreateElementFor(
            description,
            value,
            string.IsNullOrWhiteSpace(description.Name)
                ? Path.GetFileName(fileName)
                : description.Name);
    }

    private static T? TrySetDuration<T>(Element element, Func<T> initialize, Func<T, MediaTime?> getDuration)
    {
        T? state = default;
        try
        {
            state = initialize();
            // A missing or temporarily unreadable source reports no duration. Keep the
            // requested length so the clip stays visible and can be resized once it is readable.
            if (getDuration(state) is { } duration)
            {
                element.Length.Value = duration;
            }

            return state;
        }
        catch
        {
            if (state is IDisposable disposable)
                RenderThread.Dispatcher.Dispatch(disposable.Dispose, DispatchPriority.Low);
            return default;
        }
    }

    private static IDisposable? DisposeResourceOnRenderThread(IDisposable? resource)
    {
        return resource is null
            ? null
            : Disposable.Create(() =>
                RenderThread.Dispatcher.Dispatch(resource.Dispose, DispatchPriority.Low));
    }

    // Sets the element's length from the resource and keeps the resource until the batch is released.
    private static void TrackDurationResource<TResource>(
        Element element,
        Func<TResource> initialize,
        Func<TResource, MediaTime?> getDuration,
        List<ElementMaterializationResource> resources)
        where TResource : class, IDisposable
    {
        TResource? resource = TrySetDuration(element, initialize, getDuration);
        if (DisposeResourceOnRenderThread(resource) is { } disposal)
        {
            resources.Add(ElementMaterializationResource.Temporary(disposal));
        }
    }

    private MediaProbe ProbeMediaFile(string filePath)
    {
        try
        {
            // Both streams, so a video without audio still opens and reports no audio.
            using var reader = MediaReader.Open(filePath, new MediaOptions(MediaMode.AudioVideo), Decoders);
            return new MediaProbe(MediaProbeState.Opened, reader.HasVideo, reader.HasAudio);
        }
        catch (UnsupportedMediaException ex)
        {
            // A decoder reports "unsupported" when it cannot open a file that exists,
            // but that also covers transient failures such as an exclusive lock. Verify
            // the file is readable before treating the failure as permanent.
            if (!CanReadFile(filePath))
            {
                _logger.LogWarning(
                    ex,
                    "The file '{File}' is temporarily unreadable; importing it as offline media.",
                    filePath);
                return new MediaProbe(MediaProbeState.Unavailable, false, false);
            }

            _logger.LogWarning(ex, "The file '{File}' exists but could not be decoded.", filePath);
            return new MediaProbe(MediaProbeState.Unsupported, false, false);
        }
        catch (Exception ex)
        {
            // Missing or temporarily unreachable media is imported as an offline
            // placeholder; the requested length is kept until it becomes readable.
            _logger.LogWarning(ex, "Failed to open '{File}'; importing it as offline media.", filePath);
            return new MediaProbe(MediaProbeState.Unavailable, false, false);
        }
    }

    // The software that opens media and is being installed now.
    private RuntimeComponentInstaller[] FindMediaComponentsBeingInstalled()
        => _context.GetService<RuntimeComponentManager>() is { } components
            ? [.. components.Installers.Where(installer => installer
                is { Component.Refresh: RuntimeComponentRefresh.Media, Status.State: RuntimeComponentState.Installing })]
            : [];

    // Whether one of them is there in the end, so that a file that nothing could open is worth another try.
    private async Task<bool> WaitForMediaComponentsAsync(RuntimeComponentInstaller[] installers, CancellationToken cancellationToken)
    {
        bool isInstalled = false;
        foreach (RuntimeComponentInstaller installer in installers)
        {
            if (installer.Status.IsBusy)
                _context.GetRequiredService<INotificationService>().ShowInformation(installer.Component.DisplayName, ComponentStrings.ImportWaits);
            isInstalled |= (await installer.EnsureInstalledAsync(cancellationToken)).IsInstalled;
        }

        return isInstalled;
    }

    private static bool CanReadFile(string filePath)
    {
        try
        {
            using var stream = new FileStream(
                filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private sealed class EngineObjectSourceHandler : IElementSourceHandler
    {
        public Type SourceType => typeof(ElementSource.EngineObject);

        public ValueTask<ElementSourcePreflightResult> PreflightAsync(
            ElementSourcePreflightContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (context.Description.Length is null)
            {
                return ValueTask.FromResult(ElementSourcePreflightResult.Rejected(
                    new ElementSourcePreflightFailure(
                        "An engine-object element source requires a requested length.")));
            }

            return ValueTask.FromResult(ElementSourcePreflightResult.Ready(
                StatelessPreflight.Instance,
                [context.Description.Layer]));
        }

        public ValueTask<ElementSourceMaterializationResult> MaterializeAsync(
            ElementSourceMaterializationContext context,
            IElementSourcePreflight preflight,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = (ElementSource.EngineObject)context.Description.Source;
            EngineObject engineObject;
            try
            {
                engineObject = source.Factory()
                    ?? throw new InvalidOperationException("The engine-object factory returned null.");
            }
            catch (Exception ex)
            {
                return ValueTask.FromResult(ElementSourceMaterializationResult.Rejected(
                    new ElementMaterializationFailure("The engine-object factory failed.", ex)));
            }

            Element element = ElementDescriptionMaterializer.CreateElementFor(
                context.Description,
                engineObject,
                context.Description.ResolveName(engineObject.GetType()));
            return ValueTask.FromResult(ElementSourceMaterializationResult.Materialized(
                new ElementMaterialization(element)));
        }
    }

    private sealed class ElementTemplateSourceHandler : IElementSourceHandler
    {
        public Type SourceType => typeof(ElementSource.ElementTemplate);

        public ValueTask<ElementSourcePreflightResult> PreflightAsync(
            ElementSourcePreflightContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ElementSourcePreflightResult.Ready(
                StatelessPreflight.Instance,
                [context.Description.Layer]));
        }

        public ValueTask<ElementSourceMaterializationResult> MaterializeAsync(
            ElementSourceMaterializationContext context,
            IElementSourcePreflight preflight,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = (ElementSource.ElementTemplate)context.Description.Source;
            Element element;
            try
            {
                element = source.Factory()
                    ?? throw new InvalidOperationException("The element-template factory returned null.");
            }
            catch (Exception ex)
            {
                return ValueTask.FromResult(ElementSourceMaterializationResult.Rejected(
                    new ElementMaterializationFailure("The element-template factory failed.", ex)));
            }

            ElementDescriptionMaterializer.ApplyTemplatePlacement(element, context.Description);
            return ValueTask.FromResult(ElementSourceMaterializationResult.Materialized(
                new ElementMaterialization(element)));
        }
    }

    // Places a set the way pasting several elements does: together, at the free place nearest the request.
    private sealed class ElementSetTemplateSourceHandler : IElementSourceHandler
    {
        public Type SourceType => typeof(ElementSource.ElementSetTemplate);

        public ValueTask<ElementSourcePreflightResult> PreflightAsync(
            ElementSourcePreflightContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ElementDescription description = context.Description;
            if (description.Length is not null
                || description.Position is not null
                || !string.IsNullOrWhiteSpace(description.Name))
            {
                return ValueTask.FromResult(ElementSourcePreflightResult.Rejected(
                    new ElementSourcePreflightFailure(
                        "An element-set template keeps the names, lengths and positions of its elements.")));
            }

            // Refused as a paste onto a locked layer is, rather than moved off it by the search.
            if (FindLockedTargetLayer(context.Scene, description, [description.Layer]) is { } lockedLayer)
            {
                return ValueTask.FromResult(ElementSourcePreflightResult.Rejected(
                    new LockedElementLayerFailure(lockedLayer)));
            }

            ElementSet set;
            try
            {
                set = ((ElementSource.ElementSetTemplate)description.Source).Factory()
                    ?? throw new InvalidOperationException("The element-set template factory returned null.");
            }
            catch (Exception ex)
            {
                return ValueTask.FromResult(ElementSourcePreflightResult.Rejected(
                    new ElementSourcePreflightFailure("The element-set template factory failed.", ex)));
            }

            if (set.Elements.Count == 0)
            {
                return ValueTask.FromResult(ElementSourcePreflightResult.Rejected(
                    new ElementSourcePreflightFailure("The element-set template holds no elements.")));
            }

            // A request that stacks above the scene, or whose layer nobody chose, has its final layers only once it goes in.
            GroupPlacement? found = description.StacksAboveScene || (description.SkipsLockedLayers && description.Group is null)
                ? ElementPlacementHelper.PlaceAt([.. set.Elements], description.Start, description.Layer)
                : ElementPlacementHelper.FindFreePlacement(
                    context.Scene, [.. set.Elements], description.Start, description.Layer);
            if (found is not { } placement)
            {
                return ValueTask.FromResult(ElementSourcePreflightResult.Rejected(
                    new ElementSourcePreflightFailure("No free place was found for the element-set template.")));
            }

            return ValueTask.FromResult(ElementSourcePreflightResult.Ready(
                new ElementSetPreflight(set, placement.StartDelta, placement.LayerDelta),
                placement.RowOffsets.Select(offset => placement.ZIndex + offset)));
        }

        public ValueTask<ElementSourceMaterializationResult> MaterializeAsync(
            ElementSourceMaterializationContext context,
            IElementSourcePreflight preflight,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (preflight is not ElementSetPreflight setPreflight)
            {
                return ValueTask.FromResult(ElementSourceMaterializationResult.Rejected(
                    new InvalidElementMaterializationFailure(
                        "The element-set template handler received preflight state from another handler.")));
            }

            Element[] elements = [.. setPreflight.Set.Elements];
            ElementPlacementHelper.MoveTogether(elements, setPreflight.StartOffset, setPreflight.LayerOffset);

            // The earliest element leads, so the timeline scrolls to where the set begins.
            Element primary = elements
                .OrderBy(element => element.Start.Value)
                .ThenBy(element => element.ZIndex.Value)
                .First();
            // Kept together, so clips that overlap on one layer stay overlapped instead of being fitted apart.
            return ValueTask.FromResult(ElementSourceMaterializationResult.Materialized(
                new ElementMaterialization(
                    primary,
                    elements.Where(element => element != primary),
                    setPreflight.Set.Groups)
                {
                    KeepsArrangement = true
                }));
        }
    }

    private sealed class FileSourceHandler(ElementAdderImpl owner) : IElementSourceHandler
    {
        public Type SourceType => typeof(ElementSource.File);

        public async ValueTask<ElementSourcePreflightResult> PreflightAsync(
            ElementSourcePreflightContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fileName = ((ElementSource.File)context.Description.Source).FileName;
            // A composition says where its clips are and how long they are, so no length is asked for.
            if (HtmlCompositionFiles.IsHtml(fileName))
            {
                return await owner.PreflightCompositionAsync(fileName, cancellationToken);
            }

            if (SceneFileImporter.IsScene(fileName))
            {
                return PreflightScene(context, fileName);
            }

            if (context.Description.Length is null)
            {
                return ElementSourcePreflightResult.Rejected(
                    new ElementSourcePreflightFailure(
                        "A file element source requires a requested length."));
            }

            FileSourceKind kind = MediaFileMatcher.IsImage(fileName)
                ? FileSourceKind.Image
                : MediaFileMatcher.Matches(fileName, owner.Decoders.FileExtensions.RegisteredVideo)
                    ? FileSourceKind.Video
                    : MediaFileMatcher.Matches(fileName, owner.Decoders.FileExtensions.RegisteredAudio)
                        ? FileSourceKind.Audio
                        : FileSourceKind.Unsupported;
            if (kind == FileSourceKind.Unsupported)
            {
                return ElementSourcePreflightResult.Rejected(
                    new UnsupportedElementSourceFailure(
                        typeof(ElementSource.File),
                        $"The file '{fileName}' is not supported by a registered media decoder."));
            }

            // Before the file is looked at, as the installation can end while it is.
            RuntimeComponentInstaller[] beingInstalled = owner.FindMediaComponentsBeingInstalled();
            MediaProbe probe = kind == FileSourceKind.Image
                ? new MediaProbe(MediaProbeState.Opened, true, false)
                : await Task.Run(() => owner.ProbeMediaFile(fileName), cancellationToken);
            if (probe.State == MediaProbeState.Unsupported && await owner.WaitForMediaComponentsAsync(beingInstalled, cancellationToken))
                probe = await Task.Run(() => owner.ProbeMediaFile(fileName), cancellationToken);
            bool reject = probe.State == MediaProbeState.Unsupported;
            if (probe.State == MediaProbeState.Opened)
            {
                // Containers such as .webm belong to both extension lists. When the
                // opened stream has no video, import the audio that is actually there
                // instead of rejecting a readable file because of its extension.
                if (kind == FileSourceKind.Video && !probe.HasVideo && probe.HasAudio)
                {
                    kind = FileSourceKind.Audio;
                }

                reject = kind switch
                {
                    FileSourceKind.Video => !probe.HasVideo,
                    FileSourceKind.Audio => !probe.HasAudio,
                    _ => false,
                };
            }

            if (reject)
            {
                return ElementSourcePreflightResult.Rejected(
                    new UnsupportedElementSourceFailure(
                        typeof(ElementSource.File),
                        $"The file '{fileName}' exists but no registered media decoder could read its stream."));
            }

            bool hasAudio = kind == FileSourceKind.Video && probe.HasAudio;
            int[] layers = hasAudio
                ? [context.Description.Layer, context.Description.Layer + 1]
                : [context.Description.Layer];
            // The file can be on a slow disk.
            FrameFit fit = kind switch
            {
                FileSourceKind.Image => await Task.Run(
                    () => InitialFrameFit.Of(ImageSource.Open(fileName), context.Scene.FrameSize.Value), cancellationToken),
                FileSourceKind.Video => InitialFrameFit.Video,
                _ => FrameFit.None,
            };
            return ElementSourcePreflightResult.Ready(new FilePreflight(kind, hasAudio, fit), layers);
        }

        public async ValueTask<ElementSourceMaterializationResult> MaterializeAsync(
            ElementSourceMaterializationContext context,
            IElementSourcePreflight preflight,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (preflight is CompositionPreflight composition)
            {
                // Its elements stay where the composition puts them: it is the page of the scene's own time.
                HtmlCompositionImport import = composition.Import;
                return ElementSourceMaterializationResult.Materialized(
                    new ElementMaterialization(
                        import.Elements[0],
                        import.Elements.Skip(1),
                        import.Groups)
                    {
                        KeepsArrangement = true
                    });
            }

            if (preflight is ScenePreflight placed)
            {
                return ElementSourceMaterializationResult.Materialized(MaterializeScene(context, placed));
            }

            if (preflight is not FilePreflight filePreflight)
            {
                return ElementSourceMaterializationResult.Rejected(
                    new InvalidElementMaterializationFailure(
                        "The file source handler received preflight state from another handler."));
            }

            string fileName = ((ElementSource.File)context.Description.Source).FileName;
            FrameFit fit = filePreflight.Fit;
            // What is sized by the frame is in the middle of it, wherever on the preview it was dropped.
            ElementDescription picture = fit == FrameFit.None ? context.Description : context.Description with { Position = null };
            var resources = new List<ElementMaterializationResource>();
            try
            {
                switch (filePreflight.Kind)
                {
                    case FileSourceKind.Image:
                        Element imageElement = CreateElementFor<SourceImage>(
                            picture,
                            fileName,
                            out SourceImage sourceImage);
                        sourceImage.Source.Value = ImageSource.Open(fileName);
                        sourceImage.FrameFit.Value = fit;
                        return ElementSourceMaterializationResult.Materialized(
                            new ElementMaterialization(imageElement));

                    case FileSourceKind.Video:
                        Element videoElement = CreateElementFor<SourceVideo>(
                            picture,
                            fileName,
                            out SourceVideo sourceVideo);
                        VideoSource video = VideoSource.Open(fileName);
                        sourceVideo.Source.Value = video;
                        sourceVideo.FrameFit.Value = fit;
                        TimeRange? chosen = null;
                        TrackDurationResource(
                            videoElement,
                            () => video.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = owner.Decoders }),
                            resource =>
                            {
                                // The file may have been replaced since.
                                if (context.Description.SourceRange is var (time, frames, rate) && !resource.IsOffline
                                    && resource.FrameRate == rate && Beutl.Editor.Services.VideoFileRange.CountFrames(resource) == frames)
                                {
                                    chosen = time;
                                }

                                return !resource.IsOffline && resource.Duration > MediaTime.Zero
                                    ? resource.Duration
                                    : null;
                            },
                            resources);
                        if (chosen is { } part)
                        {
                            sourceVideo.OffsetPosition.Value = part.Start;
                            videoElement.Length.Value = part.Duration;
                        }

                        if (!filePreflight.HasAudio)
                        {
                            return ElementSourceMaterializationResult.Materialized(
                                new ElementMaterialization(videoElement, resources: resources));
                        }

                        Element soundElement = CreateElementFor<SourceSound>(
                            context.Description,
                            fileName,
                            out SourceSound sourceSound);
                        soundElement.ZIndex.Value++;
                        owner.BeforeCompanionAudioMaterialization?.Invoke();
                        SoundSource sound = SoundSource.Open(fileName);
                        sourceSound.Source.Value = sound;
                        TrackDurationResource(
                            soundElement,
                            () => sound.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = owner.Decoders }),
                            resource => resource.Duration > MediaTime.Zero ? resource.Duration : null,
                            resources);
                        if (chosen is { } heard)
                        {
                            sourceSound.OffsetPosition.Value = heard.Start;
                            soundElement.Length.Value = heard.Duration;
                        }

                        return ElementSourceMaterializationResult.Materialized(
                            new ElementMaterialization(
                                videoElement,
                                [soundElement],
                                [ImmutableHashSet.Create(videoElement.Id.Value, soundElement.Id.Value)],
                                resources)
                            {
                                KeepsArrangement = true,
                                KeepsStart = true
                            });

                    case FileSourceKind.Audio:
                        Element audioElement = CreateElementFor<SourceSound>(
                            context.Description,
                            fileName,
                            out SourceSound sourceAudio);
                        SoundSource audio = SoundSource.Open(fileName);
                        sourceAudio.Source.Value = audio;
                        TrackDurationResource(
                            audioElement,
                            () => audio.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = owner.Decoders }),
                            resource => resource.Duration > MediaTime.Zero ? resource.Duration : null,
                            resources);
                        return ElementSourceMaterializationResult.Materialized(
                            new ElementMaterialization(audioElement, resources: resources));

                    default:
                        return ElementSourceMaterializationResult.Rejected(
                            new UnsupportedElementSourceFailure(typeof(ElementSource.File)));
                }
            }
            catch (Exception materializationFailure)
            {
                List<Exception>? cleanupFailures = null;
                for (int i = resources.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        await resources[i].DisposeAsync();
                    }
                    catch (Exception cleanupFailure)
                    {
                        (cleanupFailures ??= []).Add(cleanupFailure);
                    }
                }

                if (cleanupFailures is null)
                    throw;
                throw new AggregateException([materializationFailure, .. cleanupFailures]);
            }
        }
    }

    // Reads the composition and makes its elements, which can be done off the UI thread: nothing of them is in a scene yet.
    private async ValueTask<ElementSourcePreflightResult> PreflightCompositionAsync(
        string fileName, CancellationToken cancellationToken)
    {
        try
        {
            // The images and the videos are laid out as the page lays them out, which the browser says; the scene is the size of the
            // page when the composition does not say.
            var services = new HtmlCompositionServices(
                path => HtmlCompositionFiles.GetMediaLength(Decoders, path),
                (path, kind) => HtmlCompositionFiles.GetMediaSize(Decoders, path, kind),
                Decoders.HtmlPages,
                (_context.Scene.FrameSize.Value.Width, _context.Scene.FrameSize.Value.Height),
                HtmlCompositionFiles.IsAnimatedImage);
            HtmlCompositionImport import = await Task.Run(
                () => HtmlCompositionImporter.Prepare(fileName, services, cancellationToken),
                cancellationToken);
            if (import.Plan.Composition.Clips.Count == 0)
            {
                return ElementSourcePreflightResult.Rejected(
                    new UnsupportedElementSourceFailure(
                        typeof(ElementSource.File),
                        $"The HTML file '{fileName}' has no timed clips; add it as an HTML page."));
            }

            if (import.Plan.LayoutNotes is { Count: > 0 } layoutNotes)
            {
                // What of the page's own layout an image or a video does not keep, which the person would otherwise find out by looking.
                string title = Path.GetFileName(fileName);
                string message = string.Format(Strings.HtmlCompositionLayoutNotesFormat, string.Join(" ", layoutNotes));
                Avalonia.Threading.Dispatcher.UIThread.Post(
                    () => _context.GetRequiredService<INotificationService>().ShowInformation(title, message));
            }

            return ElementSourcePreflightResult.Ready(
                new CompositionPreflight(import),
                import.Elements.Select(element => element.ZIndex.Value).Distinct());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ElementSourcePreflightResult.Rejected(
                new ElementSourcePreflightFailure($"The HTML file '{fileName}' could not be read.", ex));
        }
    }

    private enum FileSourceKind
    {
        Unsupported,
        Image,
        Video,
        Audio,
    }

    private enum MediaProbeState
    {
        Opened,
        Unsupported,
        Unavailable,
    }

    private readonly record struct MediaProbe(MediaProbeState State, bool HasVideo, bool HasAudio);

    private sealed record StatelessPreflight : IElementSourcePreflight
    {
        public static StatelessPreflight Instance { get; } = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // The elements of a composition, made when it was read.
    private sealed record CompositionPreflight(HtmlCompositionImport Import) : IElementSourcePreflight
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed record FilePreflight(
        FileSourceKind Kind,
        bool HasAudio,
        FrameFit Fit) : IElementSourcePreflight
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // The set the template created, and how far its elements move to the place found for them.
    private sealed record ElementSetPreflight(
        ElementSet Set,
        MediaTime StartOffset,
        int LayerOffset) : IElementSourcePreflight
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
