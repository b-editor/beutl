using Microsoft.Extensions.Logging;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;
using SkiaSharp;

namespace Beutl.Graphics.Backend.Vulkan;

using Image = Silk.NET.Vulkan.Image;

// Opening what another API made: a texture that a process drew with Direct3D 11 and shared by an NT handle.
internal sealed unsafe partial class VulkanContext
{
    // Skia wraps an image only when it can be copied to and from, whatever the image is wrapped for.
    private const ImageUsageFlags ImportedImageUsage =
        ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit;

    // Synchronizes background Win32 external-memory imports/releases with VulkanContext.Dispose() so that
    // GraphicsContextFactory.Shutdown() never destroys the VkDevice or VkInstance while a background thread
    // is probing, importing, or freeing an external image.
    private readonly object _externalImportGate = new();
    private int _activeExternalImports;
    private bool _externalImportsClosed;
    private int _activeExternalReleases;
    private bool _externalReleasesClosed;

    // 0 is not asked yet, 1 yes, 2 no.
    private int _win32TextureImport;

    // vkGetMemoryWin32HandlePropertiesKHR and physical device memory properties, cached once when probing Win32 import.
    private KhrExternalMemoryWin32? _externalMemoryWin32;
    private PhysicalDeviceMemoryProperties _cachedMemoryProperties;
    private bool _hasCachedMemoryProperties;

    private bool TryBeginExternalImport()
    {
        lock (_externalImportGate)
        {
            if (_disposed || _externalImportsClosed)
            {
                return false;
            }

            _activeExternalImports++;
            return true;
        }
    }

    private void EndExternalImport()
    {
        lock (_externalImportGate)
        {
            if (--_activeExternalImports == 0 && _externalImportsClosed)
            {
                Monitor.PulseAll(_externalImportGate);
            }
        }
    }

    private bool TryBeginExternalRelease()
    {
        lock (_externalImportGate)
        {
            if (_externalReleasesClosed)
            {
                return false;
            }

            _activeExternalReleases++;
            return true;
        }
    }

    private void EndExternalRelease()
    {
        lock (_externalImportGate)
        {
            if (--_activeExternalReleases == 0 && _externalReleasesClosed)
            {
                Monitor.PulseAll(_externalImportGate);
            }
        }
    }

    /// <summary>Blocks new background external-memory imports and waits for any in-flight imports to finish.</summary>
    internal void CloseAndWaitExternalImports()
    {
        lock (_externalImportGate)
        {
            _externalImportsClosed = true;
            while (_activeExternalImports > 0)
            {
                Monitor.Wait(_externalImportGate);
            }
        }
    }

    /// <summary>Blocks further external-image releases and waits for any in-flight releases before destroying the device.</summary>
    internal void CloseAndWaitExternalReleases()
    {
        lock (_externalImportGate)
        {
            _externalReleasesClosed = true;
            while (_activeExternalReleases > 0)
            {
                Monitor.Wait(_externalImportGate);
            }
        }
    }

    /// <summary>
    /// Whether this device can open a BGRA texture that a Direct3D 11 device shared by an NT handle, as an image that Skia can sample.
    /// Asked of the device once: it names the extension that has to be enabled and the format and usage the handle type allows.
    /// </summary>
    internal bool SupportsWin32TextureImport
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            int known = Volatile.Read(ref _win32TextureImport);
            if (known == 0)
            {
                if (!TryBeginExternalImport())
                {
                    return false;
                }

                try
                {
                    known = ProbeWin32TextureImport() ? 1 : 2;
                    Volatile.Write(ref _win32TextureImport, known);
                }
                finally
                {
                    EndExternalImport();
                }
            }

