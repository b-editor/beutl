using Silk.NET.Vulkan;

namespace Beutl.Graphics.Backend.Vulkan;

/// <summary>
/// Hands out the descriptor sets of one layout and takes each one back once every submission that could bind it has
/// completed, so a pass writes a set again instead of creating a descriptor pool for it.
/// </summary>
/// <remarks>A set may not be written while a pending command buffer uses it, so a set returned during a recording waits
/// for that recording's submission to complete.</remarks>
internal sealed class VulkanDescriptorSetRecycler(
    VulkanContext context,
    DescriptorSetLayout layout,
    VulkanDescriptorBindingTable bindings,
    Silk.NET.Vulkan.DescriptorPoolSize[] poolSizes
) : IDisposable
{
    // More sets than the passes a frame keeps in flight; past this, a returned set is released instead.
    private const int MaximumRetained = 32;

    // Returned in recording order, so the front is always the first to become free.
    private readonly Queue<(VulkanDescriptorSet Set, ulong Serial)> _returned = new();
    private bool _disposed;

    /// <summary>Takes a set no pending submission uses, or creates one.</summary>
    public Lease Rent()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        VulkanDescriptorSet set =
            _returned.TryPeek(out (VulkanDescriptorSet Set, ulong Serial) oldest)
            && oldest.Serial <= context.CollectCompletedSubmissionSerial()
                ? _returned.Dequeue().Set
                : new VulkanDescriptorSet(context, layout, bindings, poolSizes);
        return new Lease(this, set);
    }

    private void Return(VulkanDescriptorSet set)
    {
        if (_disposed || _returned.Count >= MaximumRetained)
            set.Dispose();
        else
            _returned.Enqueue((set, context.PendingSubmissionSerial));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        while (_returned.TryDequeue(out (VulkanDescriptorSet Set, ulong Serial) entry))
            entry.Set.Dispose();
    }

    /// <summary>A rented set, which goes back to its recycler when disposed.</summary>
    internal readonly struct Lease(VulkanDescriptorSetRecycler owner, VulkanDescriptorSet set) : IDisposable
    {
        public VulkanDescriptorSet Set => set;

        public void Dispose() => owner.Return(set);
    }
}
