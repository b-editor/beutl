using Beutl.Audio.Composing;
using Beutl.Graphics.Rendering;

namespace Beutl;

/// <summary>
/// Makes the threads beside the one of the test late, as on a machine with too much to do, when
/// <c>BEUTL_TEST_SLOW_THREADS</c> is 1. A test that takes what another thread does for done, instead of waiting for
/// it, then fails most of the time and not once in a hundred runs.
/// </summary>
internal static class SlowThreads
{
    public static void StartIfRequested()
    {
        if (Environment.GetEnvironmentVariable("BEUTL_TEST_SLOW_THREADS") == "1")
            new Thread(Run) { IsBackground = true, Name = nameof(SlowThreads) }.Start();
    }

    private static void Run()
    {
        Threading.Dispatcher[] dispatchers = [RenderThread.Dispatcher, ComposeThread.Dispatcher];
        // The delays do not pile up in front of a thread that a test holds.
        var waiting = new int[dispatchers.Length];
        while (true)
        {
            TimeSpan busy = TimeSpan.FromMilliseconds(Random.Shared.Next(20, 150));
            for (int i = 0; i < dispatchers.Length; i++)
            {
                int index = i;
                if (Interlocked.Exchange(ref waiting[index], 1) == 1)
                    continue;

                dispatchers[index].Dispatch(() =>
                {
                    Volatile.Write(ref waiting[index], 0);
                    Thread.Sleep(busy);
                }, Threading.DispatchPriority.High);
            }

            for (int i = 0; i < Environment.ProcessorCount; i++)
                ThreadPool.UnsafeQueueUserWorkItem(static _ => Thread.Sleep(Random.Shared.Next(10, 40)), null);

            // Longer than the threads are held up, so that they get to their work now and then.
            Thread.Sleep(busy + TimeSpan.FromMilliseconds(Random.Shared.Next(10, 80)));
        }
    }
}
