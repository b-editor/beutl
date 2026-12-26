using System.Linq;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Media;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Cache;

public class RenderNodeCacheTests
{
    [Test]
    public void Reset_StopsReleasingTargetsAfterTheFirstCleanupFailure()
    {
        using var node = new ContainerRenderNode();
        using var remaining = new CpuRenderTarget(1, 1);
        var failure = new IOException("cache cleanup failed");
        using var faulting = new FailureTestRenderTarget(new PixelSize(1, 1), failure);
        var bounds = new Rect(0, 0, 1, 1);
        RenderNodeCachePublication publication = RenderCacheTestSupport.CreatePublication(
            node.Cache,
            remaining,
            bounds
        );
        RenderNodeCachedValue failedValue = RenderCacheTestSupport
            .CreatePublication(node.Cache, faulting, bounds)
            .Values[0];
        RenderNodeCache.PublishAtomically([publication with { Values = [.. publication.Values, failedValue] }]);

        Assert.That(Assert.Throws<IOException>(node.Cache.Reset), Is.SameAs(failure));
        Assert.That(node.Cache.IsCached, Is.False);
        Assert.That(faulting.IsDisposed, Is.True);
        Assert.That(remaining.IsDisposed, Is.False);
    }

    [Test]
    public void PublicationCleanupFailure_LeavesLaterOldCachesAloneAndKeepsTheNewTargets()
    {
        using var first = new ContainerRenderNode();
        using var second = new ContainerRenderNode();
        using var remaining = new CpuRenderTarget(1, 1);
        var failure = new IOException("old cache cleanup failed");
        using var faulting = new FailureTestRenderTarget(new PixelSize(1, 1), failure);
        using var firstReplacement = new CpuRenderTarget(1, 1);
        using var secondReplacement = new CpuRenderTarget(1, 1);
        var bounds = new Rect(0, 0, 1, 1);
        RenderNodeCache.PublishAtomically([
            RenderCacheTestSupport.CreatePublication(first.Cache, remaining, bounds),
            RenderCacheTestSupport.CreatePublication(second.Cache, faulting, bounds),
        ]);

        IReadOnlyList<Exception> failures = RenderNodeCache.PublishAtomically([
            RenderCacheTestSupport.CreatePublication(first.Cache, firstReplacement, bounds),
            RenderCacheTestSupport.CreatePublication(second.Cache, secondReplacement, bounds),
        ]);

        Assert.That(failures, Has.Exactly(1).SameAs(failure));
        Assert.That(faulting.IsDisposed, Is.True);
        Assert.That(remaining.IsDisposed, Is.False);
        Assert.That(firstReplacement.IsDisposed, Is.False);
        Assert.That(secondReplacement.IsDisposed, Is.False);
        first.Cache.TryGetCachedOutput(first.Cache.CurrentCacheIdentity(), out RenderNodeCachedOutput? firstOutput);
        second.Cache.TryGetCachedOutput(second.Cache.CurrentCacheIdentity(), out RenderNodeCachedOutput? secondOutput);
        Assert.That(firstOutput?.Values.Single().Target, Is.SameAs(firstReplacement));
        Assert.That(secondOutput?.Values.Single().Target, Is.SameAs(secondReplacement));
    }

    [Test]
    public void StableRequests_ReachingThreshold_AdmitsCacheCapture()
    {
        using var node = new ContainerRenderNode();

        node.Cache.RecordStableRequests();

        Assert.That(node.Cache.CanCapture, Is.True);
    }

    [Test]
    public void DirtyNode_BeginLifecycleInvalidatesCacheAndResetsWarmup()
    {
        using var node = new ContainerRenderNode();
        RenderNodeCache.PublishAtomically([
            RenderCacheTestSupport.CreatePublication(node.Cache, RenderTarget.CreateNull(1, 1), new Rect(0, 0, 1, 1)),
        ]);
        node.Cache.RecordStableRequests();
        node.MarkChanged();

        RenderNodeCacheLifecycle lifecycle = RenderNodeCacheLifecycle.Create(node);

        Assert.Multiple(() =>
        {
            Assert.That(node.Cache.IsCached, Is.False);
            Assert.That(node.Cache.CanCapture, Is.False);
            Assert.That(node.HasChanges, Is.True);
        });
        node.Cache.AssertWarmupRestarted();

        lifecycle.CompleteSuccessfully(advanceWarmup: true);

        Assert.That(node.HasChanges, Is.False);
    }

