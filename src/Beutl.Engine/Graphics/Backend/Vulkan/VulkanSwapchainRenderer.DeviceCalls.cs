using Beutl.Media;
using Silk.NET.Vulkan;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

namespace Beutl.Graphics.Backend.Vulkan;

internal sealed unsafe partial class VulkanSwapchainRenderer
{
    // The calls on the renderer's own device, surface and swapchain.
    private sealed class DeviceCalls(VulkanSwapchainRenderer owner) : IVulkanPresentCalls
    {
        public Extent2D SwapchainExtent => owner._swapchain!.Extent;

        public bool HasSourceImage => owner._sourceImage.Handle != 0;

        public Extent2D? GetSurfaceExtent() => owner._swapchain!.GetSurfaceExtent();

        public Result WaitForFences(ulong timeoutNanoseconds)
        {
            var fence = owner._frameSlots[owner._currentFrame].InFlightFence;
            return owner._vk.WaitForFences(owner._device, 1, &fence, Vk.True, timeoutNanoseconds);
        }

        public Result ResetFences()
        {
            var fence = owner._frameSlots[owner._currentFrame].InFlightFence;
            return owner._vk.ResetFences(owner._device, 1, &fence);
        }

        public Result DeviceWaitIdle() => owner._vk.DeviceWaitIdle(owner._device);

        public void RecreateSwapchain(uint width, uint height)
        {
            owner._swapchain!.Recreate(width, height);
            owner._pipeline!.RecreateFramebuffers(owner._swapchain.ImageViews, owner._swapchain.Extent);
            owner.RecreateRenderFinishedSemaphores(owner._swapchain.ImageViews.Length);
        }

        public void UploadBitmap(Bitmap bitmap) => owner.UploadBitmap(bitmap);

        public void UploadOverlay() => owner.UploadOverlay();

        public Result AcquireNextImage(out uint imageIndex)
        {
            // Earlier acquires' fences that have signaled are used again, and free what they prove done.
            owner._presentHistory.Collect();
            Fence fence = owner.TakeAcquireFence();
            Result result = owner._swapchain!.AcquireNextImage(
                owner._frameSlots[owner._currentFrame].ImageAvailableSemaphore,
                fence,
                out imageIndex
            );

            if (result is Result.Success or Result.SuboptimalKhr)
                owner._presentHistory.Acquired(fence.Handle, imageIndex);
            else
                owner._presentHistory.AcquireFailed(fence.Handle);

            owner._lastAcquiredImageIndex = imageIndex;
            return result;
        }

        public void RecordCommands(uint imageIndex, RenderParams renderParams) =>
            owner.RecordRenderCommands(imageIndex, renderParams);

        public Result QueueSubmit() => owner.SubmitRenderCommands();

        public Result QueuePresent(uint imageIndex)
        {
            var renderFinished = new VkSemaphore { Handle = owner._presentHistory.RecordPresent(imageIndex) };
            return owner._swapchain!.Present(owner._graphicsQueue, renderFinished, imageIndex);
        }
    }
}
