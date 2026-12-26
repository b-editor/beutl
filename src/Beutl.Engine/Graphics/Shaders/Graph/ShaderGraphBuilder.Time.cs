namespace Beutl.Graphics.Shaders;

/// <summary>One recorded simulation update. Time is the end of the step; Delta is positive.</summary>
public readonly record struct ShaderTimeStep(int Index, TimeSpan Time, TimeSpan Delta);

public sealed partial class ShaderGraphBuilder
{
    /// <summary>Records a finite sequence of updates. Each callback runs now and returns the next virtual state.</summary>
    /// <remarks>Use the index in resource and pass names. Callbacks and mutable author state are never retained.</remarks>
    public T Repeat<T>(int count, T initial, Func<ShaderGraphBuilder, T, int, T> record)
    {
        EnsureRecording();
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentNullException.ThrowIfNull(record);
        T state = initial;
        for (int index = 0; index < count; index++)
            state = record(this, state, index);
        return state;
    }

    /// <summary>Records deterministic history from an initialized state to a requested time.</summary>
    /// <remarks>
    /// Every recording initializes again at resetTime, then records fixed steps and, if needed, a shorter
    /// final step. At or before resetTime only initialization runs. Seeking and repeated renders therefore
    /// never consume a previously previewed frame. Change resetTime or initialization data to reset history.
    /// Source is the current request's image, not a past video frame; record time-dependent inputs in each
    /// update when the simulation needs them. The callbacks run only during recording.
    /// </remarks>
    public T Replay<T>(
        TimeSpan time,
        TimeSpan step,
        Func<ShaderGraphBuilder, T> initialize,
        Func<ShaderGraphBuilder, T, ShaderTimeStep, T> update,
        TimeSpan resetTime = default
    )
    {
        EnsureRecording();
        ArgumentNullException.ThrowIfNull(initialize);
        ArgumentNullException.ThrowIfNull(update);
        IEnumerable<ShaderTimeStep> steps = ReplaySteps(time, step, resetTime);
        T state = initialize(this);
        foreach (ShaderTimeStep current in steps)
            state = update(this, state, current);
        return state;
    }

    /// <summary>The updates <see cref="Replay"/> records: fixed steps from resetTime, and, if needed, a shorter final one.</summary>
    internal static IEnumerable<ShaderTimeStep> ReplaySteps(TimeSpan time, TimeSpan step, TimeSpan resetTime = default)
    {
        long count = CountReplaySteps(time, step, resetTime, out long ticks);
        if (count > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(time));
        return Enumerate();

        IEnumerable<ShaderTimeStep> Enumerate()
        {
            long elapsed = 0;
            for (int index = 0; index < count; index++)
            {
                long delta = Math.Min(step.Ticks, ticks - elapsed);
                elapsed += delta;
                yield return new(
                    index,
                    TimeSpan.FromTicks(checked(resetTime.Ticks + elapsed)),
                    TimeSpan.FromTicks(delta)
                );
            }
        }
    }

    // How many updates ReplaySteps gives, which a caller that stores them by index sizes its array by.
    internal static long CountReplaySteps(TimeSpan time, TimeSpan step, TimeSpan resetTime, out long ticks)
    {
        if (step.Ticks <= 0)
            throw new ArgumentOutOfRangeException(nameof(step));
        ticks = time > resetTime ? checked(time.Ticks - resetTime.Ticks) : 0;
        return ticks / step.Ticks + (ticks % step.Ticks == 0 ? 0 : 1);
    }
}