    [Test]
    public void DirtyBranch_BeginLifecycleInvalidatesItselfAndAncestorsButKeepsUnchangedDescendantsAndSiblings()
    {
        using var root = new ContainerRenderNode();
        using var dirtyBranch = new ContainerRenderNode();
        using var dirtyLeaf = new ContainerRenderNode();
        using var sibling = new ContainerRenderNode();
        root.AddChild(dirtyBranch);
        root.AddChild(sibling);
        dirtyBranch.AddChild(dirtyLeaf);

        RenderNodeCache.PublishAtomically([
            RenderCacheTestSupport.CreatePublication(root.Cache, RenderTarget.CreateNull(1, 1), new Rect(0, 0, 1, 1)),
            RenderCacheTestSupport.CreatePublication(
                dirtyBranch.Cache,
                RenderTarget.CreateNull(1, 1),
                new Rect(0, 0, 1, 1)
            ),
            RenderCacheTestSupport.CreatePublication(
                dirtyLeaf.Cache,
                RenderTarget.CreateNull(1, 1),
                new Rect(0, 0, 1, 1)
            ),
            RenderCacheTestSupport.CreatePublication(
                sibling.Cache,
                RenderTarget.CreateNull(1, 1),
                new Rect(0, 0, 1, 1)
            ),
        ]);
        root.Cache.RecordStableRequests();
        dirtyBranch.Cache.RecordStableRequests();
        dirtyLeaf.Cache.RecordStableRequests();
        sibling.Cache.RecordStableRequests();
        dirtyBranch.MarkChanged();

        RenderNodeCacheLifecycle lifecycle = RenderNodeCacheLifecycle.Create(root);

        Assert.Multiple(() =>
        {
            Assert.That(root.Cache.IsCached, Is.False, "a dirty descendant must invalidate its ancestor");
            Assert.That(dirtyBranch.Cache.IsCached, Is.False);
            Assert.That(root.Cache.CanCapture, Is.False);
            Assert.That(dirtyBranch.Cache.CanCapture, Is.False);
            Assert.That(dirtyLeaf.Cache.IsCached, Is.True, "an unchanged descendant remains reusable");
            Assert.That(dirtyLeaf.Cache.CanCapture, Is.True, "an unchanged descendant retains its warm-up");
            Assert.That(sibling.Cache.IsCached, Is.True, "an unrelated sibling remains reusable");
            Assert.That(sibling.Cache.CanCapture, Is.True, "an unrelated sibling retains its warm-up");
        });
        root.Cache.AssertWarmupRestarted();
        dirtyBranch.Cache.AssertWarmupRestarted();

        lifecycle.CompleteSuccessfully(advanceWarmup: true);

        Assert.That(dirtyBranch.HasChanges, Is.False);
    }

    [Test]
    public void AReusedLifecycle_AllocatesNothingOnceItHasTakenTheGraph()
    {
        using var root = new ContainerRenderNode();
        using var branch = new ContainerRenderNode();
        using var leaf = new ContainerRenderNode();
        using var sibling = new ContainerRenderNode();
        root.AddChild(branch);
        root.AddChild(sibling);
        branch.AddChild(leaf);
        var lifecycle = new RenderNodeCacheLifecycle();
        for (int i = 0; i < 3; i++)
        {
            leaf.MarkChanged();
            lifecycle.Begin(root);
            lifecycle.CompleteSuccessfully(advanceWarmup: true);
        }

        leaf.MarkChanged();
        long before = GC.GetAllocatedBytesForCurrentThread();
        lifecycle.Begin(root);
        lifecycle.CompleteSuccessfully(advanceWarmup: true);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(allocated, Is.Zero);
        Assert.That(leaf.HasChanges, Is.False);
    }

    [Test]
    public void AReusedLifecycle_ForgetsTheGraphOfThePreviousRequest()
    {
        using var first = new ContainerRenderNode();
        using var firstChild = new ContainerRenderNode();
        using var second = new ContainerRenderNode();
        first.AddChild(firstChild);
        var lifecycle = new RenderNodeCacheLifecycle();
        lifecycle.Begin(first);
        lifecycle.CompleteSuccessfully(advanceWarmup: false);
        RenderNodeCache.PublishAtomically([
            RenderCacheTestSupport.CreatePublication(first.Cache, RenderTarget.CreateNull(1, 1), new Rect(0, 0, 1, 1)),
            RenderCacheTestSupport.CreatePublication(
                firstChild.Cache,
                RenderTarget.CreateNull(1, 1),
                new Rect(0, 0, 1, 1)
            ),
        ]);
        firstChild.MarkChanged();

        lifecycle.Begin(second);
        lifecycle.CompleteSuccessfully(advanceWarmup: true);

        Assert.Multiple(() =>
        {
            Assert.That(first.Cache.IsCached, Is.True, "a request on another graph must not reset this one");
            Assert.That(firstChild.Cache.IsCached, Is.True, "a request on another graph must not reset this one");
            Assert.That(firstChild.HasChanges, Is.True, "a request on another graph must not consume its change");
            Assert.That(lifecycle.IsActive, Is.False);
        });
    }

