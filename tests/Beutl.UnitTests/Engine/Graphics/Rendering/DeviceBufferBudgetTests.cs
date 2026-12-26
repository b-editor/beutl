using System.Reflection;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Particles;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics3D;
using Beutl.Helpers;
using Beutl.Media;
using Beutl.Models;
using Beutl.Threading;
using Beutl.Utilities;
using Moq;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[TestFixture]
public sealed class DeviceBufferBudgetTests
{
    private const int DeviceBudget = 8192;

    // 10000 px at w 2 is 20000 device px: over both the engine ceiling and the named budget, and clamped to
    // a different density by each.
    private static readonly Rect s_overBudgetBounds = new(0, 0, 10000, 1);

    // Over the named budget and under the engine ceiling, so planning leaves the density alone at output
    // scale 1 and only the device budget can refuse the buffer.
    private static readonly Rect s_overBudgetDomain = new(0, 0, 10000, 8);

    // Small enough that clipping a particle union to it is unmistakable against the union's own extent.
    private static readonly Size s_particleFrame = new(256, 144);

    // The density the last device-clamped effect item published at.
    private static float s_lastPublishedDensity;

    // Between the named budget and the engine ceiling, so only a budget that knows the device clips it.
    private const float ParticleUnionWidth = 9000f;

