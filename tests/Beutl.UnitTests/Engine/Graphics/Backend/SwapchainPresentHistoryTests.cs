using Beutl.Graphics.Backend.Vulkan;

namespace Beutl.UnitTests.Engine.Graphics.Backend;

// When the render-finished semaphores of VulkanSwapchainRenderer may be destroyed, and which fence each acquire gets
// (#5428). The helpers do what the renderer's DeviceCalls do, with handles the test makes in place of a device.
[TestFixture]
public class SwapchainPresentHistoryTests
{
    private FakeDevice _device = null!;
    private SwapchainPresentHistory _history = null!;

    [SetUp]
    public void SetUp()
    {
        _device = new FakeDevice();
        _history = new SwapchainPresentHistory(
            _device.IsSignaled,
            _device.Reset,
            _device.DestroyFence,
            _device.DestroySemaphore
        );
    }

    // Rapid resizing can recreate the swapchain twice before the new one presents. Nothing proves the presents to the
    // first one done by then, so the semaphores they waited on stay.
    [Test]
    public void TwoRecreationsBeforeTheNewSwapchainPresentsDestroyNoSemaphoreAPresentWaitedOn()
    {
        ulong[] first = Recreate(3);
        Acquire(0);
        Present(0);
        Acquire(1);
        Present(1);

        ulong[] second = Recreate(3);
        Recreate(3);

        // Every acquire has signaled, which proves nothing: no image was acquired again after its present.
        SignalAll();
        _history.Collect();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_device.LiveSemaphores, Does.Contain(first[0]).And.Contain(first[1]), "waited on by presents");
            Assert.That(
                _device.DestroyedSemaphores,
                Is.EquivalentTo(new[] { first[2], second[0], second[1], second[2] }),
                "waited on by none"
            );
        }
    }

    // Image 0 of the new swapchain is acquired again after its first present. Once that acquire's fence signals, that
    // present is done, and so is every present before it, those to the old swapchain included.
    [Test]
    public void AReplacedSwapchainsSemaphoresGoOnceAnAcquireProvesALaterPresentDone()
    {
        ulong[] old = Recreate(2);
        Acquire(0);
        Present(0);

        ulong[] current = Recreate(2);
        Acquire(0);
        Present(0);
        Acquire(1);
        Present(1);
        ulong proof = Acquire(0);

        SignalAllBut(proof);
        _history.Collect();
        Assert.That(_device.LiveSemaphores, Does.Contain(old[0]), "before the acquire of image 0 signals");

        _device.SignaledFences.Add(proof);
        _history.Collect();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_device.LiveSemaphores, Does.Not.Contain(old[0]));
            Assert.That(_device.LiveSemaphores, Is.SupersetOf(current), "the current swapchain's");
        }
    }

    // The renderer recreates the swapchain as soon as a present returns VK_ERROR_OUT_OF_DATE_KHR, whose wait on the
    // semaphore still runs (vkQueuePresentKHR), and draws the frame again into the new swapchain, whose present can be
    // out of date too.
    [Test]
    public void AnOutOfDatePresentsSemaphoreStaysUntilALaterPresentIsProvenDone()
    {
        ulong[] first = Recreate(2);
        Acquire(1);
        Assert.That(Present(1), Is.EqualTo(first[1]), "the semaphore of the image presented");

        ulong[] second = Recreate(2);
        Acquire(0);
        Present(0);

        ulong[] third = Recreate(2);
        Acquire(0);
        Present(0);
        Acquire(1);
        Present(1);
        ulong proof = Acquire(0);

        SignalAllBut(proof);
        _history.Collect();
        Assert.That(_device.LiveSemaphores, Does.Contain(first[1]).And.Contain(second[0]), "before the proof");

        _device.SignaledFences.Add(proof);
        _history.Collect();
        Assert.That(_device.LiveSemaphores, Is.EquivalentTo(third), "after it");
    }

    // A paused preview resized again and again presents nothing in between, and keeps no more than the current
    // swapchain's semaphores and those presents waited on.
    [Test]
    public void SemaphoresNoPresentWaitedOnAreDestroyedAtOnce()
    {
        ulong[] first = Recreate(3);
        Acquire(2);
        Present(2);

        Recreate(3);
        Assert.That(_device.DestroyedSemaphores, Is.EquivalentTo(new[] { first[0], first[1] }));

        ulong[] last = [];
        for (int i = 0; i < 100; i++)
            last = Recreate(3);

        Assert.That(_device.LiveSemaphores, Is.EquivalentTo(new[] { first[2], last[0], last[1], last[2] }));
    }

    // vkAcquireNextImageKHR takes only an unsignaled fence that no unfinished acquire holds, which TakeFence checks.
    [Test]
    public void AnAcquiresFenceIsHandedOutAgainOnlyOnceItHasSignaledAndBeenReset()
    {
        Recreate(3);
        ulong first = Acquire(0);
        ulong second = Acquire(1);
        Assert.That(second, Is.Not.EqualTo(first), "the first acquire's fence had not signaled");

        _device.SignaledFences.Add(first);
        ulong third = Acquire(2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(third, Is.EqualTo(first));
            Assert.That(_device.ResetFences, Is.EqualTo(new[] { first }));
            Assert.That(_device.LiveFences, Has.Count.EqualTo(2));
        }
    }

    // An acquire that returns VK_ERROR_OUT_OF_DATE_KHR leaves its fence unsignaled for good. Waiting for it would keep
    // that fence from every later acquire and hold teardown for its whole timeout.
    [Test]
    public void AFailedAcquiresFenceIsFreeAtOnceAndHoldsUpNothing()
    {
        ulong[] old = Recreate(2);
        Acquire(0);
        Present(0);
        ulong failed = FailAcquire();
        Assert.That(_history.PendingFences, Does.Not.Contain(failed), "what teardown waits on");

        Recreate(2);
        Assert.That(Acquire(0), Is.EqualTo(failed), "the next acquire takes it");
        Present(0);
        Acquire(1);
        Present(1);
        _device.SignaledFences.Add(Acquire(0));
        _history.Collect();

        // The old swapchain's acquire has not signaled, and holds up no other.
        Assert.That(_device.LiveSemaphores, Does.Not.Contain(old[0]));
    }

    // Image 0 of a new swapchain is another image than image 0 of the one it replaced, so its first acquire proves
    // nothing about a present to the old one, even though the presentation engine hands it over at once.
    [Test]
    public void AnAcquireFromANewSwapchainProvesNothingAboutTheSameIndexOfTheOldOne()
    {
        ulong[] first = Recreate(2);
        Acquire(0);
        Present(0);

        ulong[] second = Recreate(2);
        Acquire(0);
        Present(0);

        Recreate(2);
        Acquire(0);
        SignalAll();
        _history.Collect();

        Assert.That(_device.LiveSemaphores, Does.Contain(first[0]).And.Contain(second[0]));
    }

    // Teardown waits on the fences of acquires not seen signaled, then destroys whatever is left.
    [Test]
    public void ReleaseDestroysEverySemaphoreAndFence()
    {
        Recreate(2);
        ulong signaled = Acquire(0);
        Present(0);
        Recreate(3);
        ulong pending = Acquire(1);
        Present(1);
        FailAcquire();
        _device.SignaledFences.Add(signaled);
        _history.Collect();

        Assert.That(_history.PendingFences, Is.EqualTo(new[] { pending }), "what teardown waits on");

        _history.Release();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_device.LiveSemaphores, Is.Empty);
            Assert.That(_device.LiveFences, Is.Empty);
            Assert.That(_history.PendingFences, Is.Empty);
        }
    }

    // What the renderer does for a new swapchain: makes a semaphore for each image and hands them over.
    private ulong[] Recreate(int imageCount)
    {
        _history.Collect();
        ulong[] semaphores = _device.CreateSemaphores(imageCount);
        _history.ReplaceSemaphores(semaphores);
        return semaphores;
    }

    // An acquire that gets image imageIndex of the current swapchain.
    private ulong Acquire(uint imageIndex)
    {
        ulong fence = TakeFence();
        _history.Acquired(fence, imageIndex);
        return fence;
    }

    // An acquire that gets no image, as one from an out-of-date swapchain.
    private ulong FailAcquire()
    {
        ulong fence = TakeFence();
        _history.AcquireFailed(fence);
        return fence;
    }

    private ulong TakeFence()
    {
        _history.Collect();
        ulong fence = _history.TryTakeFence(out ulong free) ? free : _device.CreateFence();
        Assert.That(_device.SignaledFences, Does.Not.Contain(fence), "a signaled fence was handed out");
        Assert.That(_history.PendingFences, Does.Not.Contain(fence), "a fence an acquire holds was handed out");
        return fence;
    }

    private ulong Present(uint imageIndex) => _history.RecordPresent(imageIndex);

    // The presentation engine hands over every image acquired so far.
    private void SignalAll() => _device.SignaledFences.UnionWith(_history.PendingFences);

    private void SignalAllBut(ulong fence)
    {
        SignalAll();
        _device.SignaledFences.Remove(fence);
    }

    // Makes handles, signals fences when told, and fails the test on what Vulkan forbids that it can see: destroying a
    // handle twice or one it never made, and resetting a fence that is gone.
    private sealed class FakeDevice
    {
        private ulong _nextHandle = 1;

        public HashSet<ulong> LiveSemaphores { get; } = [];

        public HashSet<ulong> LiveFences { get; } = [];

        public HashSet<ulong> SignaledFences { get; } = [];

        public List<ulong> DestroyedSemaphores { get; } = [];

        public List<ulong> ResetFences { get; } = [];

        public ulong[] CreateSemaphores(int count)
        {
            var semaphores = new ulong[count];
            for (int i = 0; i < count; i++)
            {
                semaphores[i] = _nextHandle++;
                LiveSemaphores.Add(semaphores[i]);
            }

            return semaphores;
        }

        public ulong CreateFence()
        {
            ulong fence = _nextHandle++;
            LiveFences.Add(fence);
            return fence;
        }

        public bool IsSignaled(ulong fence) => SignaledFences.Contains(fence);

        public void Reset(ulong fence)
        {
            Assert.That(LiveFences, Does.Contain(fence), $"fence {fence} was reset after it was destroyed");
            SignaledFences.Remove(fence);
            ResetFences.Add(fence);
        }

        public void DestroySemaphore(ulong semaphore)
        {
            Assert.That(LiveSemaphores.Remove(semaphore), Is.True, $"semaphore {semaphore} was destroyed twice");
            DestroyedSemaphores.Add(semaphore);
        }

        public void DestroyFence(ulong fence)
        {
            Assert.That(LiveFences.Remove(fence), Is.True, $"fence {fence} was destroyed twice");
            SignaledFences.Remove(fence);
        }
    }
}