    [Test]
    public void ACycle_LeavesTheLifecycleFreeForTheNextRequest()
    {
        // Disposing a container disposes its children, so the cycle is broken before either is disposed.
        var first = new ContainerRenderNode();
        var second = new ContainerRenderNode();
        first.AddChild(second);
        second.AddChild(first);
        using var root = new ContainerRenderNode();
        root.MarkChanged();
        var lifecycle = new RenderNodeCacheLifecycle();
        try
        {
            Assert.Throws<InvalidOperationException>(() => lifecycle.Begin(first));
            Assert.That(lifecycle.IsActive, Is.False);

            lifecycle.Begin(root);
            lifecycle.CompleteSuccessfully(advanceWarmup: true);
            Assert.That(root.HasChanges, Is.False);
        }
        finally
        {
            second.RemoveChild(first);
            first.Dispose();
        }
    }

    [Test]
    public void ACacheThatFailsToReset_LeavesTheLifecycleFreeForTheNextRequest()
    {
        using var node = new ContainerRenderNode();
        var failure = new IOException("cache cleanup failed");
        using var faulting = new FailureTestRenderTarget(new PixelSize(1, 1), failure);
        RenderNodeCache.PublishAtomically([
            RenderCacheTestSupport.CreatePublication(node.Cache, faulting, new Rect(0, 0, 1, 1)),
        ]);
        node.MarkChanged();
        var lifecycle = new RenderNodeCacheLifecycle();

        Assert.That(Assert.Throws<IOException>(() => lifecycle.Begin(node)), Is.SameAs(failure));
        Assert.That(lifecycle.IsActive, Is.False);
    }

    [Test]
    public void AChangeDuringTheRequest_ResetsEveryParentOfTheChangedNode()
    {
        using var root = new ContainerRenderNode();
        using var left = new ContainerRenderNode();
        using var right = new ContainerRenderNode();
        using var shared = new ContainerRenderNode();
        using var unrelated = new ContainerRenderNode();
        root.AddChild(left);
        root.AddChild(unrelated);
        root.AddChild(right);
        left.AddChild(shared);
        right.AddChild(shared);
        RenderNodeCacheLifecycle.Create(root).CompleteSuccessfully(advanceWarmup: false);
        RenderNode[] nodes = [root, left, right, shared, unrelated];
        RenderNodeCache.PublishAtomically([
            .. nodes.Select(node =>
                RenderCacheTestSupport.CreatePublication(
                    node.Cache,
                    RenderTarget.CreateNull(1, 1),
                    new Rect(0, 0, 1, 1)
                )
            ),
        ]);
        foreach (RenderNode node in nodes)
            node.Cache.RecordStableRequests();

        RenderNodeCacheLifecycle lifecycle = RenderNodeCacheLifecycle.Create(root);
        shared.MarkChanged();
        lifecycle.CompleteSuccessfully(advanceWarmup: true);

        Assert.Multiple(() =>
        {
            foreach (RenderNode node in new[] { shared, left, right, root })
                Assert.That(node.Cache.IsCached, Is.False, "what was captured above the change is reset");
            Assert.That(unrelated.Cache.IsCached, Is.True);
            Assert.That(unrelated.Cache.CanCapture, Is.True);
            Assert.That(shared.HasChanges, Is.True, "a change the request did not record stays reported");
        });
        right.Cache.AssertWarmupRestarted();
        root.Cache.AssertWarmupRestarted();
    }

    [Test]
    public void ASharedDirtyChild_InvalidatesEveryParentItIsReachedFrom()
    {
        using var root = new ContainerRenderNode();
        using var left = new ContainerRenderNode();
        using var right = new ContainerRenderNode();
        using var shared = new ContainerRenderNode();
        using var unrelated = new ContainerRenderNode();
        root.AddChild(left);
        root.AddChild(unrelated);
        root.AddChild(right);
        left.AddChild(shared);
        right.AddChild(shared);
        RenderNodeCacheLifecycle.Create(root).CompleteSuccessfully(advanceWarmup: false);
        RenderNode[] nodes = [root, left, right, shared, unrelated];
        RenderNodeCache.PublishAtomically([
            .. nodes.Select(node =>
                RenderCacheTestSupport.CreatePublication(
                    node.Cache,
                    RenderTarget.CreateNull(1, 1),
                    new Rect(0, 0, 1, 1)
                )
            ),
        ]);
        shared.MarkChanged();

        RenderNodeCacheLifecycle.Create(root);

        Assert.Multiple(() =>
        {
            Assert.That(shared.Cache.IsCached, Is.False);
            Assert.That(left.Cache.IsCached, Is.False);
            Assert.That(right.Cache.IsCached, Is.False, "the parent that reaches the shared child second");
            Assert.That(root.Cache.IsCached, Is.False);
            Assert.That(unrelated.Cache.IsCached, Is.True);
        });
    }
}
