namespace Beutl.Graphics.Backend.Vulkan;

/// <summary>
/// The render-finished semaphores of <see cref="VulkanSwapchainRenderer"/>, one for each swapchain image, and the fences
/// its acquires get, which tell when the presentation engine is done with a semaphore a present waited on. Handles are
/// opaque values and every Vulkan call goes through the delegates, so the rules hold without a device.
/// </summary>
/// <remarks>
/// <para>
/// Without VK_EXT_swapchain_maintenance1 no call says when the presentation engine has finished waiting on a present's
/// semaphore, and vkDeviceWaitIdle does not cover vkQueuePresentKHR. An acquire's fence does tell: once an acquire that
/// returned image i has signaled its fence, the presentation engine has handed image i back, so it is done with the
/// last present of image i on that swapchain, and with every present before that one, as it takes presents in order.
/// This follows the Khronos Vulkan-Samples swapchain_recreation sample, without its maintenance1 path.
/// </para>
/// <para>
/// On one swapchain, the semaphore of image i is signaled again only by a draw that waits on an acquire of image i, so
/// only after the presentation engine is done with it. A replaced swapchain's images are not acquired again, so its
/// semaphores that presents waited on stay until a present made after the replacement is known to be done. A semaphore
/// no present waited on goes at once.
/// </para>
/// </remarks>
internal sealed class SwapchainPresentHistory(
    Func<ulong, bool> isFenceSignaled,
    Action<ulong> resetFence,
    Action<ulong> destroyFence,
    Action<ulong> destroySemaphore
)
{
    // The current swapchain's semaphores by image, and the number of the last present of each image, 0 for none.
    private ulong[] _semaphores = [];
    private long[] _lastPresents = [];

    // How many presents have been recorded. A present's number is the count once it is recorded.
    private long _presents;

    // The number of the newest present known to be done, 0 for none.
    private long _donePresent;

    // Replaced swapchains' semaphores that presents waited on, oldest first, each with the number of the last present
    // recorded before its swapchain was replaced.
    private readonly Queue<(long ReplacedAfter, ulong[] Semaphores)> _retired = new();

    // Unsignaled fences for the next acquires.
    private readonly Stack<ulong> _freeFences = new();

    // The fences of acquires that got an image, until they are seen signaled, each with the number of the present it
    // then proves done, 0 for none.
    private readonly List<(ulong Fence, long Proves)> _pendingFences = [];

    /// <summary>The fences of acquires not seen signaled yet, which teardown waits on before destroying anything.</summary>
    public ulong[] PendingFences => [.. _pendingFences.Select(pending => pending.Fence)];

    /// <summary>The semaphore the draw into image <paramref name="imageIndex"/> signals for its present.</summary>
    public ulong RenderFinished(uint imageIndex) => _semaphores[imageIndex];

    /// <summary>
    /// Records a present of image <paramref name="imageIndex"/> and returns the semaphore it waits on. It is recorded
    /// before vkQueuePresentKHR, because whatever that returns the present can still wait on the semaphore: one the
    /// presentation engine rejects as out of date does.
    /// </summary>
    public ulong RecordPresent(uint imageIndex)
    {
        _lastPresents[imageIndex] = ++_presents;
        return _semaphores[imageIndex];
    }

    /// <summary>
    /// Takes the semaphores of a new swapchain, one for each image, and retires those of the swapchain it replaced: one
    /// no present waited on is destroyed at once, the others once a present made from now on is known to be done. The
    /// caller has waited for the device to be idle, so no draw is still signaling one.
    /// </summary>
    public void ReplaceSemaphores(ulong[] semaphores)
    {
        List<ulong>? waitedOn = null;
        for (int i = 0; i < _semaphores.Length; i++)
        {
            if (_lastPresents[i] == 0)
                destroySemaphore(_semaphores[i]);
            else
                (waitedOn ??= []).Add(_semaphores[i]);
        }

        if (waitedOn != null)
            _retired.Enqueue((_presents, [.. waitedOn]));

        // The new swapchain's images have presented nothing, whatever the same indices of the old one did.
        _semaphores = semaphores;
        _lastPresents = new long[semaphores.Length];
    }

    /// <summary>
    /// Takes an unsignaled fence for the next vkAcquireNextImageKHR, or returns false when none is free and the caller
    /// creates one.
    /// </summary>
    public bool TryTakeFence(out ulong fence) => _freeFences.TryPop(out fence);

    /// <summary>
    /// Records an acquire that got image <paramref name="imageIndex"/> of the current swapchain with
    /// <paramref name="fence"/>. The fence is not handed out again before it has signaled, which proves the last present
    /// of that image done.
    /// </summary>
    public void Acquired(ulong fence, uint imageIndex) => _pendingFences.Add((fence, _lastPresents[imageIndex]));

    /// <summary>
    /// Records an acquire that got no image. It leaves its fence untouched, so the fence is free again at once and
    /// nothing waits for it to signal.
    /// </summary>
    public void AcquireFailed(ulong fence) => _freeFences.Push(fence);

    /// <summary>
    /// Frees the fences that have signaled, counting the presents they prove done, then destroys the retired semaphores
    /// that a present made after their replacement proves free. It only asks whether fences have signaled, never waits.
    /// </summary>
    public void Collect()
    {
        for (int i = _pendingFences.Count - 1; i >= 0; i--)
        {
            (ulong fence, long proves) = _pendingFences[i];
            if (!isFenceSignaled(fence))
                continue;

            _donePresent = Math.Max(_donePresent, proves);
            // A fence that fails to reset stays pending, signaled, and teardown still destroys it.
            resetFence(fence);
            _pendingFences.RemoveAt(i);
            _freeFences.Push(fence);
        }

        while (_retired.TryPeek(out var retired) && retired.ReplacedAfter < _donePresent)
        {
            _retired.Dequeue();
            foreach (ulong semaphore in retired.Semaphores)
                destroySemaphore(semaphore);
        }
    }

    /// <summary>
    /// Destroys every semaphore and fence held. Teardown calls it once the device is idle, the pending fences have been
    /// waited on and the swapchain is destroyed, since no later acquire proves the last presents done.
    /// </summary>
    public void Release()
    {
        foreach (ulong semaphore in _semaphores)
            destroySemaphore(semaphore);

        while (_retired.TryDequeue(out var retired))
        {
            foreach (ulong semaphore in retired.Semaphores)
                destroySemaphore(semaphore);
        }

        while (_freeFences.TryPop(out ulong fence))
            destroyFence(fence);

        foreach ((ulong fence, _) in _pendingFences)
            destroyFence(fence);

        _pendingFences.Clear();
        _semaphores = [];
        _lastPresents = [];
    }
}
