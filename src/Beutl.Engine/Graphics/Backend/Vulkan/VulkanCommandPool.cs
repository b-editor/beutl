using System.Collections.Concurrent;
using Silk.NET.Vulkan;

namespace Beutl.Graphics.Backend.Vulkan;

using Image = Silk.NET.Vulkan.Image;
using Semaphore = Silk.NET.Vulkan.Semaphore;

internal sealed unsafe class VulkanCommandPool : IDisposable
{
    private static readonly ScopedObservers<VulkanCommandPoolEvent> s_observers = new();
    private readonly VulkanDevice _vulkanDevice;
    private readonly Vk _vk;
    private readonly Device _device;
    private readonly Queue _graphicsQueue;
    private readonly uint _graphicsQueueFamilyIndex;
    private readonly CommandPool _commandPool;
    private readonly List<InFlightSubmission> _inFlightSubmissions = [];
    private readonly List<Action> _recordingReleases = [];
    // Only the creating thread touches the lists; a release from another thread, such as a finalizer, waits here.
    private readonly ConcurrentQueue<Action> _foreignReleases = new();
    private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;
    private CommandBuffer _recordingCommandBuffer;
    private Semaphore _submissionSemaphore;
    // Batches are numbered as they are submitted and complete in that order.
    private ulong _submittedSerial;
    private ulong _completedSerial;
    private bool _isRecording;
    private IVulkanRenderPassSuspension? _activeRenderPassOwner;
    private bool _hasPendingSemaphoreSignal;
    private bool _isCompletingSubmissions;
    private bool _disposed;

    public VulkanCommandPool(VulkanDevice device)
    {
        _vulkanDevice = device;
        _vk = device.Vk;
        _device = device.Device;
        _graphicsQueue = device.GraphicsQueue;
        _graphicsQueueFamilyIndex = device.GraphicsQueueFamilyIndex;

        _commandPool = CreateCommandPool();
    }

    internal static IDisposable Observe(Action<VulkanCommandPoolEvent> observer)
        => s_observers.Observe(observer);

    private CommandPool CreateCommandPool()
    {
        var createInfo = new CommandPoolCreateInfo
        {
            SType = StructureType.CommandPoolCreateInfo,
            QueueFamilyIndex = _graphicsQueueFamilyIndex,
            Flags = CommandPoolCreateFlags.ResetCommandBufferBit |
                    CommandPoolCreateFlags.TransientBit
        };

        CommandPool pool;
        var result = _vk.CreateCommandPool(_device, &createInfo, null, &pool);
        if (result != Result.Success)
        {
            throw new InvalidOperationException($"Failed to create command pool: {result}");
        }

        return pool;
    }

    private Fence CreateFence()
    {
        var createInfo = new FenceCreateInfo { SType = StructureType.FenceCreateInfo };

        Fence fence;
        var result = _vk.CreateFence(_device, &createInfo, null, &fence);
        if (result != Result.Success)
        {
            throw new InvalidOperationException($"Failed to create fence: {result}");
        }

        return fence;
    }

    private Semaphore CreateSemaphore()
    {
        var createInfo = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo };

        Semaphore semaphore;
        var result = _vk.CreateSemaphore(_device, &createInfo, null, &semaphore);
        if (result != Result.Success)
        {
            throw new InvalidOperationException($"Failed to create semaphore: {result}");
        }

