using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Graphics.Rendering.Requests;
using Silk.NET.Vulkan;

namespace Beutl.Graphics.Shaders;

/// <summary>
/// Keeps the images and buffers shader graph executions finish with, so a later execution on the same context takes
/// one instead of allocating it again.
/// </summary>
/// <remarks>
/// The least recently returned allocations are disposed first once the retained bytes pass the budget, and one no
/// execution took for <c>maximumIdleRequests</c> requests is disposed, as <see cref="RenderTargetPool"/> does. An image
/// keeps the layouts it recorded; a taking execution synchronizes with the work that last used it before its first command.
/// A buffer is written by the host, which no barrier orders after the device's reads, so it is only taken once every
/// submission recorded before its return has completed.
/// </remarks>
internal sealed class ShaderGraphImagePool(
    // The render target pool's defaults, so both pools let go of an effect's memory at the same time.
    long maximumRetainedBytes = RenderTargetPoolOptions.DefaultMaximumRetainedBytes,
    int maximumIdleRequests = RenderTargetPoolOptions.DefaultMaximumIdleRequests
) : IDisposable
{
    private readonly Lock _gate = new();

    // Oldest first, so eviction takes from the front and a lookup prefers the most recent match.
    private readonly LinkedList<Retained> _retained = [];
    private long _retainedBytes;
    private long _request;
    private bool _disposed;

    internal long RetainedBytes
    {
        get
        {
            lock (_gate)
                return _retainedBytes;
        }
    }

    /// <summary>Takes an image of <paramref name="description"/> on <paramref name="context"/> that supports
    /// every <paramref name="usage"/>, or returns <see langword="null"/>.</summary>
    public ShaderGraphImage? Take(VulkanContext context, ImageDescription description, ImageUsageFlags usage)
    {
        lock (_gate)
        {
            for (LinkedListNode<Retained>? node = _retained.Last; node is not null; node = node.Previous)
            {
                if (
                    node.Value.Resource is not ShaderGraphImage image
                    || image.Context != context
                    || !image.Supports(description, usage)
                )
                    continue;

                Remove(node);
                return image;
            }
        }

        return null;
    }

    /// <summary>Takes a buffer of <paramref name="size"/> bytes created for <paramref name="usage"/> on
    /// <paramref name="context"/> that no pending submission still uses, or returns <see langword="null"/>.</summary>
    public VulkanBuffer? TakeBuffer(VulkanContext context, ulong size, BufferUsage usage)
    {
        ulong completed = context.CollectCompletedSubmissionSerial();
        lock (_gate)
        {
            for (LinkedListNode<Retained>? node = _retained.Last; node is not null; node = node.Previous)
            {
                Retained entry = node.Value;
                if (
                    entry.Resource is not VulkanBuffer buffer
                    || buffer.OwnerContext != context
                    || buffer.Size != size
                    || entry.Usage != usage
                    || entry.Serial > completed
                )
                    continue;

                Remove(node);
                return buffer;
            }
        }

        return null;
    }

    /// <summary>Starts a render request, and disposes the allocations no execution took for too many requests.</summary>
    public void BeginRequest()
    {
        List<IDisposable> idle = [];
        lock (_gate)
        {
            _request++;
            while (_retained.First is { } node && _request - node.Value.ReturnedRequest > maximumIdleRequests)
            {
                Remove(node);
                idle.Add(node.Value.Resource);
            }
        }

        foreach (IDisposable resource in idle)
            resource.Dispose();
    }

    /// <summary>Keeps <paramref name="image"/> for a later execution, or disposes it when it does not fit.</summary>
    public void Return(ShaderGraphImage image) => Retain(image, image.AllocationSize, default, 0);

    /// <summary>Keeps <paramref name="buffer"/>, created for <paramref name="usage"/>, for an execution that starts
    /// after the work recorded so far completes, or disposes it when it does not fit.</summary>
    public void ReturnBuffer(VulkanBuffer buffer, BufferUsage usage) =>
        Retain(buffer, buffer.AllocationSize, usage, buffer.OwnerContext.PendingSubmissionSerial);

    private void Retain(IDisposable resource, ulong allocationSize, BufferUsage usage, ulong serial)
    {
        List<IDisposable> evicted = [];
        lock (_gate)
        {
            if (_disposed || (long)allocationSize > maximumRetainedBytes)
            {
                evicted.Add(resource);
            }
            else
            {
                _retained.AddLast(new Retained(resource, (long)allocationSize, _request, usage, serial));
                _retainedBytes += (long)allocationSize;
                while (_retainedBytes > maximumRetainedBytes)
                {
                    LinkedListNode<Retained> oldest = _retained.First!;
                    Remove(oldest);
                    evicted.Add(oldest.Value.Resource);
                }
            }
        }

        foreach (IDisposable stale in evicted)
            stale.Dispose();
    }

    private void Remove(LinkedListNode<Retained> node)
    {
        _retained.Remove(node);
        _retainedBytes -= node.Value.Bytes;
    }

    /// <summary>Disposes every retained allocation, as when the device context they were allocated on goes away.</summary>
    public void Clear()
    {
        IDisposable[] retained;
        lock (_gate)
        {
            retained = [.. _retained.Select(static entry => entry.Resource)];
            _retained.Clear();
            _retainedBytes = 0;
        }

        foreach (IDisposable resource in retained)
            resource.Dispose();
    }

    public void Dispose()
    {
        lock (_gate)
            _disposed = true;
        Clear();
    }

    // A buffer's serial is the submission that has to complete before the host writes it again.
    private readonly record struct Retained(
        IDisposable Resource,
        long Bytes,
        long ReturnedRequest,
        BufferUsage Usage,
        ulong Serial
    );
}