            return known == 1;
        }
    }

    private bool ProbeWin32TextureImport()
    {
        if (!_vulkanDevice.EnabledExtensions.Contains("VK_KHR_external_memory_win32"))
        {
            return false;
        }

        var external = new PhysicalDeviceExternalImageFormatInfo
        {
            SType = StructureType.PhysicalDeviceExternalImageFormatInfo,
            HandleType = ExternalMemoryHandleTypeFlags.D3D11TextureBit,
        };
        var info = new PhysicalDeviceImageFormatInfo2
        {
            SType = StructureType.PhysicalDeviceImageFormatInfo2,
            PNext = &external,
            Format = Format.B8G8R8A8Unorm,
            Type = ImageType.Type2D,
            Tiling = ImageTiling.Optimal,
            Usage = ImportedImageUsage,
        };
        var externalProperties = new ExternalImageFormatProperties
        {
            SType = StructureType.ExternalImageFormatProperties,
        };
        var properties = new ImageFormatProperties2
        {
            SType = StructureType.ImageFormatProperties2,
            PNext = &externalProperties,
        };
        Result result = Vk.GetPhysicalDeviceImageFormatProperties2(PhysicalDevice, &info, &properties);
        s_logger.LogDebug(
            "Direct3D 11 texture import: {Result}, features {Features}",
            result,
            externalProperties.ExternalMemoryProperties.ExternalMemoryFeatures
        );
        bool supported =
            result == Result.Success
            && (
                externalProperties.ExternalMemoryProperties.ExternalMemoryFeatures
                & ExternalMemoryFeatureFlags.ImportableBit
            ) != 0;
        if (supported)
        {
            if (Vk.TryGetDeviceExtension(Instance, Device, out KhrExternalMemoryWin32 extension))
            {
                _externalMemoryWin32 = extension;
            }

            PhysicalDeviceMemoryProperties memoryProperties;
            Vk.GetPhysicalDeviceMemoryProperties(PhysicalDevice, &memoryProperties);
            _cachedMemoryProperties = memoryProperties;
            _hasCachedMemoryProperties = true;
        }

        return supported;
    }

    /// <summary>
    /// Opens the texture behind <paramref name="handle"/> as an image of this device. The handle stays the caller's: the image does
    /// not keep it. This makes and binds the image and records nothing on a queue, so it can be called from any thread; the image
    /// is made ready to be sampled by <see cref="PrepareImportedImageForSampling"/> and let go of by <see cref="ReleaseImportedImage"/>.
    /// </summary>
    /// <returns>Whether the image was made; <paramref name="failure"/> says why not.</returns>
    internal bool TryOpenWin32Image(nint handle, int width, int height, out ImportedImage imported, out string? failure)
    {
        imported = default;
        if (!TryBeginExternalImport())
        {
            failure = "The graphics device is shutting down.";
            return false;
        }

        try
        {
            if (!SupportsWin32TextureImport)
            {
                failure = "This device cannot open Direct3D 11 textures.";
                return false;
            }

            var external = new ExternalMemoryImageCreateInfo
            {
                SType = StructureType.ExternalMemoryImageCreateInfo,
                HandleTypes = ExternalMemoryHandleTypeFlags.D3D11TextureBit,
            };
            Image image;
            try
            {
                image = CreateTextureImage(
                    TextureFormat.BGRA8Unorm,
                    width,
                    height,
                    arrayLayers: 1,
                    ImportedImageUsage,
                    flags: 0,
                    &external,
                    "imported image"
                );
            }
            catch (InvalidOperationException ex)
            {
                failure = ex.Message;
                return false;
            }

            MemoryRequirements requirements;
            Vk.GetImageMemoryRequirements(Device, image, &requirements);
            // The memory is the texture's, so its type has to be one that the handle allows as well as one that the image does
            // (VUID-VkMemoryAllocateInfo-memoryTypeIndex-00645): a type that only the image allows can fail the import on some drivers.
            if (TryGetWin32HandleMemoryTypes(handle, out uint handleMemoryTypes))
            {
                requirements.MemoryTypeBits &= handleMemoryTypes;
            }

            PhysicalDeviceMemoryProperties memoryProperties;
            if (_hasCachedMemoryProperties)
            {
                memoryProperties = _cachedMemoryProperties;
            }
            else
            {
                Vk.GetPhysicalDeviceMemoryProperties(PhysicalDevice, &memoryProperties);
            }

            uint memoryType;
            try
            {
                memoryType = VulkanPhysicalDeviceQueries.FindImageMemoryType(in memoryProperties, requirements);
            }
            catch (InvalidOperationException ex)
            {
                Vk.DestroyImage(Device, image, null);
                failure = ex.Message;
                return false;
            }

            // A texture of another API is dedicated to its image.
            var dedicated = new MemoryDedicatedAllocateInfo
            {
                SType = StructureType.MemoryDedicatedAllocateInfo,
                Image = image,
            };
            var import = new ImportMemoryWin32HandleInfoKHR
            {
                SType = StructureType.ImportMemoryWin32HandleInfoKhr,
                PNext = &dedicated,
                HandleType = ExternalMemoryHandleTypeFlags.D3D11TextureBit,
                Handle = handle,
            };
            var allocate = new MemoryAllocateInfo
            {
                SType = StructureType.MemoryAllocateInfo,
                PNext = &import,
                AllocationSize = requirements.Size,
                MemoryTypeIndex = memoryType,
            };
            DeviceMemory memory;
            Result result = Vk.AllocateMemory(Device, &allocate, null, &memory);
            if (result != Result.Success)
            {
                Vk.DestroyImage(Device, image, null);
                failure = $"The texture could not be opened as memory of this device: {result}.";
                return false;
            }

            result = Vk.BindImageMemory(Device, image, memory, 0);
            if (result != Result.Success)
            {
                Vk.DestroyImage(Device, image, null);
                Vk.FreeMemory(Device, memory, null);
                failure = $"The opened texture could not be bound to its image: {result}.";
                return false;
            }

            imported = new ImportedImage(image, memory, requirements.Size);
            failure = null;
            return true;
        }
        finally
        {
            EndExternalImport();
        }
    }

    // The memory types that the texture behind the handle can be imported as; false when the device does not say, and then the
    // image's own types are all there is to go by.
    private bool TryGetWin32HandleMemoryTypes(nint handle, out uint memoryTypeBits)
    {
        memoryTypeBits = 0;
        KhrExternalMemoryWin32? win32 = Volatile.Read(ref _externalMemoryWin32);
        if (win32 is null && Vk.TryGetDeviceExtension(Instance, Device, out KhrExternalMemoryWin32 extension))
        {
            win32 = extension;
            Volatile.Write(ref _externalMemoryWin32, extension);
        }

        if (win32 is null)
        {
            return false;
        }

        var properties = new MemoryWin32HandlePropertiesKHR { SType = StructureType.MemoryWin32HandlePropertiesKhr };
        if (
            win32.GetMemoryWin32HandleProperties(
                Device,
                ExternalMemoryHandleTypeFlags.D3D11TextureBit,
                handle,
                &properties
            ) != Result.Success
        )
        {
            return false;
        }

        memoryTypeBits = properties.MemoryTypeBits;
        return true;
    }

    /// <summary>
    /// Takes an opened image into the layout that Skia samples it in, ahead of the work that Skia submits next on the same queue. The
    /// texture was drawn by another API and finished before its handle was given out. Call it on the render thread.
    /// </summary>
    /// <remarks>
    /// The image is acquired from outside this device, from <see cref="ImageLayout.General"/>, as memory that another API left is
    /// taken over: a transition from <see cref="ImageLayout.Undefined"/> would let a driver drop the pixels (or the compression state
    /// they are read through), and the frame would come out blank with no fallback, since the import itself went well.
    /// </remarks>
    internal void PrepareImportedImageForSampling(ImportedImage imported)
    {
        _vulkanCommandPool.AcquireExternalImage(
            imported.Image,
            ImageLayout.General,
            ImageLayout.ShaderReadOnlyOptimal,
            GraphicsQueueFamilyIndex,
            ImageAspectFlags.ColorBit
        );
        FlushCommands(waitForCompletion: false);
    }

    /// <summary>Builds what Skia is told about <paramref name="imported"/> once it is prepared: a sampled BGRA image in <see cref="ImageLayout.ShaderReadOnlyOptimal"/>.</summary>
    internal GRVkImageInfo CreateImportedImageInfo(ImportedImage imported) =>
        new()
        {
            Image = imported.Image.Handle,
            Alloc = new GRVkAlloc
            {
                Memory = (ulong)imported.Memory.Handle,
                Offset = 0,
                Size = imported.Size,
            },
            ImageTiling = (uint)ImageTiling.Optimal,
            ImageLayout = (uint)ImageLayout.ShaderReadOnlyOptimal,
            Format = (uint)Format.B8G8R8A8Unorm,
            ImageUsageFlags = (uint)ImportedImageUsage,
            SampleCount = 1,
            LevelCount = 1,
            CurrentQueueFamily = GraphicsQueueFamilyIndex,
            Protected = false,
            SharingMode = (uint)SharingMode.Exclusive,
        };

    /// <summary>Lets go of an image that <see cref="TryOpenWin32Image"/> made, once the work that used it has finished.</summary>
    internal void ReleaseImportedImage(ImportedImage imported)
    {
        if (!TryBeginExternalRelease())
        {
            return;
        }

        try
        {
            DeferRelease(() =>
            {
                Vk.DestroyImage(Device, imported.Image, null);
                Vk.FreeMemory(Device, imported.Memory, null);
            });
        }
        finally
        {
            EndExternalRelease();
        }
    }

    /// <summary>An image of this device that stands on the memory of a texture of another API.</summary>
    internal readonly record struct ImportedImage(Image Image, DeviceMemory Memory, ulong Size);
}
