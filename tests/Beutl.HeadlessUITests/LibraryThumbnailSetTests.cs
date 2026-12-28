using Avalonia.Headless.NUnit;

using Beutl.Controls;
using Beutl.Editor.Components.LibraryThumbnails;
using Beutl.Editor.Services.LibraryThumbnails;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Services;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The set draws what views ask for, keeps what it shows across a refresh until it is drawn again, and frees frames
// no one plays. The drawing is stood in for here, so no GPU is needed.
[TestFixture]
public class LibraryThumbnailSetTests
{
    private sealed class FakeRenderer
    {
        public List<(Type Type, bool StillOnly)> Calls { get; } = [];

        public Task<LibraryThumbnailSheet?> Render(
            Type type, LibraryThumbnailSubject? subject, bool stillOnly, CancellationToken cancellationToken)
        {
            Calls.Add((type, stillOnly));
            LibraryThumbnailLayout layout = LibraryThumbnailRenderer.GetLayout(type)!;
            PixelSize size = stillOnly ? LibraryThumbnailLayout.FrameSize : layout.SheetSize;
            var bitmap = new Bitmap(size.Width, size.Height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul);
            return Task.FromResult<LibraryThumbnailSheet?>(new LibraryThumbnailSheet(bitmap, layout));
        }
    }

    private static Task<LibraryThumbnailSubject?> Capture(CancellationToken cancellationToken)
        => Task.FromResult<LibraryThumbnailSubject?>(null);

    private static Task Idle(LibraryThumbnailSet set)
    {
        return HeadlessTestHelpers.WaitUntilAsync(() => set.Idle.IsCompleted);
    }