        return semaphore;
    }

    public void RecordCommands(Action<CommandBuffer> record)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(record);
        if (_activeRenderPassOwner is { } owner)
        {
            RecordAroundTheRenderPassInstance(owner, record);
            return;
        }

        record(GetRecordingCommandBuffer());
    }

    /// <summary>
    /// Records <paramref name="record"/> onto the claimed batch outside the render pass instance, ending
    /// that instance first and beginning it again after when one is open.
    /// </summary>
    /// <remarks>
    /// Nothing is suspended when the batch is claimed but the instance is not open yet, or when an outer split
    /// already suspended it - in both cases the work simply joins the batch in place.
    /// </remarks>
    private void RecordAroundTheRenderPassInstance(IVulkanRenderPassSuspension owner, Action<CommandBuffer> record)
    {
        if (!owner.TrySuspend())
        {
            record(GetRecordingCommandBuffer());
            return;
        }

        try
        {
            record(GetRecordingCommandBuffer());
        }
        finally
        {
            owner.Resume();
        }
    }

    /// <summary>Rejects a caller that is about to record a render pass while another one owns the batch.</summary>
    /// <remarks>
    /// Separate from <see cref="BeginRenderPassScope"/> so a double begin fails before anything is recorded, while
    /// the batch is claimed only at the command that opens the pass, after the pass's own preparation barriers.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Another render pass already owns the batch.</exception>
    public void ThrowIfRenderPassActive()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_activeRenderPassOwner is not null)
        {
            throw new InvalidOperationException(
                "A render pass instance is already recording on this context's command buffer. Vulkan does "
                + "not allow one render pass inside another, so the active pass must end before the next "
                + "begins.");
        }
    }

    /// <summary>
    /// Claims the recording batch for one render pass instance, during which transfers and barriers cannot
    /// join it.
    /// </summary>
    /// <param name="owner">The render pass claiming the batch.</param>
    /// <remarks>
    /// Every pass on this context shares one command buffer, so a second pass is rejected here instead of reaching
    /// <c>vkCmdBeginRenderPass</c>, where it would invalidate the buffer the first pass is still recording into.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Another render pass already owns the batch.</exception>
    public void BeginRenderPassScope(IVulkanRenderPassSuspension owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ThrowIfRenderPassActive();
        _activeRenderPassOwner = owner;
    }

    /// <summary>Releases the recording batch claimed by <paramref name="owner"/>.</summary>
    /// <exception cref="InvalidOperationException"><paramref name="owner"/> does not own the batch.</exception>
    public void EndRenderPassScope(IVulkanRenderPassSuspension owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (!ReferenceEquals(_activeRenderPassOwner, owner))
        {
            throw new InvalidOperationException(
                "Only the render pass that claimed this context's command buffer can release it.");
        }

        _activeRenderPassOwner = null;
    }

    /// <summary>
    /// Records, submits, and waits for an isolated one-shot command buffer without consuming the
    /// open recording batch or retiring its deferred releases.
    /// </summary>
    /// <remarks>
    /// For Vulkan callbacks whose caller uses the resource as soon as they return. Queue order runs it after
    /// earlier submissions and before the still-open recording batch.
    /// </remarks>
    public void SubmitIsolatedCommands(Action<CommandBuffer> record)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(record);

        var allocInfo = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _commandPool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1,
        };

        CommandBuffer commandBuffer = default;
        Fence fence = default;
        bool commandBufferAllocated = false;
        try
        {
            Result result = _vk.AllocateCommandBuffers(_device, &allocInfo, &commandBuffer);
            if (result != Result.Success)
            {
                throw new InvalidOperationException(
                    $"Failed to allocate an isolated command buffer: {result}");
            }
            commandBufferAllocated = true;

            var beginInfo = new CommandBufferBeginInfo
            {
                SType = StructureType.CommandBufferBeginInfo,
                Flags = CommandBufferUsageFlags.OneTimeSubmitBit,
            };
            result = _vk.BeginCommandBuffer(commandBuffer, &beginInfo);
            if (result != Result.Success)
            {
                throw new InvalidOperationException(
                    $"Failed to begin an isolated command buffer: {result}");
            }

            record(commandBuffer);

            result = _vk.EndCommandBuffer(commandBuffer);
            if (result != Result.Success)
            {
                throw new InvalidOperationException(
                    $"Failed to end an isolated command buffer: {result}");
            }

            fence = CreateFence();
            var submitInfo = new SubmitInfo
            {
                SType = StructureType.SubmitInfo,
                CommandBufferCount = 1,
                PCommandBuffers = &commandBuffer,
            };
            result = _vk.QueueSubmit(_graphicsQueue, 1, &submitInfo, fence);
            if (result != Result.Success)
            {
                throw new InvalidOperationException(
                    $"Failed to submit an isolated command buffer: {result}");
            }
            RecordEvent(VulkanCommandPoolEvent.Submission);

            result = _vk.WaitForFences(_device, 1, &fence, Vk.True, ulong.MaxValue);
            if (result != Result.Success)
            {
                throw new InvalidOperationException(
                    $"Failed to wait for an isolated command buffer: {result}");
            }
            RecordEvent(VulkanCommandPoolEvent.FenceWait);
        }
        finally
        {
            if (fence.Handle != 0)
            {
                _vk.DestroyFence(_device, fence, null);
            }
            if (commandBufferAllocated)
            {
                _vk.FreeCommandBuffers(_device, _commandPool, 1, &commandBuffer);
            }
        }
    }

    public CommandBuffer GetRecordingCommandBuffer()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CollectCompletedSubmissions();

        if (_isRecording)
            return _recordingCommandBuffer;

        var allocInfo = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _commandPool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1
        };

        CommandBuffer commandBuffer;
        var result = _vk.AllocateCommandBuffers(_device, &allocInfo, &commandBuffer);
        if (result != Result.Success)
        {
            throw new InvalidOperationException($"Failed to allocate command buffer: {result}");
        }
        _recordingCommandBuffer = commandBuffer;

        var beginInfo = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.OneTimeSubmitBit
        };

        result = _vk.BeginCommandBuffer(_recordingCommandBuffer, &beginInfo);
        if (result != Result.Success)
        {
            _vk.FreeCommandBuffers(_device, _commandPool, 1, &commandBuffer);
            _recordingCommandBuffer = default;
            throw new InvalidOperationException($"Failed to begin command buffer: {result}");
        }

        _isRecording = true;
        return _recordingCommandBuffer;
    }

    /// <summary>Submits the recording batch and, when asked, waits for everything in flight.</summary>
    /// <remarks>
    /// A waiting caller is owed work recorded during an open render pass too, such as a readback's copy, so the
    /// instance is ended, the batch submitted, and the instance begun again on the next one.
    /// </remarks>
    public void Flush(bool waitForCompletion)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Flush(waitForCompletion, signal: null);
    }

    /// <summary>Submits the recording batch, empty if nothing was recorded, and signals <paramref name="value"/> once it completes.</summary>
    /// <remarks>
    /// The signal also covers every earlier batch, so the value means all work recorded so far has finished.
    /// </remarks>
    public void SubmitSignalingTimeline(Semaphore timeline, ulong value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Flush(waitForCompletion: false, new TimelineSignal(timeline, value));
    }

    private void Flush(bool waitForCompletion, TimelineSignal? signal)
    {
        IVulkanRenderPassSuspension? owner = _activeRenderPassOwner;
        bool suspended = owner is not null && owner.TrySuspend();
        try
        {
            if (signal is not null)
                GetRecordingCommandBuffer();

            SubmitRecordingCommandBuffer(signal);

            if (waitForCompletion)
            {
                WaitForInFlightSubmissions();
            }
            else
            {
                CollectCompletedSubmissions();
            }
        }
        finally
        {
            if (suspended)
                owner!.Resume();
        }
    }

    /// <summary>The serial whose completion covers every command recorded or submitted so far.</summary>
    /// <remarks>A batch that fails to submit never runs, and the next batch takes its serial.</remarks>
    public ulong PendingSerial => _isRecording ? _submittedSerial + 1 : _submittedSerial;

    /// <summary>Collects finished submissions and gives the serial of the last one that completed.</summary>
    public ulong CollectCompletedSerial()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CollectCompletedSubmissions();
        return _completedSerial;
    }

    /// <summary>Waits until every command that <paramref name="serial"/> covers has completed, submitting them first if needed.</summary>
    public void WaitForSerial(ulong serial)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CollectCompletedSubmissions();
        if (serial > _submittedSerial)
            Flush(waitForCompletion: false);

        // Batches complete in the order they were submitted, so this fence also covers the ones before it.
        if (_inFlightSubmissions.FindLast(submission => submission.Serial <= serial) is not { } last)
            return;

        Fence fence = last.Fence;
        Result result = _vk.WaitForFences(_device, 1, &fence, Vk.True, ulong.MaxValue);
        if (result != Result.Success)
        {
            throw new InvalidOperationException($"Failed to wait for a Vulkan submission: {result}");
        }

        RecordEvent(VulkanCommandPoolEvent.FenceWait);
        CollectCompletedSubmissions();
    }

    public void DeferRelease(Action release)
    {
        ArgumentNullException.ThrowIfNull(release);

        // The device outlives this pool during context teardown, so a release arriving after Dispose
        // still owns live Vulkan objects and has to run. Once the device is destroyed those objects
        // went with it, and the destroy calls would target a dangling VkDevice.
        if (_vulkanDevice.IsDisposed)
            return;

        if (_disposed)
        {
            release();
            return;
        }

        if (Environment.CurrentManagedThreadId != _ownerThreadId)
        {
            _foreignReleases.Enqueue(release);
            return;
        }

        CollectCompletedSubmissions();
        Retire(release);
    }

    private void Retire(Action release)
    {
        if (_isRecording)
        {
            _recordingReleases.Add(release);
        }
        else if (_inFlightSubmissions.Count > 0)
        {
            _inFlightSubmissions[^1].Releases.Add(release);
        }
        else
        {
            release();
        }
    }

    private void AdoptForeignReleases()
    {
        while (_foreignReleases.TryDequeue(out Action? release))
            Retire(release);
    }

    private void SubmitRecordingCommandBuffer(TimelineSignal? timelineSignal = null)
    {
        if (!_isRecording)
            return;

        CommandBuffer commandBuffer = _recordingCommandBuffer;
        Action[] releases = [.. _recordingReleases];
        _recordingCommandBuffer = default;
        _recordingReleases.Clear();
        _isRecording = false;

        Fence fence = default;
        Semaphore signalSemaphore = default;
        Semaphore waitSemaphore = _submissionSemaphore;
        InFlightSubmission? submission = null;
        try
        {
            Result result = _vk.EndCommandBuffer(commandBuffer);
            if (result != Result.Success)
            {
                throw new InvalidOperationException($"Failed to end command buffer: {result}");
            }

            fence = CreateFence();
            signalSemaphore = CreateSemaphore();

            // The binary semaphore chains this batch to the previous one; a timeline signal orders it against
            // another API's queue. Binary entries ignore their value in the timeline submit info.
            PipelineStageFlags waitDstStageMask = PipelineStageFlags.AllCommandsBit;
            ulong waitValue = 0;
            uint waitCount = _hasPendingSemaphoreSignal ? 1u : 0u;

            Semaphore* signalSemaphores = stackalloc Semaphore[2];
            ulong* signalValues = stackalloc ulong[2];
            uint signalCount = 0;
            signalSemaphores[signalCount] = signalSemaphore;
            signalValues[signalCount++] = 0;
            if (timelineSignal is { } signal)
            {
                signalSemaphores[signalCount] = signal.Semaphore;
                signalValues[signalCount++] = signal.Value;
            }

            var timelineInfo = new TimelineSemaphoreSubmitInfo
            {
                SType = StructureType.TimelineSemaphoreSubmitInfo,
                WaitSemaphoreValueCount = waitCount,
                PWaitSemaphoreValues = &waitValue,
                SignalSemaphoreValueCount = signalCount,
                PSignalSemaphoreValues = signalValues,
            };
            var submitInfo = new SubmitInfo
            {
                SType = StructureType.SubmitInfo,
                PNext = timelineSignal is not null ? &timelineInfo : null,
                CommandBufferCount = 1,
                PCommandBuffers = &commandBuffer,
                WaitSemaphoreCount = waitCount,
                PWaitSemaphores = &waitSemaphore,
                PWaitDstStageMask = &waitDstStageMask,
                SignalSemaphoreCount = signalCount,
                PSignalSemaphores = signalSemaphores,
            };

            submission = new InFlightSubmission(commandBuffer, fence);
            if (_hasPendingSemaphoreSignal)
            {
                submission.WaitSemaphores.Add(waitSemaphore);
            }
            submission.Releases.AddRange(releases);
            _inFlightSubmissions.EnsureCapacity(_inFlightSubmissions.Count + 1);

            result = _vk.QueueSubmit(_graphicsQueue, 1, &submitInfo, fence);
            if (result != Result.Success)
            {
                throw new InvalidOperationException($"Failed to submit command buffer: {result}");
            }
        }
        catch (Exception submitException)
        {
            if (signalSemaphore.Handle != 0)
            {
                _vk.DestroySemaphore(_device, signalSemaphore, null);
            }
            if (fence.Handle != 0)
            {
                _vk.DestroyFence(_device, fence, null);
            }
            _vk.FreeCommandBuffers(_device, _commandPool, 1, &commandBuffer);

            try
            {
                RetireUnsubmittedReleases(releases);
            }
            catch (Exception releaseException)
            {
                throw new AggregateException(
                    "Vulkan submission and deferred-resource retirement both failed.",
                    submitException,
                    releaseException);
            }

            throw;
        }

        submission!.Serial = ++_submittedSerial;
        _inFlightSubmissions.Add(submission);
        _submissionSemaphore = signalSemaphore;
        _hasPendingSemaphoreSignal = true;
        RecordEvent(VulkanCommandPoolEvent.Submission);
    }

    private void RetireUnsubmittedReleases(Action[] releases)
    {
        // A resource referenced by the failed recording may also be referenced by an older
        // submission. Keep its release behind that submission instead of freeing it immediately.
        if (_inFlightSubmissions.Count > 0)
        {
            _inFlightSubmissions[^1].Releases.AddRange(releases);
        }
        else
        {
            InvokeReleases(releases);
        }
    }

    private void WaitForInFlightSubmissions()
    {
        if (_inFlightSubmissions.Count == 0)
        {
            AdoptForeignReleases();
            return;
        }

        var fences = new Fence[_inFlightSubmissions.Count];
        for (int i = 0; i < fences.Length; i++)
        {
            fences[i] = _inFlightSubmissions[i].Fence;
        }

        fixed (Fence* pFences = fences)
        {
            Result result = _vk.WaitForFences(_device, (uint)fences.Length, pFences, Vk.True, ulong.MaxValue);
            if (result != Result.Success)
            {
                throw new InvalidOperationException($"Failed to wait for Vulkan submissions: {result}");
            }
        }

        RecordEvent(VulkanCommandPoolEvent.FenceWait);
        while (_inFlightSubmissions.Count > 0)
        {
            CompleteSubmission();
        }
        ResetSubmissionSemaphore();
        AdoptForeignReleases();
    }

    private void CollectCompletedSubmissions()
    {
        if (_isCompletingSubmissions)
            return;

        while (_inFlightSubmissions.Count > 0
               && _vk.GetFenceStatus(_device, _inFlightSubmissions[0].Fence) == Result.Success)
        {
            CompleteSubmission();
        }

        if (_inFlightSubmissions.Count == 0)
        {
            ResetSubmissionSemaphore();
        }

        AdoptForeignReleases();
    }

    private void CompleteSubmission()
    {
        InFlightSubmission submission = _inFlightSubmissions[0];
        _inFlightSubmissions.RemoveAt(0);
        _completedSerial = submission.Serial;
        Action[] releases = [.. submission.Releases];
        submission.Releases.Clear();

        CommandBuffer commandBuffer = submission.CommandBuffer;
        _vk.FreeCommandBuffers(_device, _commandPool, 1, &commandBuffer);
        _vk.DestroyFence(_device, submission.Fence, null);
        foreach (Semaphore semaphore in submission.WaitSemaphores)
        {
            _vk.DestroySemaphore(_device, semaphore, null);
        }

        bool wasCompletingSubmissions = _isCompletingSubmissions;
        _isCompletingSubmissions = true;
        try
        {
            InvokeReleases(releases);
        }
        finally
        {
            _isCompletingSubmissions = wasCompletingSubmissions;
        }
    }

    private static void InvokeReleases(IEnumerable<Action> releases)
    {
        List<Exception>? exceptions = null;
        foreach (Action release in releases)
        {
            try
            {
                release();
            }
            catch (Exception exception)
            {
                (exceptions ??= []).Add(exception);
            }
        }

        if (exceptions is not null)
        {
            throw new AggregateException("One or more deferred Vulkan resource releases failed.", exceptions);
        }
    }

    private void ResetSubmissionSemaphore()
    {
        if (_hasPendingSemaphoreSignal)
        {
            _vk.DestroySemaphore(_device, _submissionSemaphore, null);
            _submissionSemaphore = default;
            _hasPendingSemaphoreSignal = false;
        }
    }

    /// <summary>
    /// Takes <paramref name="image"/>, whose memory another API wrote, over from outside this device (an acquire from
    /// <c>VK_QUEUE_FAMILY_EXTERNAL</c>) into <paramref name="newLayout"/> on <paramref name="queueFamilyIndex"/>. The other API's
    /// work is finished, so the barrier waits on nothing of this device, and <paramref name="oldLayout"/> is the layout that keeps the
    /// contents: a transition from <see cref="ImageLayout.Undefined"/> lets the driver drop them.
    /// </summary>
    public void AcquireExternalImage(
        Image image,
        ImageLayout oldLayout,
        ImageLayout newLayout,
        uint queueFamilyIndex,
        ImageAspectFlags aspectMask)
    {
        RecordCommands(commandBuffer =>
        {
            GetPipelineStages(oldLayout, newLayout, out _, out PipelineStageFlags dstStage, out _, out AccessFlags dstAccess);
            ImageMemoryBarrier barrier = new()
            {
                SType = StructureType.ImageMemoryBarrier,
                SrcAccessMask = 0,
                DstAccessMask = dstAccess,
                OldLayout = oldLayout,
                NewLayout = newLayout,
                SrcQueueFamilyIndex = Vk.QueueFamilyExternal,
                DstQueueFamilyIndex = queueFamilyIndex,
                Image = image,
                SubresourceRange = new ImageSubresourceRange
                {
                    AspectMask = aspectMask,
                    BaseMipLevel = 0,
                    LevelCount = 1,
                    BaseArrayLayer = 0,
                    LayerCount = 1
                }
            };

            _vk.CmdPipelineBarrier(commandBuffer, PipelineStageFlags.TopOfPipeBit, dstStage, 0, 0, null, 0, null, 1, &barrier);
        });
    }

    public void TransitionImageLayout(
        Image image,
        ImageLayout oldLayout,
        ImageLayout newLayout,
        ImageAspectFlags aspectMask,
        uint baseArrayLayer,
        uint layerCount)
    {
        RecordCommands(commandBuffer =>
        {
            ImageMemoryBarrier barrier = new()
            {
                SType = StructureType.ImageMemoryBarrier,
                OldLayout = oldLayout,
                NewLayout = newLayout,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Image = image,
                SubresourceRange = new ImageSubresourceRange
                {
                    AspectMask = aspectMask,
                    BaseMipLevel = 0,
                    LevelCount = 1,
                    BaseArrayLayer = baseArrayLayer,
                    LayerCount = layerCount
                }
            };

            GetPipelineStages(oldLayout, newLayout, out PipelineStageFlags srcStage, out PipelineStageFlags dstStage,
                out AccessFlags srcAccess, out AccessFlags dstAccess);

            barrier.SrcAccessMask = srcAccess;
            barrier.DstAccessMask = dstAccess;

            _vk.CmdPipelineBarrier(commandBuffer, srcStage, dstStage, 0, 0, null, 0, null, 1, &barrier);
        });
    }

    private static void GetPipelineStages(
        ImageLayout oldLayout,
        ImageLayout newLayout,
        out PipelineStageFlags srcStage,
        out PipelineStageFlags dstStage,
        out AccessFlags srcAccess,
        out AccessFlags dstAccess)
    {
        (srcStage, srcAccess) = oldLayout switch
        {
            ImageLayout.Undefined => (PipelineStageFlags.TopOfPipeBit, (AccessFlags)0),
            ImageLayout.ColorAttachmentOptimal => (
                PipelineStageFlags.ColorAttachmentOutputBit,
                AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit),
            ImageLayout.DepthStencilAttachmentOptimal => (
                PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit,
                AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit),
            ImageLayout.ShaderReadOnlyOptimal => (
                PipelineStageFlags.VertexShaderBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.ComputeShaderBit,
                AccessFlags.ShaderReadBit),
            ImageLayout.TransferSrcOptimal => (PipelineStageFlags.TransferBit, AccessFlags.TransferReadBit),
            ImageLayout.TransferDstOptimal => (PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit),
            _ => (PipelineStageFlags.AllCommandsBit, AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit),
        };

        (dstStage, dstAccess) = newLayout switch
        {
            ImageLayout.ColorAttachmentOptimal => (
                PipelineStageFlags.ColorAttachmentOutputBit,
                AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit),
            ImageLayout.DepthStencilAttachmentOptimal => (
                PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit,
                AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit),
            ImageLayout.ShaderReadOnlyOptimal => (
                PipelineStageFlags.VertexShaderBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.ComputeShaderBit,
                AccessFlags.ShaderReadBit),
            ImageLayout.TransferSrcOptimal => (PipelineStageFlags.TransferBit, AccessFlags.TransferReadBit),
            ImageLayout.TransferDstOptimal => (PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit),
            _ => (PipelineStageFlags.AllCommandsBit, AccessFlags.MemoryReadBit | AccessFlags.MemoryWriteBit),
        };
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        try
        {
            Flush(waitForCompletion: true);
        }
        catch (Exception flushException)
        {
            try
            {
                // Submission failure leaves the recording detached, but older submissions may
                // still own resources retired from it. Complete those before destroying the pool.
                WaitForInFlightSubmissions();
            }
            catch (Exception cleanupException)
            {
                throw new AggregateException(
                    "Vulkan command-pool flush and cleanup both failed.",
                    flushException,
                    cleanupException);
            }

            throw;
        }
        finally
        {
            _disposed = true;
            try
            {
                // A batch left recording means a render pass never ended, so the flush above withheld it.
                // The pool is going away, so reclaim the buffer and retire the releases a submission
                // would have run rather than dropping them.
                ReclaimUnsubmittedRecording();
                AdoptForeignReleases();
            }
            finally
            {
                try
                {
                    if (_inFlightSubmissions.Count == 0)
                    {
                        ResetSubmissionSemaphore();
                    }
                }
                finally
                {
                    _vk.DestroyCommandPool(_device, _commandPool, null);
                }
            }
        }
    }

    private void ReclaimUnsubmittedRecording()
    {
        if (!_isRecording)
            return;

        CommandBuffer commandBuffer = _recordingCommandBuffer;
        Action[] releases = [.. _recordingReleases];
        _recordingCommandBuffer = default;
        _recordingReleases.Clear();
        _isRecording = false;
        _activeRenderPassOwner = null;

        _vk.FreeCommandBuffers(_device, _commandPool, 1, &commandBuffer);
        InvokeReleases(releases);
    }

    private static void RecordEvent(VulkanCommandPoolEvent eventType)
        => s_observers.Record(eventType);

    private readonly record struct TimelineSignal(Semaphore Semaphore, ulong Value);

    private sealed class InFlightSubmission(CommandBuffer commandBuffer, Fence fence)
    {
        public CommandBuffer CommandBuffer = commandBuffer;

        public Fence Fence { get; } = fence;

        public ulong Serial { get; set; }

        public List<Semaphore> WaitSemaphores { get; } = [];

        public List<Action> Releases { get; } = [];
    }
}
