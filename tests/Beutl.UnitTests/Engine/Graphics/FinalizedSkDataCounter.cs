using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics;

/// <summary>
/// Counts the <see cref="SKData"/> objects the runtime finalizes, from its FinalizeObject events, so a test can tell a path
/// that disposes the data it makes from one that leaves it to the finalizer.
/// </summary>
internal sealed class FinalizedSkDataCounter : EventListener
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);
    private readonly object _gate = new();
    private readonly Dictionary<ulong, Type?> _types = [];
    private long _finalized;
    private long _fences;
    private long _drained;

    protected override void OnEventSourceCreated(EventSource source)
    {
        // FinalizeObject is a Verbose event under the GC keyword.
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1);
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (eventData.EventName != "FinalizeObject" || eventData.PayloadNames is null || eventData.Payload is null)
            return;

        int index = eventData.PayloadNames.IndexOf("TypeID");
        if (index < 0)
            return;

        lock (_gate)
        {
            Type? type = Resolve(eventData.Payload[index]);
            if (type == typeof(SKData))
            {
                _finalized++;
            }
            else if (type == typeof(Fence))
            {
                _fences++;
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>
    /// Runs the finalizer over everything that has become garbage and returns how many <see cref="SKData"/> objects it
    /// finalized since the last call.
    /// </summary>
    public long Drain()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        // The finalizer thread reports each object just before it runs its finalizer, so once a fence made now is
        // reported, so is every object finalized above.
        long fence;
        lock (_gate)
            fence = _fences + 1;
        MakeFence();
        GC.Collect();
        GC.WaitForPendingFinalizers();

        lock (_gate)
        {
            DateTime deadline = DateTime.UtcNow + s_timeout;
            while (_fences < fence)
            {
                TimeSpan left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero)
                    throw new TimeoutException("The runtime reported no FinalizeObject event for the fence.");
                Monitor.Wait(_gate, left);
            }

            long since = _finalized - _drained;
            _drained = _finalized;
            return since;
        }
    }

    private Type? Resolve(object? id)
    {
        ulong key = id switch
        {
            IntPtr pointer => (ulong)(long)pointer,
            UIntPtr pointer => (ulong)pointer,
            ulong value => value,
            long value => (ulong)value,
            _ => Convert.ToUInt64(id),
        };
        if (!_types.TryGetValue(key, out Type? type))
        {
            type = Type.GetTypeFromHandle(RuntimeTypeHandle.FromIntPtr((nint)key));
            _types[key] = type;
        }

        return type;
    }

    /// <summary>
    /// Makes <paramref name="count"/> shaders through SkiaSharp's own overload, which leaves each copy of the uniforms to the
    /// finalizer, so a test can show the counter sees them.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void LeaveCopiesToTheFinalizer(int count)
    {
        using SKRuntimeEffect effect = SKRuntimeEffect.CreateShader("uniform half4 color; half4 main(float2 p) { return color; }", out string? errors)
                                       ?? throw new InvalidOperationException(errors);
        using var uniforms = new SKRuntimeEffectUniforms(effect);
        for (int i = 0; i < count; i++)
        {
            uniforms["color"] = new[] { i / (float)count, 0f, 0f, 1f };
            using SKShader shader = effect.ToShader(uniforms);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MakeFence() => _ = new Fence();

    private sealed class Fence
    {
        ~Fence()
        {
        }
    }
}
