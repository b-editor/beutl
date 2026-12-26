using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;

namespace Beutl.Testing.Headless;

// Holds the time that motion follows still, so that a test sees every frame of it: the UI thread's animation clock and the
// compositor's move by one 60 Hz frame per NextFrame, however long the machine takes to draw it.
//
// Avalonia has no clock to swap in, so this stops the Stopwatches behind the two. Dispose lets them run again.
public sealed class FrameClock : IDisposable
{
    public static readonly TimeSpan Frame = TimeSpan.FromSeconds(1 / 60d);

    private static readonly FieldInfo s_elapsed = Field(typeof(Stopwatch), "_elapsed");
    private static readonly FieldInfo s_isRunning = Field(typeof(Stopwatch), "_isRunning");

    private readonly TopLevel _topLevel;
    private readonly Stopwatch[] _watches;

    public FrameClock(TopLevel topLevel)
    {
        _topLevel = topLevel;
        Type mediaContext = typeof(Visual).Assembly.GetType("Avalonia.Media.MediaContext", throwOnError: true)!;
        object context = Property(mediaContext, "Instance").GetValue(null)!;
        Compositor compositor = ElementComposition.GetElementVisual(topLevel)?.Compositor
            ?? throw new InvalidOperationException("The top level is not shown.");
        object server = Property(typeof(Compositor), "Server").GetValue(compositor)!;
        _watches =
        [
            (Stopwatch)Field(mediaContext, "_time").GetValue(context)!,
            (Stopwatch)Property(server.GetType(), "Clock").GetValue(server)!,
        ];
        foreach (Stopwatch watch in _watches)
            watch.Stop();
    }

    // Draws the frames that the motion under way still takes, for a test that looks at what comes of it.
    public static void SkipMotion(TopLevel topLevel)
    {
        using var clock = new FrameClock(topLevel);
        clock.Advance(TimeSpan.FromMilliseconds(500));
    }

    // Draws the next frame.
    public void NextFrame()
    {
        foreach (Stopwatch watch in _watches)
        {
            Debug.Assert(!watch.IsRunning);
            s_elapsed.SetValue(watch, watch.ElapsedTicks + (long)(Frame.TotalSeconds * Stopwatch.Frequency));
        }

        // Where the last frame changed nothing, as a transition's first one does, the next waits for a timer of its own. A
        // callback asked for brings it now.
        _topLevel.RequestAnimationFrame(static _ => { });
        HeadlessTestHelpers.Render();
    }

    // Draws the frames that fall in the given time.
    public void Advance(TimeSpan time)
    {
        for (TimeSpan at = TimeSpan.Zero; at < time; at += Frame)
            NextFrame();
    }

    public void Dispose()
    {
        foreach (Stopwatch watch in _watches)
            watch.Start();
    }

    private const BindingFlags Members =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    private static FieldInfo Field(Type type, string name) =>
        type.GetField(name, Members) ?? throw new MissingFieldException(type.FullName, name);

    private static PropertyInfo Property(Type type, string name) =>
        type.GetProperty(name, Members) ?? throw new MissingMemberException(type.FullName, name);
}
