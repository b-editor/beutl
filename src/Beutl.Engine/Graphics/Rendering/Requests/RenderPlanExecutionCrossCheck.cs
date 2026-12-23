namespace Beutl.Graphics.Rendering.Requests;

// Off in the app. The test assemblies turn it on, so that a value made at another density than the plan's fails the
// test that rendered it, not only a request that uses the node cache.
internal static class RenderPlanExecutionCrossCheck
{
    public static bool IsEnabled { get; set; }
}
