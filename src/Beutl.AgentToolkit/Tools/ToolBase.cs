using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor;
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
        Func<ValueTask<(T Value, ImageContentBlock? Image)>> action
    )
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
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Current root '{session.Root.GetType().FullName}' is not a Scene.",
                    session.Root.Id.Value.ToString()
                )
            );
        }

        return scene;
    }

    protected static Action? CaptureLockedTransitionValidation(Scene scene)
    {
        Func<Scene, ToolError?>? check = Reconciler.CaptureLockedTransitionCheck(
            scene,
            [.. scene.Children.Where(scene.IsElementLockedByUser)]
        );
        if (check is null)
            return null;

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
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.StaleHandle,
                    $"Element '{id}' was not found in the target scene.",
                    id.ToString()
                )
            );

        Element element = candidates.Current;
        if (candidates.MoveNext())
            throw ReconcileException.Rejected(
                $"More than one element has ID '{id}' in the target scene.",
                id.ToString()
            );

        return element;
    }

    protected static Guid ReadElementId(string value) =>
        Guid.TryParse(value, out Guid id) && id != Guid.Empty
            ? id
            : throw ReconcileException.Rejected("Supply a valid element ID from read_document_summary.", value);

    // The elements the IDs name, each once.
    protected static Element[] ReadElements(Scene scene, string[]? elementIds)
    {
        if (elementIds is not { Length: > 0 })
            throw ReconcileException.Rejected(
                "Supply at least one element ID from read_document_summary.",
                nameof(elementIds)
            );

        Guid[] ids = elementIds.Select(ReadElementId).Distinct().ToArray();
        var byId = scene.Children.ToLookup(element => element.Id.Value);
        return ids.Select(id => RequireElement(byId[id], id)).ToArray();
    }

    protected static string[] ElementIds(IEnumerable<Element> elements) =>
        elements.Select(element => element.Id.Value.ToString()).ToArray();

    protected static ReconcileException LockedEdit(Scene scene, Element element) =>
        new(Reconciler.CreateLockedElementError(scene, element, element.Id.Value.ToString()));

    protected static MediaTime ReadFrameTime(Scene scene, double seconds, string target, bool signed = false)
    {
        if (!double.IsFinite(seconds) || (!signed && seconds < 0))
            throw ReconcileException.Rejected(
                signed ? "Supply a finite number of seconds." : "Supply finite, non-negative seconds.",
                target
            );

        try
        {
            return MediaTime.FromSeconds(seconds).RoundToFrame(scene.GetFrameRate(), MidpointRounding.AwayFromZero);
        }
        catch (OverflowException)
        {
            throw ReconcileException.Rejected("The time in seconds is outside the supported timeline range.", target);
        }
    }

    // Runs mutate on the session's scene through its history, and marks a file session dirty when mutate reports a change.
    protected static async ValueTask<T> MutateSceneAsync<T>(
        IEditingSession session,
        Func<Scene, HistoryManager, (bool Changed, T Response)> mutate,
        CancellationToken cancellationToken
    )
    {
        if (session is LiveEditingSession live)
        {
            return await live.ExecuteHistoryMutationAsync(
                    static _ => true,
                    history =>
                    {
                        // The user can start another gesture while playback drains.
                        if (history.IsEditing)
                            throw new UserEditingException();
                        return Run(history);
                    },
                    cancellationToken,
                    waitForEditSession: true
                )
                .ConfigureAwait(false);
        }

        return session.EditOnSession(() => Run(session.History), cancellationToken);

        T Run(HistoryManager history)
        {
            (bool changed, T response) = mutate(RequireSceneRoot(session), history);
            if (changed)
                session.MarkDirtyIfFileSession();
            return response;
        }
    }

    protected static Guid? ParseOptionalGuid(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (Guid.TryParse(value, out Guid id))
        {
            return id;
        }

        throw new ReconcileException(
            new ToolError(ErrorCode.ValidationRejected, $"{parameterName} must be a GUID.", value)
        );
    }

    protected static MediaTime ParseMeasurementTime(double? timeSeconds, MediaTime sceneStart)
    {
        if (timeSeconds is not { } seconds)
        {
            return MediaTime.Zero;
        }

        if (!double.IsFinite(seconds) || seconds < 0)
        {
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    "timeSeconds must be a finite non-negative number.",
                    seconds.ToString("R")
                )
            );
        }

        try
        {
            MediaTime relative = MediaTime.FromSeconds(seconds);
            _ = relative + sceneStart;
            return relative;
        }
        catch (OverflowException)
        {
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    "timeSeconds is outside the supported timeline range.",
                    "timeSeconds"
                )
            );
        }
    }

    // The requested time while element is active then, otherwise element's start relative to the scene, clamped at zero.
    protected static MediaTime FallBackToElementStart(Element element, MediaTime requested, MediaTime sceneStart)
    {
        if (element.Range.Contains(requested + sceneStart))
        {
            return requested;
        }

        MediaTime relativeStart = element.Start.Value - sceneStart;
        return relativeStart > MediaTime.Zero ? relativeStart : MediaTime.Zero;
    }
}
