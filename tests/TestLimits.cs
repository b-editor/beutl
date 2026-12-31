namespace Beutl;

/// <summary>The time limits that tests share.</summary>
internal static class TestLimits
{
    /// <summary>
    /// How long a test waits for something that has to happen, such as a signal, the end of a task or a state of the UI.
    /// Only a test that hangs gets there. A test host shares its machine with three others in CI and has been seen to
    /// stand still for seconds, so a limit that looks generous next to what the wait usually takes fails now and then.
    /// </summary>
    public static readonly TimeSpan Hang = TimeSpan.FromSeconds(60);

    /// <summary>Waits until the condition holds, for <see cref="Hang"/> at the most, and tells whether it does.</summary>
    public static Task<bool> UntilAsync(Func<bool> condition, int pollMilliseconds = 10)
        => UntilAsync(() => Task.FromResult(condition()), pollMilliseconds);

    /// <inheritdoc cref="UntilAsync(Func{bool}, int)"/>
    public static async Task<bool> UntilAsync(Func<Task<bool>> condition, int pollMilliseconds = 10)
    {
        long start = Environment.TickCount64;
        while (!await condition())
        {
            if (Environment.TickCount64 - start > Hang.TotalMilliseconds) return false;
            await Task.Delay(pollMilliseconds);
        }

        return true;
    }
}
