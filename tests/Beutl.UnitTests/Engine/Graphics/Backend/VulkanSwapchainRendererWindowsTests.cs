using System.Reflection;
using System.Runtime.InteropServices;
using Beutl.Configuration;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Media;
using Beutl.Media.Source;
using Silk.NET.Vulkan;

namespace Beutl.UnitTests.Engine.Graphics.Backend;

// A real swapchain on a hidden Win32 window. With BEUTL_VULKAN_VALIDATION=1 and the Khronos layer installed, the layer
// reports any misuse of the render-finished semaphores and acquire fences (#5428), teardown included.
[TestFixture]
public class VulkanSwapchainRendererWindowsTests
{
    private static readonly RenderParams s_params = new(
        16,
        9,
        Stretch.Uniform,
        UIToneMappingOperator.None,
        0f,
        IsSourceLinear: true
    );

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    private const int Width = 160;
    private const int Height = 90;

    // Two recreations before the new swapchain presents leave presents to the first one that nothing proves done yet,
    // until later frames acquire an image again.
    [Test]
    public void BackToBackRecreationsBetweenPresentsReportNoValidationError()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Ignore("Presents to a Win32 window.");

        VulkanTestEnvironment.EnsureAvailable();
        if (GraphicsContextFactory.VulkanInstance is not { EnableValidation: true })
            Assert.Ignore("Needs BEUTL_VULKAN_VALIDATION=1, without which nothing reports a misuse.");

        IntPtr window = CreateWindowExW(
            0,
            "STATIC",
            null,
            WS_POPUP,
            0,
            0,
            Width,
            Height,
            IntPtr.Zero,
            IntPtr.Zero,
            GetModuleHandleW(null),
            IntPtr.Zero
        );
        Assert.That(window, Is.Not.EqualTo(IntPtr.Zero), "The window was not created.");

        int before = VulkanValidationErrorLog.Shared.Count;
        try
        {
            using (var renderer = new VulkanSwapchainRenderer())
            {
                renderer.Initialize(window, Width, Height);

                for (int i = 0; i < 10; i++)
                {
                    Draw(renderer);
                    // The window keeps its size, so no idle redraw presents between the two.
                    ResizeAndWait(renderer);
                    ResizeAndWait(renderer);
                }

                for (int i = 0; i < 8; i++)
                    Draw(renderer);

                // The window takes other sizes, which the swapchain follows before each frame.
                for (int i = 1; i <= 4; i++)
                {
                    Assert.That(
                        SetWindowPos(
                            window,
                            IntPtr.Zero,
                            0,
                            0,
                            Width + i * 16,
                            Height + i * 9,
                            SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE
                        ),
                        Is.True
                    );
                    Draw(renderer);
                }

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(GetField<bool>(renderer, "_faulted"), Is.False, "A Vulkan call failed.");
                    Assert.That(
                        GetField<Extent2D>(renderer, "_presentedExtent").Width,
                        Is.Not.Zero,
                        "Nothing was shown."
                    );
                }
            }

            Assert.That(VulkanValidationErrorLog.Shared.DescribeSince(before), Is.Empty);
        }
        finally
        {
            DestroyWindow(window);
        }
    }

    // Requests a frame and waits until the presentation thread has finished its batch.
    private static void Draw(VulkanSwapchainRenderer renderer)
    {
        int executed = renderer.ExecutedBatches;
        using var released = new ManualResetEventSlim();
        renderer.RequestRender(
            Ref<Bitmap>.Create(
                new Bitmap(16, 9, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb),
                released.Set
            ),
            s_params
        );
        Assert.That(released.Wait(s_timeout), Is.True, "The frame was not released.");
        // The frame is released before its batch counts as done.
        Assert.That(SpinWait.SpinUntil(() => renderer.ExecutedBatches > executed, s_timeout), Is.True);
    }

    // Requests a resize and waits until the presentation thread has finished its batch, so a resize requested next
    // makes a batch of its own instead of joining this one.
    private static void ResizeAndWait(VulkanSwapchainRenderer renderer)
    {
        int executed = renderer.ExecutedBatches;
        renderer.Resize(Width, Height);
        object commandQueue = typeof(VulkanSwapchainRenderer)
            .GetField("_commandQueue", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(renderer)!;
        PropertyInfo count = commandQueue.GetType().GetProperty("Count")!;
        Assert.That(
            SpinWait.SpinUntil(
                () => (int)count.GetValue(commandQueue)! == 0 && renderer.ExecutedBatches > executed,
                s_timeout
            ),
            Is.True,
            "The resize was not handled."
        );
    }

    private static T GetField<T>(VulkanSwapchainRenderer renderer, string name)
    {
        return (T)
            typeof(VulkanSwapchainRenderer)
                .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(renderer)!;
    }

    private const uint WS_POPUP = 0x80000000;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle,
        string className,
        string? windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        IntPtr parent,
        IntPtr menu,
        IntPtr instance,
        IntPtr param
    );

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr window,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags
    );

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);
}
