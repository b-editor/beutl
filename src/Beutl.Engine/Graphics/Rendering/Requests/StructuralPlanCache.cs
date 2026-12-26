using Beutl.Graphics.Shaders;

namespace Beutl.Graphics.Rendering.Requests;

/// <summary>
/// Retains the last structural request family for a renderer. Each parent-first depth-first family slot keeps
/// one graph-independent index plan, reused only when the complete structural identity compares equal.
/// </summary>
internal sealed class StructuralPlanCache : IDisposable
{
    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];
    private long _hits;
    private long _misses;
    private long _compilations;
    private long _replacements;
    private bool _disposed;

    public StructuralPlanCacheStatistics Statistics
    {
        get
        {
            lock (_gate)
            {
                return new StructuralPlanCacheStatistics(_hits, _misses, _compilations, _replacements, _entries.Count);
            }
        }
    }

    public ExecutionIslandPlan GetOrCompile<TState>(
        StructuralPlanIdentity identity,
        TState state,
        Func<TState, ExecutionIslandPlan> compile,
        int familySlot = 0
    )
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(compile);
        return GetOrCompile(
            (Identity: identity, State: state, Compile: compile),
            static (entry, args) => entry.Equals(args.Identity),
            static args => args.Identity,
            static args => args.Compile(args.State),
            familySlot
        );
    }

    /// <summary>
    /// Returns the slot's plan when the graph's structure matches it, and builds the identity of a structure only
    /// to store it with the plan compiled for it.
    /// </summary>
    public ExecutionIslandPlan GetOrCompile<TState>(
        RenderRequestPlanIdentity request,
        RecordedRenderGraph graph,
        SkslBackendBudget shaderBudget,
        RenderCacheResolution cacheResolution,
        TState state,
        Func<TState, ExecutionIslandPlan> compile,
        int familySlot = 0
    )
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(shaderBudget);
        ArgumentNullException.ThrowIfNull(compile);
        return GetOrCompile(
            (
                Request: request,
                Graph: graph,
                ShaderBudget: shaderBudget,
                CacheResolution: cacheResolution,
                State: state,
                Compile: compile
            ),
            static (entry, args) => entry.Matches(args.Request, args.Graph, args.ShaderBudget, args.CacheResolution),
            static args =>
                StructuralPlanIdentity.Create(args.Request, args.Graph, args.ShaderBudget, args.CacheResolution),
            static args => args.Compile(args.State),
            familySlot
        );
    }

    private ExecutionIslandPlan GetOrCompile<TArgs>(
        TArgs args,
        Func<StructuralPlanIdentity, TArgs, bool> matches,
        Func<TArgs, StructuralPlanIdentity> createIdentity,
        Func<TArgs, ExecutionIslandPlan> compile,
        int familySlot
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(familySlot);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (familySlot > _entries.Count)
            {
                throw new InvalidOperationException(
                    "Structural-plan family slots must be requested in parent-first depth-first order."
                );
            }

            bool replacing = familySlot < _entries.Count;
            if (replacing && matches(_entries[familySlot].Identity, args))
            {
                _hits++;
                return _entries[familySlot].Plan;
            }

            StructuralPlanIdentity identity = createIdentity(args);
            _misses++;
            ExecutionIslandPlan compiled = compile(args);
            if (replacing)
            {
                _replacements++;
                _entries[familySlot] = new Entry(identity, compiled);
            }
            else
            {
                _entries.Add(new Entry(identity, compiled));
            }
            _compilations++;
            return compiled;
        }
    }

    public void RetainFamilySlots(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (count >= _entries.Count)
                return;
            _entries.RemoveRange(count, _entries.Count - count);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _entries.Clear();
        }
    }

    private readonly record struct Entry(StructuralPlanIdentity Identity, ExecutionIslandPlan Plan);
}

internal readonly record struct StructuralCacheBoundaryIdentity(int FragmentIndex, RenderCacheResolutionKind Kind);