    [AvaloniaTest]
    public async Task Only_what_is_asked_for_is_drawn_and_a_still_alone_is_drawn_on_its_own()
    {
        var renderer = new FakeRenderer();
        using var set = new LibraryThumbnailSet(null, renderer.Render);
        IAnimatedThumbnailSource blur = set.GetSource(typeof(Blur))!;
        IAnimatedThumbnailSource wipe = set.GetSource(typeof(WipeTransition))!;
        await Idle(set);
        Assert.That(renderer.Calls, Is.Empty, "Nothing is drawn before a view asks.");

        using IDisposable request = blur.RequestStill();
        await HeadlessTestHelpers.WaitUntilAsync(() => blur.Still != null);
        await Idle(set);

        Assert.Multiple(() =>
        {
            Assert.That(renderer.Calls, Is.EqualTo(new[] { (typeof(Blur), true) }));
            Assert.That(blur.Frames, Is.Null);
            Assert.That(wipe.Still, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task Playing_draws_every_frame_and_starts_at_the_still()
    {
        var renderer = new FakeRenderer();
        using var set = new LibraryThumbnailSet(null, renderer.Render);
        IAnimatedThumbnailSource source = set.GetSource(typeof(Blur))!;

        using IDisposable still = source.RequestStill();
        using IDisposable frames = source.RequestFrames();
        await HeadlessTestHelpers.WaitUntilAsync(() => source.Frames != null);

        LibraryThumbnailLayout layout = LibraryThumbnailRenderer.GetLayout(typeof(Blur))!;
        Assert.Multiple(() =>
        {
            Assert.That(renderer.Calls, Does.Contain((typeof(Blur), false)));
            Assert.That(source.Still, Is.Not.Null);
            Assert.That(source.Frames!.Count, Is.EqualTo(layout.FrameCount));
            Assert.That(source.Frames.FirstIndex, Is.EqualTo(layout.StillIndex));
        });
    }

    [AvaloniaTest]
    public async Task A_refresh_captures_again_and_keeps_the_still_until_it_is_drawn_again()
    {
        // The second capture waits until the still has been looked at. With a capture and a drawing that finish at
        // once, the whole drawing could otherwise end inside Refresh, whenever its Task.Run finished first (#4253).
        var renderer = new FakeRenderer();
        var recapture = new TaskCompletionSource<LibraryThumbnailSubject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int captures = 0;
        Task<LibraryThumbnailSubject?> CaptureAgainWhenAllowed(CancellationToken cancellationToken)
            => ++captures == 1 ? Task.FromResult<LibraryThumbnailSubject?>(null) : recapture.Task;

        using var set = new LibraryThumbnailSet(CaptureAgainWhenAllowed, renderer.Render);
        IAnimatedThumbnailSource source = set.GetSource(typeof(Blur))!;
        using IDisposable request = source.RequestStill();
        await HeadlessTestHelpers.WaitUntilAsync(() => source.Still != null);
        await Idle(set);
        Avalonia.Media.IImage first = source.Still!;

        set.Refresh();
        await HeadlessTestHelpers.WaitUntilAsync(() => captures == 2);
        Assert.That(source.Still, Is.SameAs(first), "The still stays until it is drawn again.");

        recapture.SetResult(null);
        await HeadlessTestHelpers.WaitUntilAsync(() => !ReferenceEquals(source.Still, first));
        await Idle(set);

        Assert.Multiple(() =>
        {
            Assert.That(captures, Is.EqualTo(2));
            Assert.That(renderer.Calls.Count(call => call.Type == typeof(Blur)), Is.EqualTo(2));
        });
    }

    [AvaloniaTest]
    public async Task A_thumbnail_off_screen_is_drawn_again_only_once_it_is_asked_for()
    {
        var renderer = new FakeRenderer();
        using var set = new LibraryThumbnailSet(Capture, renderer.Render);
        IAnimatedThumbnailSource source = set.GetSource(typeof(Blur))!;
        IDisposable request = source.RequestStill();
        await HeadlessTestHelpers.WaitUntilAsync(() => source.Still != null);
        await Idle(set);
        request.Dispose();

        set.Refresh();
        await Idle(set);
        Assert.That(renderer.Calls, Has.Count.EqualTo(1));

        using IDisposable again = source.RequestStill();
        await HeadlessTestHelpers.WaitUntilAsync(() => renderer.Calls.Count == 2);
    }

    // An object is shown alone, so it does not wait for the preview's frame and stays as it is when that changes.
    [AvaloniaTest]
    public async Task An_object_is_drawn_without_the_content()
    {
        var renderer = new FakeRenderer();
        var captured = new TaskCompletionSource<LibraryThumbnailSubject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int captures = 0;
        using var set = new LibraryThumbnailSet(
            _ =>
            {
                captures++;
                return captured.Task;
            }, renderer.Render);
        IAnimatedThumbnailSource shape = set.GetSource(typeof(RectShape))!;
        using IDisposable request = shape.RequestStill();
        await HeadlessTestHelpers.WaitUntilAsync(() => shape.Still != null);
        await Idle(set);
        Assert.That(captures, Is.Zero);

        IAnimatedThumbnailSource blur = set.GetSource(typeof(Blur))!;
        using IDisposable another = blur.RequestStill();
        await HeadlessTestHelpers.WaitUntilAsync(() => captures == 1);
        captured.SetResult(null);
        await HeadlessTestHelpers.WaitUntilAsync(() => blur.Still != null);
        await Idle(set);
        set.Refresh();
        await HeadlessTestHelpers.WaitUntilAsync(() => renderer.Calls.Count(call => call.Type == typeof(Blur)) == 2);
        await Idle(set);

        Assert.That(renderer.Calls.Count(call => call.Type == typeof(RectShape)), Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task Only_a_few_frames_no_one_plays_stay_drawn()
    {
        var renderer = new FakeRenderer();
        using var set = new LibraryThumbnailSet(null, renderer.Render);
        Type[] types =
        [
            typeof(Blur), typeof(Sharpen), typeof(Bloom), typeof(Bokeh), typeof(HueRotate), typeof(Invert),
        ];
        var sources = new List<IAnimatedThumbnailSource>();
        foreach (Type type in types)
        {
            IAnimatedThumbnailSource source = set.GetSource(type)!;
            using (source.RequestFrames())
            {
                await HeadlessTestHelpers.WaitUntilAsync(() => source.Frames != null);
            }

            sources.Add(source);
        }

        Assert.Multiple(() =>
        {
            Assert.That(sources.Count(source => source.Frames != null), Is.EqualTo(LibraryThumbnailSet.MaxIdleSheets));
            Assert.That(sources[0].Frames, Is.Null, "The least recently played drop their frames first.");
            Assert.That(sources[^1].Frames, Is.Not.Null);
            Assert.That(sources.All(source => source.Still != null), "Stills stay.");
        });
    }

    [AvaloniaTest]
    public void Types_without_a_thumbnail_have_no_source()
    {
        using var set = new LibraryThumbnailSet(null, new FakeRenderer().Render);
        Assert.Multiple(() =>
        {
            Assert.That(set.GetSource(typeof(Beutl.Audio.Effects.DelayEffect)), Is.Null);
            Assert.That(set.GetSource(typeof(FilterEffect)), Is.Null, "An abstract type cannot be drawn.");
            Assert.That(set.GetSource(typeof(Blur)), Is.SameAs(set.GetSource(typeof(Blur))));
        });
    }

    [AvaloniaTest]
    public async Task Configured_items_pass_their_factory_and_get_their_own_source()
    {
        var calls = new List<(Type Type, object? Instance)>();
        using var set = new LibraryThumbnailSet(null, (type, factory, subject, stillOnly, cancellationToken) =>
        {
            object? instance = factory?.Invoke();
            calls.Add((type, instance));
            LibraryThumbnailLayout layout = LibraryThumbnailRenderer.GetLayout(
                type, hasInstanceFactory: factory != null)!;
            PixelSize size = stillOnly ? LibraryThumbnailLayout.FrameSize : layout.SheetSize;
            var bitmap = new Bitmap(size.Width, size.Height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul);
            return Task.FromResult<LibraryThumbnailSheet?>(new LibraryThumbnailSheet(bitmap, layout));
        });
        var first = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.FilterEffect,
            typeof(Blur),
            "Configured blur",
            null,
            "Beutl.HeadlessUITests.Configured.Blur",
            () => new Blur { Sigma = { Value = new Size(12, 34) } });
        var second = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.FilterEffect,
            typeof(Blur),
            "Other configured blur",
            null,
            "Beutl.HeadlessUITests.Configured.OtherBlur",
            () => new Blur { Sigma = { Value = new Size(5, 6) } });

        IAnimatedThumbnailSource? source = set.GetSource(first, typeof(Blur));
        IAnimatedThumbnailSource? otherSource = set.GetSource(second, typeof(Blur));
        using var request = source!.RequestStill();
        await HeadlessTestHelpers.WaitUntilAsync(() => source.Still != null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(otherSource, Is.Not.Null);
            Assert.That(otherSource, Is.Not.SameAs(source));
            Assert.That(set.GetSource(first, typeof(Blur)), Is.SameAs(source));
            Assert.That(calls, Has.Count.EqualTo(1));
            Assert.That(calls[0].Type, Is.EqualTo(typeof(Blur)));
            Assert.That(((Blur)calls[0].Instance!).Sigma.Value, Is.EqualTo(new Size(12, 34)));

            // One that has no look of its own has none when it is configured either.
            var video = new SingleTypeLibraryItem(
                KnownLibraryItemFormats.EngineObject,
                typeof(SourceVideo),
                "Video",
                null,
                "Beutl.HeadlessUITests.Configured.Video",
                () => new SourceVideo());
            Assert.That(set.GetSource(video, typeof(SourceVideo)), Is.Null);
        }
    }

    [AvaloniaTest]
    public async Task Retaining_library_items_releases_sources_for_removed_configured_items()
    {
        var renderer = new FakeRenderer();
        using var set = new LibraryThumbnailSet(null, renderer.Render);
        var kept = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.FilterEffect, typeof(Blur), "Kept", null, "Beutl.Tests.Kept", () => new Blur());
        var removed = new SingleTypeLibraryItem(
            KnownLibraryItemFormats.FilterEffect, typeof(Blur), "Removed", null, "Beutl.Tests.Removed", () => new Blur());
        IAnimatedThumbnailSource keptSource = set.GetSource(kept, typeof(Blur))!;
        IAnimatedThumbnailSource removedSource = set.GetSource(removed, typeof(Blur))!;
        using var request = removedSource.RequestStill();
        await HeadlessTestHelpers.WaitUntilAsync(() => removedSource.Still != null);

        set.RetainItems([kept]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(set.GetSource(kept, typeof(Blur)), Is.SameAs(keptSource));
            Assert.That(removedSource.Still, Is.Null, "Releasing frees the removed preset's cached still.");
            Assert.That(set.GetSource(removed, typeof(Blur)), Is.Not.SameAs(removedSource));
        }
    }

    [AvaloniaTest]
    public async Task Disposing_frees_what_was_drawn()
    {
        var renderer = new FakeRenderer();
        var set = new LibraryThumbnailSet(null, renderer.Render);
        IAnimatedThumbnailSource source = set.GetSource(typeof(Blur))!;
        using IDisposable request = source.RequestStill();
        await HeadlessTestHelpers.WaitUntilAsync(() => source.Still != null);

        set.Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(source.Still, Is.Null);
            Assert.That(set.GetSource(typeof(Blur)), Is.Null);
        });
    }
}