    [Test]
    public void ClampToDeviceBudget_FitsTheNamedBudgetRatherThanTheEngineCeiling()
    {
        float engineFit = BufferDimensionBudget.EngineCeiling.ClampWorkingScale(s_overBudgetBounds, 2f);
        float deviceFit = BufferDimensionBudget.Named(DeviceBudget).ClampWorkingScale(s_overBudgetBounds, 2f);

        Assert.Multiple(() =>
        {
            Assert.That(
                PixelRect.FromRect(s_overBudgetBounds, engineFit).Width,
                Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension),
                "the fixture must reach the engine ceiling, or the two budgets are indistinguishable"
            );
            Assert.That(deviceFit, Is.LessThan(engineFit));
            Assert.That(PixelRect.FromRect(s_overBudgetBounds, deviceFit).Width, Is.LessThanOrEqualTo(DeviceBudget));
        });
    }

    [Test]
    public void ClampToDeviceBudget_WithoutANamedBudgetUsesTheResolvedDeviceLimit()
    {
        int resolved = BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation).MaxDimension;

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.LessThanOrEqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension));
            Assert.That(
                BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation).ClampWorkingScale(s_overBudgetBounds, 2f),
                Is.EqualTo(BufferDimensionBudget.Named(resolved).ClampWorkingScale(s_overBudgetBounds, 2f))
            );
        });
    }

    [Test]
    public void ADeviceBudget_AnswersForTheContextItIsAskedAbout()
    {
        // GraphicsContextFactory.Shutdown is public, so the context that first answered can be replaced by
        // one that attaches less - and a limit remembered from the first would then ask that device for an
        // attachment it cannot make.
        IGraphicsContext smaller = ContextAttaching(DeviceBudget / 2);
        IGraphicsContext larger = ContextAttaching(DeviceBudget);

        Assert.Multiple(() =>
        {
            Assert.That(BufferDimensionBudget.ForDevice(larger).MaxDimension, Is.EqualTo(DeviceBudget));
            Assert.That(
                BufferDimensionBudget.ForDevice(smaller).MaxDimension,
                Is.EqualTo(DeviceBudget / 2),
                "a device that attaches less must not inherit the previous context's limit"
            );
            Assert.That(
                BufferDimensionBudget.ForDevice(larger).MaxDimension,
                Is.EqualTo(DeviceBudget),
                "and a device that attaches more must not stay capped by it"
            );
            Assert.That(
                BufferDimensionBudget.ForDevice(null).MaxDimension,
                Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension),
                "with no context the engine ceiling is a placeholder, not a remembered answer"
            );
        });
    }

    [Test]
    public void ADeviceBudget_NeverExceedsTheEngineCeiling()
    {
        IGraphicsContext pastTheCeiling = ContextAttaching(BufferDimensionBudget.EngineCeiling.MaxDimension * 2);
        int resolved = BufferDimensionBudget.ForDevice(pastTheCeiling).MaxDimension;

        Assert.That(resolved, Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension));
    }

    [Test]
    public void ResolveTargetDensity_FitsTheContextsBufferDimension()
    {
        using var targets = new EffectTargets();
        var context = new CustomFilterEffectContext(
            targets,
            new(RenderIntent.Delivery, RenderRequestPurpose.Auxiliary)
            {
                WorkingScale = 2f,
                Budget = BufferDimensionBudget.Named(DeviceBudget),
            }
        );

        float density = context.ResolveTargetDensity(s_overBudgetBounds);

        Assert.Multiple(() =>
        {
            Assert.That(context.Budget.MaxDimension, Is.EqualTo(DeviceBudget));
            Assert.That(
                CustomFilterEffectContext.DeviceBufferSize(s_overBudgetBounds, density).Width,
                Is.LessThanOrEqualTo(DeviceBudget)
            );
            Assert.That(
                density,
                Is.EqualTo(
                    BufferDimensionBudget
                        .Named(DeviceBudget)
                        .ClampWorkingScale(new Rect(default, s_overBudgetBounds.Size), 2f)
                )
            );
        });
    }

    [Test]
    public void CreateTarget_AllocatesWithinTheBudget_AndReportsTheDensityItAllocated()
    {
        var factory = new RecordingCpuTargetFactory();
        using var registry = new RenderTargetPool(factory);
        using RenderTargetLeaseSession session = registry.BeginSession(RenderIntent.Delivery);
        using var targets = new EffectTargets();
        var context = new CustomFilterEffectContext(
            targets,
            new(RenderIntent.Delivery, RenderRequestPurpose.Auxiliary)
            {
                WorkingScale = 2f,
                RenderTargetLeaseSession = session,
                Budget = BufferDimensionBudget.Named(DeviceBudget),
            }
        );

        using EffectTarget target = context.CreateTarget(s_overBudgetBounds);

        Assert.Multiple(() =>
        {
            Assert.That(target.IsEmpty, Is.False, "an over-budget request must degrade density, not drop the target");
            Assert.That(factory.Requests, Has.Count.EqualTo(1));
            Assert.That(factory.Requests[0].Width, Is.LessThanOrEqualTo(DeviceBudget));
            Assert.That(target.RenderTarget!.Width, Is.EqualTo(factory.Requests[0].Width));
            Assert.That(
                PixelRect.FromRect(s_overBudgetBounds, target.Placement.Scale.Value).Width,
                Is.EqualTo(factory.Requests[0].Width),
                "the density read back from the target must describe the buffer that was allocated"
            );
        });
    }

    [Test]
    public void Budget_DefaultsToWhatTheActiveDeviceCanAttach()
    {
        using var targets = new EffectTargets();
        var context = new CustomFilterEffectContext(
            targets,
            new(RenderIntent.Delivery, RenderRequestPurpose.Auxiliary)
        );
        using var builder = new SKImageFilterBuilder();
        using var executor = new FilterEffectExecutor(
            targets,
            builder,
            RenderIntent.Delivery,
            RenderRequestPurpose.Auxiliary,
            drawableBrushMaterializer: null
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                context.Budget.MaxDimension,
                Is.EqualTo(BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation).MaxDimension)
            );
            Assert.That(
                executor.Budget.MaxDimension,
                Is.EqualTo(BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation).MaxDimension)
            );
        });
    }

    [Test]
    public void ANonPositiveBufferDimensionIsRejected()
    {
        Assert.Multiple(() =>
        {
            // A budget is refused where it is named rather than at each type that takes one, so no
            // allocation site can be handed a dimension nothing fits.
            Assert.That(() => BufferDimensionBudget.Named(0), Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => BufferDimensionBudget.Named(-1), Throws.InstanceOf<ArgumentOutOfRangeException>());
        });
    }

    [Test]
    public void OneTypeAnswersEveryBufferDimensionQuestion()
    {
        // BufferDimensionBudget is the only public name for a buffer-dimension limit; a second one would
        // reintroduce the ceiling/device mix-up.
        string[] offenders = typeof(BufferDimensionBudget)
            .Assembly.GetExportedTypes()
            .Where(type => type != typeof(BufferDimensionBudget) && type != typeof(BufferBudgetScope))
            .SelectMany(type =>
                type.GetMembers(
                    BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )
            )
            .Where(member =>
                member.Name.Contains("BufferDimension", StringComparison.Ordinal)
                || member.Name.Contains("BufferBudget", StringComparison.Ordinal)
            )
            .Select(member => $"{member.DeclaringType!.FullName}.{member.Name}")
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.That(
            offenders,
            Is.Empty,
            "a buffer-dimension budget is named by BufferDimensionBudget alone; a second public member "
                + "naming one re-opens the collision this type consolidated away"
        );
    }

    [Test]
    public void ADefaultBudgetNamesNothingAndCannotBeMeasuredAgainst()
    {
        BufferDimensionBudget uninitialized = default;
        var frame = new PixelSize(1920, 1080);

        Assert.Multiple(() =>
        {
            // Reading the dimension is refused rather than answered with zero: a caller that compared its
            // own extents against that number would report every size as over the limit, silently.
            Assert.That(() => uninitialized.MaxDimension, Throws.InstanceOf<InvalidOperationException>());
            Assert.That(() => uninitialized.Fits(new PixelSize(1, 1)), Throws.InstanceOf<InvalidOperationException>());
            Assert.That(
                () => uninitialized.ClampWorkingScale(new Rect(0, 0, 1, 1), 1f),
                Throws.InstanceOf<InvalidOperationException>()
            );
            // The export and save-frame dialogs take a caller-supplied budget, so they are the two public
            // boundaries a default one can actually reach.
            Assert.That(
                () => ExportSupersampling.FitsBufferLimit(frame, 1, uninitialized),
                Throws.InstanceOf<InvalidOperationException>()
            );
            Assert.That(
                () => SaveFrameScale.FitsBufferLimit(frame, 1f, uninitialized),
                Throws.InstanceOf<InvalidOperationException>()
            );
            // ToString must stay readable, or a log line about a bad budget throws instead of reporting it.
            Assert.That(uninitialized.ToString(), Does.Contain("uninitialized"));
            Assert.That(BufferDimensionBudget.Named(DeviceBudget).ToString(), Does.Contain(DeviceBudget.ToString()));
        });
    }

    [Test]
    public void AnUndefinedScopeIsRefusedRatherThanResolvedAsAllocation()
    {
        // The two scopes are inverses, so falling through to either one for a value that names neither
        // would hand the caller the opposite answer in exactly the situations the scope exists to tell
        // apart.
        Assert.That(
            () => BufferDimensionBudget.Resolve((BufferBudgetScope)(-1)),
            Throws.InstanceOf<ArgumentOutOfRangeException>()
        );
    }

    [Test]
    public void ADefaultBudgetIsRefusedWhereItIsAccepted_NotAtFirstUse()
    {
        var factory = new RecordingCpuTargetFactory();
        using var targets = new EffectTargets();
        using var builder = new SKImageFilterBuilder();

        Assert.Multiple(() =>
        {
            Assert.That(
                () =>
                    new FilterEffectExecutor(
                        targets,
                        builder,
                        new(RenderIntent.Delivery, RenderRequestPurpose.Auxiliary)
                        {
                            OutputScale = 1f,
                            WorkingScale = 1f,
                            MaxWorkingScale = float.PositiveInfinity,
                            DeviceGridOffset = default(Vector),
                            Budget = default(BufferDimensionBudget),
                        }
                    ),
                Throws.InstanceOf<ArgumentOutOfRangeException>()
            );
            Assert.That(
                () =>
                    new RenderTargetPool(
                        factory,
                        new RenderTargetPoolOptions { Budget = default(BufferDimensionBudget) }
                    ),
                Throws.InstanceOf<ArgumentOutOfRangeException>()
            );
        });
    }

    [Test]
    public void Fits_MeasuresBothAxesAgainstTheNamedBudget()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                BufferDimensionBudget.Named(DeviceBudget).Fits(new PixelSize(DeviceBudget, DeviceBudget)),
                Is.True
            );
            Assert.That(BufferDimensionBudget.Named(DeviceBudget).Fits(new PixelSize(DeviceBudget + 1, 1)), Is.False);
            Assert.That(BufferDimensionBudget.Named(DeviceBudget).Fits(new PixelSize(1, DeviceBudget + 1)), Is.False);
            Assert.That(
                BufferDimensionBudget
                    .Resolve(BufferBudgetScope.Allocation)
                    .Fits(new PixelSize(BufferDimensionBudget.EngineCeiling.MaxDimension, 1)),
                Is.EqualTo(
                    BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation).MaxDimension
                        >= BufferDimensionBudget.EngineCeiling.MaxDimension
                ),
                "without a named budget the active device's limit decides"
            );
            Assert.That(
                () => BufferDimensionBudget.Named(0).Fits(new PixelSize(1, 1)),
                Throws.InstanceOf<ArgumentOutOfRangeException>()
            );
        });
    }

    [Test]
    public void AnOverBudgetLease_IsDeclinedBeforeItReachesTheAllocator()
    {
        var factory = new RecordingCpuTargetFactory();
        using var registry = new RenderTargetPool(
            factory,
            new RenderTargetPoolOptions { Budget = BufferDimensionBudget.Named(DeviceBudget) }
        );
        using RenderTargetLeaseSession preview = registry.BeginSession(RenderIntent.Preview);

        var overBudget = new PixelSize(DeviceBudget + 1, 1);
        RenderTargetLease? declined = preview.TryAcquire(overBudget);
        using RenderTargetLease atBudget = preview.Acquire(new PixelSize(DeviceBudget, 1));

        Assert.Multiple(() =>
        {
            Assert.That(declined, Is.Null, "a preview drops the target it cannot attach");
            Assert.That(
                () => preview.Acquire(overBudget),
                Throws.InstanceOf<InvalidOperationException>().With.Message.Contains(DeviceBudget.ToString())
            );
            Assert.That(atBudget.Target.Width, Is.EqualTo(DeviceBudget));
            Assert.That(
                factory.Requests,
                Has.None.Matches<PixelSize>(size => size.Width > DeviceBudget || size.Height > DeviceBudget),
                "an attachment the device cannot make must never reach the allocator"
            );
        });
    }

    [Test]
    public void AnOverBudgetLease_FailsADeliveryRenderNamingTheLimit()
    {
        var factory = new RecordingCpuTargetFactory();
        using var registry = new RenderTargetPool(
            factory,
            new RenderTargetPoolOptions { Budget = BufferDimensionBudget.Named(DeviceBudget) }
        );
        using RenderTargetLeaseSession delivery = registry.BeginSession(RenderIntent.Delivery);

        Assert.Multiple(() =>
        {
            Assert.That(
                () => delivery.TryAcquire(new PixelSize(1, DeviceBudget + 1)),
                Throws.InstanceOf<InvalidOperationException>().With.Message.Contains(DeviceBudget.ToString()),
                "a delivery render never degrades"
            );
            Assert.That(factory.Requests, Is.Empty);
        });
    }

    [Test]
    public void AnOverBudgetMaterialization_DropsThePreviewContribution_WithoutAskingTheAllocator()
    {
        using var node = new OverBudgetSourceNode();
        var factory = new RecordingCpuTargetFactory();
        using RenderRequest request = CreateOverBudgetRequest(RenderIntent.Preview);
        using CompiledRenderRequest compiled = CompileOverBudgetRequest(request, node);
        using RenderTarget destination = new CpuRenderTarget(new PixelSize(8, 8));
        using var canvas = new ImmediateCanvas(destination, RenderIntent.Preview);
        using var registry = new RenderTargetPool(
            factory,
            new RenderTargetPoolOptions { Budget = BufferDimensionBudget.Named(DeviceBudget) }
        );
        using RenderTargetLeaseSession targets = registry.BeginSession(RenderIntent.Preview, destination);

        Assert.DoesNotThrow(
            () => new RenderRequestExecutor(targets).Execute(compiled, canvas),
            "a preview drops the contribution, and records the drop so the frame is not treated as whole"
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                node.ExecuteCalls,
                Is.GreaterThan(0),
                "the fixture must reach the materialization the budget then refuses"
            );
            Assert.That(
                factory.Requests,
                Has.None.Matches<PixelSize>(size => size.Width > DeviceBudget || size.Height > DeviceBudget),
                "an ordinary materialization must not ask for an over-budget attachment"
            );
            Assert.That(registry.Statistics.LeasedTargets, Is.Zero);
        });
    }

    [Test]
    public void AnOverBudgetMaterialization_StillFailsADeliveryRenderNamingTheLimit()
    {
        using var node = new OverBudgetSourceNode();
        var factory = new RecordingCpuTargetFactory();
        using RenderRequest request = CreateOverBudgetRequest(RenderIntent.Delivery);
        using CompiledRenderRequest compiled = CompileOverBudgetRequest(request, node);
        using RenderTarget destination = new CpuRenderTarget(new PixelSize(8, 8));
        using var canvas = new ImmediateCanvas(destination, RenderIntent.Delivery);
        using var registry = new RenderTargetPool(
            factory,
            new RenderTargetPoolOptions { Budget = BufferDimensionBudget.Named(DeviceBudget) }
        );
        using RenderTargetLeaseSession targets = registry.BeginSession(RenderIntent.Delivery, destination);

        InvalidOperationException? refusal = Assert.Throws<RenderTargetAllocationException>(() =>
            new RenderRequestExecutor(targets).Execute(compiled, canvas)
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                refusal!.Message,
                Does.Contain(DeviceBudget.ToString()),
                "an export must fail rather than deliver a frame missing the content it could not attach"
            );
            Assert.That(
                factory.Requests,
                Has.None.Matches<PixelSize>(size => size.Width > DeviceBudget || size.Height > DeviceBudget)
            );
            Assert.That(registry.Statistics.LeasedTargets, Is.Zero);
        });
    }

    [Test]
    public void ACallerSuppliedAllocator_IsMeasuredAgainstTheEngineCeiling_NotTheBoundDevicesLimit()
    {
        // Both pools are bound to the same device, so which budget each one gets can only follow from which
        // allocator fills its requests. The probes run on the render dispatcher, the only place the pool's
        // own allocator attaches through that device at all - off it, it rasters and both answer the ceiling.
        IGraphicsContext device = ContextAttaching(DeviceBudget);
        var atTheEngineCeiling = new PixelSize(BufferDimensionBudget.EngineCeiling.MaxDimension, 2);
        var factory = new RecordingCpuTargetFactory();
        using var callerAllocated = new RenderTargetPool(factory);
        using RenderTargetLeaseSession callerRequest = callerAllocated.BeginImplicitSession(
            RenderIntent.Preview,
            device
        );
        using var poolAllocated = new RenderTargetPool(factory: null);
        using RenderTargetLeaseSession poolRequest = poolAllocated.BeginImplicitSession(RenderIntent.Preview, device);

        (bool callerRefuses, int callerBudget, bool poolRefuses, int poolBudget) = RenderThread.Dispatcher.Invoke(() =>
        {
            bool callerRefused = callerAllocated.ExceedsBufferBudget(
                callerRequest,
                atTheEngineCeiling,
                out int callerMax
            );
            bool poolRefused = poolAllocated.ExceedsBufferBudget(poolRequest, atTheEngineCeiling, out int poolMax);
            return (callerRefused, callerMax, poolRefused, poolMax);
        });

        using RenderTargetLease lease = callerRequest.Acquire(atTheEngineCeiling);

        Assert.Multiple(() =>
        {
            Assert.That(callerBudget, Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension));
            Assert.That(callerRefuses, Is.False);
            Assert.That(
                factory.Requests,
                Is.EqualTo(new[] { atTheEngineCeiling }),
                "an allocator that never attaches through the shared context must be asked for what it can make"
            );
            Assert.That(lease.Target.Width, Is.EqualTo(atTheEngineCeiling.Width));
            Assert.That(
                poolBudget,
                Is.EqualTo(DeviceBudget),
                "the fixture must name a device below the engine ceiling, or the two budgets are indistinguishable"
            );
            Assert.That(poolRefuses, Is.True);
        });
    }

    [Test]
    public void TheEnginesOwnAllocator_IsStillRefusedPastTheBoundDevicesLimit()
    {
        var pastTheDevice = new PixelSize(DeviceBudget + 1, 1);
        using var pool = new RenderTargetPool(factory: null);
        using RenderTargetLeaseSession request = pool.BeginImplicitSession(
            RenderIntent.Preview,
            ContextAttaching(DeviceBudget)
        );

        // On the render dispatcher the named device's limit must bind before the pool's allocator attaches,
        // since an attachment the device cannot make is undefined behaviour; nothing here allocates.
        (int budget, bool refuses, bool acquired, RenderTargetLease? declined, Exception? refusal) =
            RenderThread.Dispatcher.Invoke(() =>
            {
                bool refused = pool.ExceedsBufferBudget(request, pastTheDevice, out int resolved);
                bool got = pool.TryAcquire(request, pastTheDevice, out RenderTargetLease? lease, out _);
                Exception? thrown = null;
                try
                {
                    pool.Acquire(request, new PixelSize(1, DeviceBudget + 1)).Dispose();
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }

                return (resolved, refused, got, lease, thrown);
            });

        Assert.Multiple(() =>
        {
            Assert.That(
                budget,
                Is.EqualTo(DeviceBudget),
                "the fixture must name a device below the engine ceiling, or the two budgets are indistinguishable"
            );
            Assert.That(refuses, Is.True);
            Assert.That(acquired, Is.False, "the pool attaches this one itself, so the device's limit binds it");
            Assert.That(declined, Is.Null);
            Assert.That(
                refusal,
                Is.InstanceOf<InvalidOperationException>().With.Message.Contains(DeviceBudget.ToString())
            );
            Assert.That(
                pool.Statistics.Creates,
                Is.Zero,
                "an attachment the bound device cannot make must never reach the allocator"
            );
        });
    }

    [Test]
    public void TheAllocationPathDecidesTheBudget_NotWhicheverContextIsInstalled()
    {
        IGraphicsContext device = ContextAttaching(DeviceBudget);

        // The one decision both the allocation and its budget read. Off the render thread
        // RenderTarget.Create rasters, so the installed context bounds nothing; on it the allocation
        // attaches, so the device's limit binds.
        IGraphicsContext? offRenderThread = RenderTarget.ResolveCreationContext(device);
        IGraphicsContext? onRenderThread = RenderThread.Dispatcher.Invoke(() =>
            RenderTarget.ResolveCreationContext(device)
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                RenderThread.Dispatcher.CheckAccess(),
                Is.False,
                "the fixture must ask from off the render thread"
            );
            Assert.That(offRenderThread, Is.Null);
            Assert.That(onRenderThread, Is.SameAs(device));
            Assert.That(
                BufferDimensionBudget.ForDevice(offRenderThread).MaxDimension,
                Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension)
            );
            Assert.That(BufferDimensionBudget.ForDevice(onRenderThread).MaxDimension, Is.EqualTo(DeviceBudget));
        });
    }

    [Test]
    public void AnOffRenderThreadRender_IsBudgetedAgainstTheCpuRasterItAllocates()
    {
        // Nothing here runs on the render thread, so RenderTarget.Create rasters on the CPU whatever context
        // the request names, and no device's attachment limit bounds what it allocates. The limit is the
        // named mock's rather than the running machine's, so the sub-ceiling device is forced on any GPU.
        Assert.That(RenderThread.Dispatcher.CheckAccess(), Is.False, "the case only arises off the render thread");
        var pastTheDevice = new PixelSize(DeviceBudget + 1, 1);
        using var pool = new RenderTargetPool(factory: null);
        using RenderTargetLeaseSession request = pool.BeginImplicitSession(
            RenderIntent.Preview,
            ContextAttaching(DeviceBudget)
        );

        bool refuses = pool.ExceedsBufferBudget(request, pastTheDevice, out int budget);
        bool acquired = pool.TryAcquire(request, pastTheDevice, out RenderTargetLease? lease, out _);

        using (lease)
        {
            Assert.Multiple(() =>
            {
                Assert.That(
                    budget,
                    Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension),
                    "a CPU raster answers to the engine ceiling, not to a device it never reaches"
                );
                Assert.That(refuses, Is.False);
                Assert.That(acquired, Is.True, "a valid CPU render must not be refused before it allocates");
                Assert.That(lease?.Target.Width, Is.EqualTo(pastTheDevice.Width));
            });
        }
    }

    [Test]
    public void ACallerSuppliedAllocatorThatDeclines_SurfacesAsADeclineNotABudgetRefusal()
    {
        // Within the engine ceiling and past what a sub-ceiling device could attach, so the allocator's own
        // refusal is the only one left to report.
        var declined = new PixelSize(BufferDimensionBudget.EngineCeiling.MaxDimension, 1);
        var factory = new DecliningTargetFactory();
        using var registry = new RenderTargetPool(factory);
        using RenderTargetLeaseSession delivery = registry.BeginSession(RenderIntent.Delivery);

        InvalidOperationException? refusal = Assert.Throws<RenderTargetAllocationException>(() =>
            delivery.Acquire(declined)
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                factory.Calls,
                Is.EqualTo(1),
                "the allocator decides what it can make; a device budget must not pre-empt it"
            );
            Assert.That(refusal!.Message, Does.Contain("could not allocate"));
            Assert.That(refusal.Message, Does.Not.Contain("can attach"));
        });
    }

    [Test]
    public void ABudgetTakenBeforeTheFirstDevice_MeasuresAgainstTheDeviceTheAllocationWillBuild()
    {
        var pastTheDevice = new PixelSize(DeviceBudget + 1, 1);
        Mock<IGraphicsContext> device = MockAttaching(DeviceBudget);

        (bool pinnedNothing, bool refuses, int budget) = WithAllocationDevice(device.Object, () =>
            RenderThread.Dispatcher.Invoke(() =>
            {
                // Nothing installed is the state this case is about, and the suite cannot assume it: any
                // earlier test may have left a real device behind. Standing in for the installed state is
                // what makes the fixture reach the un-pinned branch on every machine.
                InstalledGraphics live = GraphicsContextFactory.ExchangeInstalledGraphics(
                    new InstalledGraphics(null, null, null, FailedToInitialize: false)
                );
                try
                {
                    using var pool = new RenderTargetPool(factory: null);
                    using RenderTargetLeaseSession request = pool.BeginSession(RenderIntent.Preview);
                    bool absent = GraphicsContextFactory.SharedContext is null;
                    bool refused = pool.ExceedsBufferBudget(request, pastTheDevice, out int resolved);
                    return (absent, refused, resolved);
                }
                finally
                {
                    GraphicsContextFactory.ExchangeInstalledGraphics(live);
                }
            })
        );

        Assert.Multiple(() =>
        {
            Assert.That(pinnedNothing, Is.True, "the fixture must open the request with no context installed");
            Assert.That(
                budget,
                Is.EqualTo(DeviceBudget),
                "the engine ceiling here would let through an attachment the device about to be built cannot make"
            );
            Assert.That(refuses, Is.True);
            AssertNeverAttached(device);
        });
    }

    [Test]
    public void ARootSurfacePastTheDevicesLimit_IsRefusedBeforeItReachesTheAllocator()
    {
        Mock<IGraphicsContext> device = MockAttaching(DeviceBudget);

        Exception? refusal = WithAllocationDevice(device.Object, () =>
        {
            try
            {
                // Within the engine ceiling and past what this device can attach, so only the device's own
                // limit is left to refuse it.
                using var renderer = new Renderer(DeviceBudget + 1, 1, RenderIntent.Delivery);
                return null;
            }
            catch (Exception ex)
            {
                // The construction runs through Dispatcher.Invoke, which reports whatever it caught as the
                // aggregate of a faulted task.
                return ex is AggregateException aggregate ? aggregate.Flatten().InnerException : ex;
            }
        });

        Assert.Multiple(() =>
        {
            Assert.That(
                refusal,
                Is.InstanceOf<InvalidOperationException>().With.Message.Contains(DeviceBudget.ToString()),
                "the root surface must report the limit it could not fit, as a pooled refusal does"
            );
            AssertNeverAttached(device);
        });
    }

    [Test]
    public void ADirectCreatePastTheDevicesLimit_IsRefusedBeforeItReachesTheAllocator()
    {
        Mock<IGraphicsContext> device = MockAttaching(DeviceBudget);

        // Within the engine ceiling and past what this device can attach, so only the device's own limit is
        // left to refuse it. The render thread is what makes the factory attach rather than raster.
        RenderTarget? created = WithAllocationDevice(device.Object, () =>
            RenderThread.Dispatcher.Invoke(() => RenderTarget.Create(DeviceBudget + 1, 1))
        );
        created?.Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.Null, "a refused allocation must not hand back a target");
            AssertNeverAttached(device);
        });
    }

    [Test]
    public void ARootSurfaceAllocationFailure_ReportsItsSizeAndPreservesTheBackendReason()
    {
        Mock<IGraphicsContext> device = MockAttaching(DeviceBudget);
        var reason = new InvalidOperationException("The device ran out of memory.");
        device.Setup(c => c.CreateTexture2D(4, 4, TextureFormat.RGBA16Float)).Throws(reason);

        Exception? failure = Assert.Catch(() => WithAllocationDevice(device.Object, () =>
            {
                using var renderer = new Renderer(4, 4, RenderIntent.Delivery);
                return 0;
            }));
        RenderTargetAllocationException? allocation = ExceptionHelpers.Find<RenderTargetAllocationException>(failure!);
        Assert.That(allocation, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(allocation!.DeviceSize, Is.EqualTo(new PixelSize(4, 4)));
            Assert.That(allocation.MaxDimension, Is.Null);
            Assert.That(allocation.InnerException, Is.SameAs(reason));
        });
    }

    // Why a direct Create made nothing travels with the allocation error, so a failure in CI names it (#3285).
    [TestCase(false)]
    [TestCase(true)]
    public void AnAllocationError_CarriesWhyTheTargetWasNotMade(bool wrapDeclined)
    {
        Mock<IGraphicsContext> device = MockAttaching(DeviceBudget);
        var failure = new InvalidOperationException("The device ran out of memory.");
        if (wrapDeclined)
        {
            var texture = new Mock<ITexture2D>();
            texture.Setup(t => t.CreateSkiaSurface()).Returns((SKSurface)null!);
            device.Setup(c => c.CreateTexture2D(4, 4, TextureFormat.RGBA16Float)).Returns(texture.Object);
        }
        else
        {
            device.Setup(c => c.CreateTexture2D(4, 4, TextureFormat.RGBA16Float)).Throws(failure);
        }

        Exception? reason = WithAllocationDevice(device.Object, () =>
            RenderThread.Dispatcher.Invoke(() =>
            {
                using RenderTarget? created = RenderTarget.Create(4, 4);
                return RenderTargetPool.CreateAllocationFailure(new PixelSize(4, 4)).InnerException;
            })
        );

        Assert.That(reason, wrapDeclined ? Has.Message.Contains("Skia made no surface") : Is.SameAs(failure));
    }

    [Test]
    public void ADirectCreateOffTheRenderThread_IsStillAllocatedPastTheDevicesLimit()
    {
        Assert.That(RenderThread.Dispatcher.CheckAccess(), Is.False, "the case only arises off the render thread");
        Mock<IGraphicsContext> device = MockAttaching(DeviceBudget);

        RenderTarget? created = WithAllocationDevice(device.Object, () => RenderTarget.Create(DeviceBudget + 1, 1));

        using (created)
        {
            Assert.Multiple(() =>
            {
                Assert.That(created, Is.Not.Null, "a CPU raster answers to no device's attachment limit");
                Assert.That(created!.Width, Is.EqualTo(DeviceBudget + 1));
                AssertNeverAttached(device);
            });
        }
    }

    [Test]
    public void RootSurfacePreValidation_FollowsTheDeviceRatherThanTheEngineCeiling()
    {
        // 4K at 4x is 15360x8640: inside the engine ceiling, past a device that tops out at 8192.
        var frame = new PixelSize(3840, 2160);
        Mock<IGraphicsContext> device = MockAttaching(DeviceBudget);

        (bool supersampleFitsCeiling, bool supersampleFitsDevice, bool saveFrameFitsCeiling, bool saveFrameFitsDevice) =
            WithInstalledDevice(device.Object, () =>
                RenderThread.Dispatcher.Invoke(() =>
                    (
                        ExportSupersampling.FitsBufferLimit(frame, 4, BufferDimensionBudget.EngineCeiling),
                        ExportSupersampling.FitsBufferLimit(frame, 4, PredictedBudget()),
                        SaveFrameScale.FitsBufferLimit(frame, 4f, BufferDimensionBudget.EngineCeiling),
                        SaveFrameScale.FitsBufferLimit(frame, 4f, PredictedBudget())
                    )
                )
            );

        Assert.Multiple(() =>
        {
            Assert.That(
                supersampleFitsCeiling,
                Is.True,
                "the fixture must clear the engine ceiling, or the two budgets are indistinguishable"
            );
            Assert.That(saveFrameFitsCeiling, Is.True);
            Assert.That(supersampleFitsDevice, Is.False);
            Assert.That(saveFrameFitsDevice, Is.False);
        });
    }

    [Test]
    public void RootSurfacePreValidation_FollowsTheDeviceFromOffTheRenderDispatcher()
    {
        // 4K at 4x is 15360x8640: inside the engine ceiling, past a device that tops out at 8192.
        var frame = new PixelSize(3840, 2160);
        Mock<IGraphicsContext> device = MockAttaching(DeviceBudget);

        (int allocationLimit, int predicted, bool supersampleFits, bool saveFrameFits) = WithInstalledDevice(
            device.Object,
            () =>
                (
                    BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation).MaxDimension,
                    BufferDimensionBudget.Resolve(BufferBudgetScope.Prediction).MaxDimension,
                    ExportSupersampling.FitsBufferLimit(frame, 4, PredictedBudget()),
                    SaveFrameScale.FitsBufferLimit(frame, 4f, PredictedBudget())
                )
        );

        Assert.Multiple(() =>
        {
            Assert.That(Dispatcher.Current, Is.Null, "the fixture must ask from where the dialogs ask");
            Assert.That(
                allocationLimit,
                Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension),
                "a buffer allocated here is rastered on the CPU, so the device must still not bound it"
            );
            Assert.That(
                predicted,
                Is.EqualTo(DeviceBudget),
                "what the render thread will resolve is a different question, and the device answers it"
            );
            Assert.That(supersampleFits, Is.False);
            Assert.That(saveFrameFits, Is.False);
            AssertNeverAttached(device);
        });
    }

    [Test]
    public void APredictedBudget_AnswersWhatTheRenderThreadResolvesForItsOwnAllocation()
    {
        Mock<IGraphicsContext> device = MockAttaching(DeviceBudget);

        (int predictedOffIt, int resolvedOnIt) = WithInstalledDevice(device.Object, () =>
            (
                BufferDimensionBudget.Resolve(BufferBudgetScope.Prediction).MaxDimension,
                RenderThread.Dispatcher.Invoke(() =>
                    BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation).MaxDimension
                )
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                RenderThread.Dispatcher.CheckAccess(),
                Is.False,
                "the prediction must be taken from off the render thread"
            );
            Assert.That(resolvedOnIt, Is.EqualTo(DeviceBudget));
            Assert.That(predictedOffIt, Is.EqualTo(resolvedOnIt));
            AssertNeverAttached(device);
        });
    }

    [Test]
    public void APredictedBudget_BoundsAnUnbuiltDeviceByTheEngineCeiling()
    {
        Mock<IGraphicsContext> pastTheCeiling = MockAttaching(BufferDimensionBudget.EngineCeiling.MaxDimension * 2);

        int withoutADevice = WithInstalledDevice(device: null, () => PredictedBudget().MaxDimension);
        int withARoomierDevice = WithInstalledDevice(pastTheCeiling.Object, () => PredictedBudget().MaxDimension);

        Assert.Multiple(() =>
        {
            Assert.That(
                withoutADevice,
                Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension),
                "nothing is built to measure, so the answer is the bound every measurement satisfies"
            );
            Assert.That(
                withARoomierDevice,
                Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension),
                "and a device that attaches more is still held to the engine's own ceiling"
            );
            AssertNeverAttached(pastTheCeiling);
        });
    }

    [Test]
    public void AParticleUnionPastTheDeviceLimit_IsClippedRatherThanLeftForThePoolToRefuse()
    {
        int underTheEngineCeiling = WidestParticleAllocation(device: null, ParticleUnionWidth);
        int onASubCeilingDevice = WidestParticleAllocation(ContextAttaching(DeviceBudget), ParticleUnionWidth);

        Assert.Multiple(() =>
        {
            Assert.That(
                underTheEngineCeiling,
                Is.GreaterThan(DeviceBudget).And.LessThan(BufferDimensionBudget.EngineCeiling.MaxDimension),
                "the fixture must produce a union the engine ceiling admits and the device cannot attach"
            );
            Assert.That(
                onASubCeilingDevice,
                Is.LessThanOrEqualTo(DeviceBudget),
                "a union the pool would refuse has to be clipped to its owning target while recording, or "
                    + "the emitter drops out of a preview and fails a delivery render"
            );
        });
    }

    [Test]
    public void ADeviceClampedEffectItem_IsNeverKeyedOnThePlannedDensity()
    {
        float plannedDensity = BufferDimensionBudget.EngineCeiling.ClampWorkingScaleToExactFootprint(
            s_overBudgetDomain,
            1f
        );
        FilterEffect effect = CreateDeviceClampedCustomEffect();
        var effectNode = new FilterEffectRenderNode(effect.ToResource(CompositionContext.Default));
        using var pipeline = ScaleRecordingTestHelper.Pipeline(
            ScaleRecordingTestHelper.Source(EffectiveScale.At(1), s_overBudgetDomain),
            effectNode
        );
        for (int i = 0; i < RenderNodeCache.StableRequestCount; i++)
            RenderNodeCacheLifecycle.Create(effectNode).CompleteSuccessfully(advanceWarmup: true);

        RenderCacheDecision[] segmentDecisions = ResolveEffectSegmentDecisions(pipeline);
        using var renderer = new RenderNodeRenderer(
            pipeline,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                CacheOptions = RenderCacheOptions.Enabled,
                OutputScale = 1,
                MaxWorkingScale = 1,
                TargetDomain = s_overBudgetDomain,
                Purpose = RenderRequestPurpose.Frame,
            },
            new RecordingCpuTargetFactory()
        );

        using RenderNodeRasterization first = renderer.Rasterize();
        using RenderNodeRasterization second = renderer.Rasterize();

        Assert.Multiple(() =>
        {
            Assert.That(
                plannedDensity,
                Is.EqualTo(1f),
                "the fixture must plan at a density the engine ceiling leaves alone"
            );
            Assert.That(
                s_lastPublishedDensity,
                Is.LessThan(plannedDensity),
                "the fixture must publish a target the device clamped below the planned density"
            );
            Assert.That(
                segmentDecisions,
                Is.Not.Empty,
                "the fixture must reach the cache candidate whose key the clamped density would break"
            );
            Assert.That(
                segmentDecisions,
                Has.All.Property(nameof(RenderCacheDecision.Kind)).EqualTo(RenderCacheResolutionKind.Bypass)
            );
            Assert.That(first.IsEmpty, Is.False);
            Assert.That(second.IsEmpty, Is.False);
            Assert.That(
                effectNode.Cache.IsCached,
                Is.False,
                "pixels that exist only at the clamped density must not be stored under the planned key"
            );
            Assert.That(
                second.Bitmap!.GetPixelSpan().SequenceEqual(first.Bitmap!.GetPixelSpan()),
                Is.True,
                "the repeated frame must recompute the segment rather than reuse a mismatched entry"
            );
        });
    }

    /// <summary>
    /// Every cache decision covering a filter-effect segment that materializes through the effect-item path.
    /// </summary>
    private static RenderCacheDecision[] ResolveEffectSegmentDecisions(RenderNode node)
    {
        using var request = new RenderRequest(
            new RenderRequestOptions(
                RenderIntent.Preview,
                RenderRequestPurpose.Frame,
                targetDomain: s_overBudgetDomain,
                outputScale: 1,
                maxWorkingScale: 1,
                cachePolicy: RenderCacheOptions.Enabled
            )
        );
        RecordedRenderGraph graph = new RenderRequestRecorder(request).Record(node);
        var compiler = new RenderRequestCompiler(
            renderCacheContext: new RenderCacheResolutionContext(
                RenderCacheFormatIdentity.LinearPremultipliedRgba16Float,
                new RenderCacheDeviceContextIdentity("device", "context")
            )
        );
        using CompiledRenderRequest compiled = compiler.Compile(request, graph);
        Dictionary<RenderFragmentId, RenderFragmentReference> references = graph.Fragments.ToDictionary(
            static fragment => fragment.Id!.Value,
            static fragment => fragment
        );
        return
        [
            .. compiled.CacheResolution.Decisions.Where(decision =>
                references.TryGetValue(decision.Candidate.FragmentId, out RenderFragmentReference? reference)
                && reference.Kind == RenderFragmentKind.FilterEffectSegment
                && !FilterEffectSegmentDirectReplaySupport.CanMaterialize(reference)
            ),
        ];
    }

    private static RenderRequest CreateOverBudgetRequest(RenderIntent intent) =>
        new(
            new RenderRequestOptions(
                intent,
                RenderRequestPurpose.Frame,
                targetDomain: s_overBudgetDomain,
                requestedRegion: s_overBudgetDomain,
                outputScale: 1,
                maxWorkingScale: 1,
                cachePolicy: RenderCacheOptions.Disabled
            )
        );

    private static CompiledRenderRequest CompileOverBudgetRequest(RenderRequest request, RenderNode node) =>
        new RenderRequestCompiler().Compile(request, new RenderRequestRecorder(request).Record(node));

    /// <summary>
    /// The widest buffer a particle emitter asks for when one particle sits <paramref name="unionWidth"/>
    /// logical pixels away, with <paramref name="device"/> installed as the shared context.
    /// </summary>
    /// <remarks>The pool refuses this allocation on a real device, so the clip decision is read from the request;
    /// the strict device fails any query beyond its limit and whether it renders 3D.</remarks>
    private static int WidestParticleAllocation(IGraphicsContext? device, float unionWidth)
    {
        var emitter = new ParticleEmitter
        {
            Seed = { Value = 7 },
            EmissionRate = { Value = 4 },
            Lifetime = { Value = 1.2f },
            MaxParticles = { Value = 8 },
            Speed = { Value = 0 },
            SpeedRandom = { Value = 0 },
            Gravity = { Value = 0 },
            Spread = { Value = 0 },
            ParticleSize = { Value = 40 },
            ParticleColor = { Value = Colors.OrangeRed },
            // An effect that may read its input anywhere needs the whole union, which a frame alone would only
            // draw the visible part of.
            FilterEffect =
            {
                Value = new SKSLScriptEffect
                {
                    Script =
                    {
                        Value = "uniform shader src;\nhalf4 main(float2 c) { return src.eval(c + float2(1.0, 0.0)); }",
                    },
                },
            },
        };
        using ParticleEmitter.Resource resource = emitter.ToResource(new CompositionContext(MediaTime.FromSeconds(1)));

        // The simulator owns the buffer the render node reads, so poking it here is how a fixture reaches a
        // single distant particle the emitter's own properties can only produce for all of them.
        Span<Particle> particles = MemoryMarshal.AsMemory(resource.GetAliveParticles()).Span;
        Assert.That(
            particles.Length,
            Is.GreaterThan(1),
            "the fixture must emit several particles so one can be singled out"
        );
        particles[0].X = unionWidth;

        using var root = new DrawableRenderNode(resource);
        using (var recording = new GraphicsContext2D(root, s_particleFrame, outputScale: 1))
            resource.Render(recording);

        var factory = new RecordingCpuTargetFactory();
        using var renderer = new RenderNodeRenderer(
            root,
            new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Preview,
                TargetDomain = new Rect(default, s_particleFrame),
                OutputScale = 1,
                MaxWorkingScale = 1,
                CacheOptions = RenderCacheOptions.Disabled,
                Purpose = RenderRequestPurpose.Frame,
            },
            factory
        );
        using var destination = new CpuRenderTarget(
            new PixelSize((int)s_particleFrame.Width, (int)s_particleFrame.Height)
        );
        using var canvas = new ImmediateCanvas(destination, RenderIntent.Preview, logicalSize: s_particleFrame);

        WithInstalledDevice<object?>(device, () =>
        {
            renderer.Render(canvas);
            return null;
        });

        Assert.That(factory.Requests, Is.Not.Empty, "the fixture must reach the particle layer allocation");
        return factory.Requests.Max(static size => size.Width);
    }

    /// <summary>The budget the export and save-frame dialogs pre-validate against.</summary>
    private static BufferDimensionBudget PredictedBudget() =>
        BufferDimensionBudget.Resolve(BufferBudgetScope.Prediction);

    private static IGraphicsContext ContextAttaching(int maxAttachmentDimension) =>
        MockAttaching(maxAttachmentDimension).Object;

    private static Mock<IGraphicsContext> MockAttaching(int maxAttachmentDimension)
    {
        var context = new Mock<IGraphicsContext>(MockBehavior.Strict);
        context.SetupGet(c => c.MaxAttachmentDimension).Returns(maxAttachmentDimension);
        // Every production backend renders 3D; the renderer reads this, and the 3D extent limits beside it,
        // when it settles each request. The cube limit is a real device's, so it constrains nothing here.
        context.SetupGet(c => c.Supports3DRendering).Returns(true);
        context.SetupGet(c => c.MaxCubeFaceDimension).Returns(8192);
        return context;
    }

    /// <summary>Runs <paramref name="body"/> with <paramref name="device"/> installed as the shared context.</summary>
    /// <remarks>A caller that cannot build a device reads the installed one; standing in for it forces a
    /// sub-ceiling device on any GPU.</remarks>
    private static T WithInstalledDevice<T>(IGraphicsContext? device, Func<T> body)
    {
        InstalledGraphics previous = GraphicsContextFactory.ExchangeInstalledGraphics(
            new InstalledGraphics(device, null, null, FailedToInitialize: false)
        );
        try
        {
            return body();
        }
        finally
        {
            GraphicsContextFactory.ExchangeInstalledGraphics(previous);
        }
    }

    /// <summary>Runs <paramref name="body"/> with <paramref name="device"/> as the context an allocation builds.</summary>
    private static T WithAllocationDevice<T>(IGraphicsContext device, Func<T> body)
    {
        Func<IGraphicsContext?> previous = RenderTarget.ExchangeAllocationContext(() => device);
        try
        {
            return body();
        }
        finally
        {
            RenderTarget.ExchangeAllocationContext(previous);
        }
    }

    private static void AssertNeverAttached(Mock<IGraphicsContext> device) =>
        device.Verify(
            c => c.CreateTexture2D(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<TextureFormat>()),
            Times.Never,
            "an attachment the device cannot make must never reach the allocator"
        );

    private sealed class OverBudgetSourceNode : RenderNode
    {
        public int ExecuteCalls { get; private set; }

        public override void Process(RenderNodeContext context)
        {
            context.Publish(
                context.OpaqueSource(
                    OpaqueRenderDescription.Create<Action<OpaqueRenderSession>>(
                        session =>
                        {
                            ExecuteCalls++;
                            using OpaqueRenderOutput output = session.CreateOutput(s_overBudgetDomain);
                            output.Canvas.Use(canvas => canvas.Clear(Color.FromArgb(255, 100, 149, 237)));
                            session.Publish(output);
                        },
                        static (session, execute) => execute(session),
                        OpaqueRenderBoundsContract.Source(s_overBudgetDomain),
                        RenderHitTestContract.OutputBounds,
                        RenderValueCardinality.Single,
                        RenderScaleContract.MaterializeAtWorkingScale
                    )
                )
            );
        }
    }

    private sealed class DecliningTargetFactory : IRenderTargetFactory
    {
        public int Calls { get; private set; }

        public RenderTarget? Create(RenderTargetAllocationDescriptor allocation)
        {
            Calls++;
            return null;
        }
    }

    private sealed class RecordingCpuTargetFactory : IRenderTargetFactory
    {
        public List<PixelSize> Requests { get; } = [];

        public RenderTarget Create(RenderTargetAllocationDescriptor allocation)
        {
            Requests.Add(allocation.DeviceSize);
            return new CpuRenderTarget(allocation.DeviceSize);
        }
    }

    /// <summary>
    /// An effect item that publishes at the density a device attaching <see cref="DeviceBudget"/> would have
    /// allocated, which is what <c>CustomFilterEffectContext.CreateTarget</c> hands back on such a device.
    /// </summary>
    private static FilterEffect CreateDeviceClampedCustomEffect() =>
        new EffectItemSuffixCallbackFilterEffect(
            static (context, _) =>
                context.CustomEffect(
                    0,
                    static (_, execution) =>
                        execution.ForEach(
                            (_, source) =>
                            {
                                float density = BufferDimensionBudget
                                    .Named(DeviceBudget)
                                    .ClampWorkingScale(new Rect(default, source.Bounds.Size), execution.WorkingScale);
                                (int width, int height) = CustomFilterEffectContext.DeviceBufferSize(
                                    source.Bounds,
                                    density
                                );
                                using RenderTarget backing = new CpuRenderTarget(new PixelSize(width, height));
                                var replacement = new EffectTarget(backing, source.Bounds, EffectiveScale.At(density));
                                using (ImmediateCanvas canvas = execution.Open(replacement))
                                {
                                    canvas.Clear();
                                    source.Draw(canvas);
                                }

                                s_lastPublishedDensity = density;
                                return replacement;
                            }
                        ),
                    static (_, bounds) => bounds
                )
        );
}
