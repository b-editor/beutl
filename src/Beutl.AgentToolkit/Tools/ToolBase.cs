using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.ProjectSystem;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tools;

public abstract class ToolBase
{
    protected static ToolResult<T> Execute<T>(Func<T> action)
    {
        try
        {
            return ToolResult<T>.Success(action());
        }
        catch (Exception ex)
        {
            return new ToolResult<T>(default, ToolErrorMapper.Map(ex));
        }
    }

    protected static async ValueTask<ToolResult<T>> ExecuteAsync<T>(Func<ValueTask<T>> action)
    {
        try
        {
            return ToolResult<T>.Success(await action().ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            return new ToolResult<T>(default, ToolErrorMapper.Map(ex));
        }
    }

    // For a tool whose result carries an image next to its values.
    protected static async ValueTask<CallToolResult> ExecuteMcpAsync<T>(
        Func<ValueTask<(T Value, ImageContentBlock? Image)>> action)
    {
        try
        {
            (T value, ImageContentBlock? image) = await action().ConfigureAwait(false);
            return ToolResult<T>.Success(value).ToCallToolResult(image is null ? null : [image]);
        }
        catch (Exception ex)
        {
            return new ToolResult<T>(default, ToolErrorMapper.Map(ex)).ToCallToolResult();
        }
    }

    protected static Scene RequireSceneRoot(IEditingSession session)
    {
        if (session.Root is not Scene scene)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"Current root '{session.Root.GetType().FullName}' is not a Scene.",
                session.Root.Id.Value.ToString()));
        }

        return scene;
    }

    protected static Action? CaptureLockedTransitionValidation(Scene scene)
    {
        Func<Scene, ToolError?>? check = Reconciler.CaptureLockedTransitionCheck(
            scene, [.. scene.Children.Where(scene.IsElementLockedByUser)]);
        if (check is null) return null;

        return () =>
        {
            if (check(scene) is { } error)
                throw new ReconcileException(error);
        };
    }

    protected static Element RequireElement(IEnumerable<Element> matches, Guid id)
    {
        using IEnumerator<Element> candidates = matches.GetEnumerator();
        if (!candidates.MoveNext())
            throw new ReconcileException(new ToolError(ErrorCode.StaleHandle,
                $"Element '{id}' was not found in the target scene.", id.ToString()));

        Element element = candidates.Current;
        if (candidates.MoveNext())
            throw ReconcileException.Rejected($"More than one element has ID '{id}' in the target scene.", id.ToString());

        return element;
    }

    protected static string[] ElementIds(IEnumerable<Element> elements)
        => elements.Select(element => element.Id.Value.ToString()).ToArray();
}
