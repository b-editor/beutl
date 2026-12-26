using System.Text.Json;
using Beutl.Agents;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Services;
using Beutl.RemoteControl;
using SkiaSharp;

namespace Beutl.Services;

// The desktop's Agent tab hosts as the thread write methods reach them.
internal interface IRemoteAgentHosts
{
    // Runs action on the UI thread with the Agent tab host of the window that has the project loaded, and an open editor of
    // the project if it has one. Without a project, or with one no window has loaded while requireLoaded is false, it runs
    // with the current window's host and no editor. Throws ProjectNotOpen when requireLoaded and no window has the project.
    Task<T> RunWithAgentHostAsync<T>(
        string? projectFile,
        bool requireLoaded,
        Func<IAgentWorkspaceHost, IEditorContext?, Task<T>> action,
        CancellationToken cancellationToken
    );
}

// The thread write methods (#5540): providers, new threads, messages, answers to an agent's permission requests and
// questions, and stopping turns. A turn a phone starts goes through the project's Agent tab sessions, so it runs as one sent
// from a tab; an answer goes to the runtime, where the first answer wins, whether a phone or the desktop gives it.
internal sealed class RemoteThreadActions(IRemoteAgentHosts hosts, RemoteProjectCatalog catalog)
{
    public Task<RemoteAgentProviders> ProvidersAsync(CancellationToken cancellationToken) =>
        hosts.RunWithAgentHostAsync(
            null,
            false,
            async (host, _) =>
            {
                var providers = await Task.WhenAll(
                    host.GetProviders()
                        .Select(async provider =>
                        {
                            var probe = await host.Runtime.ProbeProviderAsync(provider, cancellationToken);
                            var models = await host.Runtime.GetKnownModelsAsync(provider, cancellationToken);
                            return new RemoteAgentProvider(
                                provider.Id,
                                provider.DisplayName,
                                probe.ExecutablePath is not null,
                                [
                                    .. models.Select(model => new RemoteAgentModel(
                                        model.Id,
                                        model.DisplayName,
                                        model.ReasoningEfforts,
                                        model.DefaultReasoningEffort,
                                        model.IsProviderDefault
                                    )),
                                ]
                            );
                        })
                );
                return new RemoteAgentProviders(
                    providers,
                    string.IsNullOrEmpty(host.DefaultProviderId) ? null : host.DefaultProviderId,
                    ToRemote(host.DefaultPermissionMode)
                );
            },
            cancellationToken
        );

    public async Task<RemoteThreadCreated> CreateAsync(
        RemoteThreadCreateParams parameters,
        CancellationToken cancellationToken
    )
    {
        string file = await catalog.GetFileAsync(parameters.ProjectId, cancellationToken).ConfigureAwait(false);
        var thread = await hosts
            .RunWithAgentHostAsync(
                file,
                false,
                (host, _) =>
                    AgentThreadRemoteControl.CreateThreadAsync(
                        host,
                        file,
                        FindProvider(host, parameters.ProviderId),
                        parameters.Model,
                        parameters.ReasoningEffort,
                        parameters.PermissionMode is { } mode ? ToAgent(mode) : null,
                        cancellationToken
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);
        return new RemoteThreadCreated(thread.Id.ToString("D"));
    }

    public async Task<RemoteThreadSent> SendAsync(
        RemoteSession session,
        RemoteThreadSendParams parameters,
        CancellationToken cancellationToken
    )
    {
        if (parameters.Frame is not null && !session.Supports(RemoteThreadWriteMethods.FrameCapability))
            throw new RemoteRpcException(
                RemoteErrorCodes.CapabilityNotNegotiated,
                "threads/send needs the \"threads.frame\" capability for a frame attachment."
            );
        if (parameters.Files is { Count: > 0 } && !session.Supports(RemoteThreadWriteMethods.FilesCapability))
            throw new RemoteRpcException(
                RemoteErrorCodes.CapabilityNotNegotiated,
                "threads/send needs the \"threads.files\" capability for file attachments."
            );
        if (parameters.Files is { Count: > 4 })
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "At most four files can be attached.");
        if (string.IsNullOrWhiteSpace(parameters.Text))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "text is empty.");
        byte[]? frameImage = null;
        if (parameters.Frame is { } frame)
        {
            if (!double.IsFinite(frame.Time) || frame.Time < 0)
                throw new RemoteRpcException(
                    RemoteErrorCodes.InvalidParams,
                    "frame.time must be a non-negative number."
                );
            if (string.IsNullOrWhiteSpace(frame.Jpeg))
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "frame.jpeg is empty.");
            if (frame.Jpeg.Length > ((RemoteThreadWriteMethods.MaxFrameJpegBytes + 2) / 3) * 4)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "frame.jpeg has an unsupported size.");
            try
            {
                frameImage = Convert.FromBase64String(frame.Jpeg);
            }
            catch (FormatException)
            {
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "frame.jpeg is not base64.");
            }
            if (frameImage.Length is 0 or > RemoteThreadWriteMethods.MaxFrameJpegBytes)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "frame.jpeg has an unsupported size.");
            if (!IsReadableJpeg(frameImage))
                throw new RemoteRpcException(
                    RemoteErrorCodes.InvalidParams,
                    "frame.jpeg is not a readable JPEG image."
                );
            if (
                frame.Rectangle is { } rectangle
                && (
                    !double.IsFinite(rectangle.X)
                    || !double.IsFinite(rectangle.Y)
                    || !double.IsFinite(rectangle.Width)
                    || !double.IsFinite(rectangle.Height)
                    || rectangle.X < 0
                    || rectangle.Y < 0
                    || rectangle.Width <= 0
                    || rectangle.Height <= 0
                )
            )
                throw new RemoteRpcException(
                    RemoteErrorCodes.InvalidParams,
                    "frame.rectangle must be a positive rectangle in scene coordinates."
                );
        }
        var (file, thread) = await catalog
            .FindThreadAsync(parameters.ProjectId, parameters.ThreadId, cancellationToken)
            .ConfigureAwait(false);
        string projectRoot = Path.GetDirectoryName(Path.GetFullPath(file))
            ?? throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The project file has no directory.");
        List<AgentUserAttachment> materialAttachments = [];
        if (parameters.Files is { Count: > 0 } files)
        {
            foreach (RemoteThreadFileAttachment attachment in files)
            {
                if (
                    attachment is null
                    || string.IsNullOrWhiteSpace(attachment.Path)
                    || string.IsNullOrWhiteSpace(attachment.Name)
                    || string.IsNullOrWhiteSpace(attachment.MediaType)
                )
                    throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "A file attachment is not valid.");
                string path = Path.GetFullPath(attachment.Path);
                if (!IsProjectMaterialPath(projectRoot, path))
                    throw new RemoteRpcException(
                        RemoteErrorCodes.InvalidParams,
                        "A file attachment must be an imported project material."
                    );
                if (!File.Exists(path))
                    throw new RemoteRpcException(
                        RemoteErrorCodes.InvalidParams,
                        "An attached file is missing from the project."
                    );
                materialAttachments.Add(
                    new AgentUserAttachment(
                        path,
                        attachment.Name,
                        attachment.MediaType,
                        "Project material",
                        MediaFileMatcher.IsImage(path)
                    )
                );
            }
        }
        Guid? turnId = await hosts
            .RunWithAgentHostAsync(
                file,
                true,
                async (host, editor) =>
                {
                    AgentAttachedFile? saved = null;
                    bool submitted = false;
                    try
                    {
                        AgentUserAttachment[] attachments = [];
                        if (parameters.Frame is { } frame)
                        {
                            saved = await host.SaveFrameImageAsync(frameImage!, cancellationToken);
                            string label = FormattableString.Invariant($"Frame {frame.Time:0.##} s");
                            string detail = frame.Rectangle is { } rectangle
                                ? FormattableString.Invariant(
                                    $"Rectangle x={rectangle.X:0.#}, y={rectangle.Y:0.#}, width={rectangle.Width:0.#}, height={rectangle.Height:0.#} (scene px)"
                                )
                                : "Full frame";
                            attachments =
                            [
                                new AgentUserAttachment(saved.Path, label, saved.MediaType, detail, IsImage: true),
                            ];
                        }
                        if (materialAttachments.Count > 0)
                            attachments = [.. attachments, .. materialAttachments];
                        Guid? result = await AgentThreadRemoteControl.SendAsync(
                            host,
                            file,
                            thread,
                            FindProvider(host, thread.ProviderId),
                            parameters.Text,
                            editor,
                            cancellationToken,
                            attachments
                        );
                        submitted = true;
                        return result;
                    }
                    catch (InvalidOperationException ex)
                    {
                        throw new RemoteRpcException(RemoteErrorCodes.ThreadBusy, ex.Message);
                    }
                    finally
                    {
                        if (!submitted && saved is not null)
                            host.DeleteUnsentAttachment(saved.Path);
                    }
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        return new RemoteThreadSent(turnId?.ToString("D"), IsQueued: turnId is null);
    }

    private static bool IsReadableJpeg(byte[] bytes)
    {
        try
        {
            using var header = new MemoryStream(bytes, writable: false);
            using var codec = SKCodec.Create(header);
            if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Jpeg)
                return false;
            ImageDecodeValidator.Validate(codec.Info);
            using var imageStream = new MemoryStream(bytes, writable: false);
            using var bitmap = SKBitmap.Decode(imageStream);
            return bitmap is { Width: > 0, Height: > 0 };
        }
        catch (Exception ex)
            when (ex is InvalidDataException or ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    private static bool IsProjectMaterialPath(string projectRoot, string path)
    {
        string materials = Path.Combine(projectRoot, "resources", "materials");
        string relative = Path.GetRelativePath(materials, path);
        if (
            Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
        )
            return false;
        string current = projectRoot;
        foreach (
            string component in Path.GetRelativePath(projectRoot, path)
                .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
        )
        {
            current = Path.Combine(current, component);
            if (
                ProjectAssetPaths.GetAttributes(current) is { } attributes
                && attributes.HasFlag(FileAttributes.ReparsePoint)
            )
                return false;
        }
        return true;
    }

    public async Task<object?> RespondPermissionAsync(
        RemotePermissionResponseParams parameters,
        CancellationToken cancellationToken
    )
    {
        var (file, thread) = await catalog
            .FindThreadAsync(parameters.ProjectId, parameters.ThreadId, cancellationToken)
            .ConfigureAwait(false);
        AgentAnswerResult result = await hosts
            .RunWithAgentHostAsync(
                file,
                false,
                (host, _) =>
                    Task.FromResult(
                        host.Runtime.RespondToPermission(thread.Id, parameters.RequestId, ToAgent(parameters.Decision))
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);
        Check(result);
        return null;
    }

    public async Task<object?> AnswerQuestionAsync(
        RemoteQuestionAnswerParams parameters,
        CancellationToken cancellationToken
    )
    {
        // The protocol's options do not check the nullability of collection elements.
        if (
            parameters.Answers is null
            || parameters.Answers.Values.Any(answer => answer is null || answer.Any(value => value is null))
        )
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "Each answer must be an array of strings.");
        var (file, thread) = await catalog
            .FindThreadAsync(parameters.ProjectId, parameters.ThreadId, cancellationToken)
            .ConfigureAwait(false);
        AgentAnswerResult result = await hosts
            .RunWithAgentHostAsync(
                file,
                false,
                (host, _) =>
                    Task.FromResult(host.Runtime.AnswerQuestion(thread.Id, parameters.RequestId, parameters.Answers)),
                cancellationToken
            )
            .ConfigureAwait(false);
        Check(result);
        return null;
    }

    public async Task<object?> CancelTurnAsync(RemoteThreadParams parameters, CancellationToken cancellationToken)
    {
        var (file, thread) = await catalog
            .FindThreadAsync(parameters.ProjectId, parameters.ThreadId, cancellationToken)
            .ConfigureAwait(false);
        await hosts
            .RunWithAgentHostAsync<object?>(
                file,
                false,
                async (host, _) =>
                {
                    await AgentThreadRemoteControl.CancelTurnAsync(host, file, thread.Id, cancellationToken);
                    return null;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        return null;
    }

    public async Task<object?> RespondSurfaceAsync(
        RemoteSurfaceResponseParams parameters,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(parameters.ToolCallId) || string.IsNullOrWhiteSpace(parameters.SurfaceId))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "toolCallId and surfaceId are required.");
        bool hasOption = !string.IsNullOrWhiteSpace(parameters.OptionId);
        bool hasFormValues =
            parameters.FormValues is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined };
        if (hasFormValues && parameters.FormValues!.Value.ValueKind != JsonValueKind.Object)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "formValues is an object keyed by field ID.");
        bool hasForm = hasFormValues || parameters.FormSkipped;
        bool hasState = hasOption || hasForm;
        if (hasOption && hasForm)
            throw new RemoteRpcException(
                RemoteErrorCodes.InvalidParams,
                "An answer is an option choice or a form result, not both."
            );
        if (parameters.FormSkipped && hasFormValues)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "A skipped form has no answers.");
        Guid? surfaceTurnId = null;
        if (!string.IsNullOrWhiteSpace(parameters.SurfaceTurnId))
        {
            if (!Guid.TryParse(parameters.SurfaceTurnId, out Guid parsed))
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "surfaceTurnId is not a UUID.");
            surfaceTurnId = parsed;
        }
        bool hasPrompt = !string.IsNullOrWhiteSpace(parameters.Prompt);
        bool hasNavigate = !string.IsNullOrWhiteSpace(parameters.NavigateUri);
        if (hasPrompt && hasNavigate)
            throw new RemoteRpcException(
                RemoteErrorCodes.InvalidParams,
                "A surface response runs a prompt or opens a link, not both."
            );
        if (!hasState && !hasPrompt && !hasNavigate)
            throw new RemoteRpcException(
                RemoteErrorCodes.InvalidParams,
                "Send an option choice, form result, prompt or navigateUri."
            );

        var (file, thread) = await catalog
            .FindThreadAsync(parameters.ProjectId, parameters.ThreadId, cancellationToken)
            .ConfigureAwait(false);
        await hosts
            .RunWithAgentHostAsync<object?>(
                file,
                true,
                async (host, editor) =>
                {
                    if (hasNavigate)
                    {
                        if (
                            !AgentUiSurfaceValidator.IsSafeNavigationUri(parameters.NavigateUri)
                            || !Uri.TryCreate(parameters.NavigateUri, UriKind.Absolute, out Uri? uri)
                            || AgentMarkdownLink.Parse(uri) is not { } link
                        )
                            throw new RemoteRpcException(
                                RemoteErrorCodes.InvalidParams,
                                "The surface action's link is not a beutl:// link."
                            );
                        if (editor is null)
                            throw new RemoteRpcException(
                                RemoteErrorCodes.ProjectNotOpen,
                                "The project has no open editor on the desktop to show the link in."
                            );
                        if (!await host.TryOpenMarkdownLinkAsync(editor, file, link, cancellationToken))
                            throw new RemoteRpcException(
                                RemoteErrorCodes.InvalidParams,
                                "The link could not be opened on the desktop."
                            );
                    }
                    if (hasPrompt)
                    {
                        try
                        {
                            await AgentThreadRemoteControl.SendAsync(
                                host,
                                file,
                                thread,
                                FindProvider(host, thread.ProviderId),
                                parameters.Prompt!,
                                editor,
                                cancellationToken
                            );
                        }
                        catch (InvalidOperationException ex)
                        {
                            throw new RemoteRpcException(RemoteErrorCodes.ThreadBusy, ex.Message);
                        }
                    }
                    if (hasState)
                    {
                        await AgentThreadRemoteControl.RespondSurfaceAsync(
                            host,
                            file,
                            thread.Id,
                            surfaceTurnId,
                            parameters.ToolCallId,
                            parameters.SurfaceId,
                            hasOption ? parameters.OptionId : null,
                            hasFormValues ? parameters.FormValues : null,
                            parameters.FormSkipped,
                            cancellationToken
                        );
                    }
                    return null;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        return null;
    }

    private static void Check(AgentAnswerResult result)
    {
        switch (result)
        {
            case AgentAnswerResult.NotPending:
                throw new RemoteRpcException(
                    RemoteErrorCodes.RequestNotPending,
                    "The request waits for no answer: it was answered already, or its turn ended."
                );
            case AgentAnswerResult.NotOffered:
                throw new RemoteRpcException(
                    RemoteErrorCodes.InvalidParams,
                    "The request does not offer that decision."
                );
        }
    }

    private static AgentProviderDescriptor FindProvider(IAgentWorkspaceHost host, string providerId) =>
        host.GetProviders().FirstOrDefault(provider => provider.Id == providerId)
        ?? throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The provider is not set up on the host.");

    internal static AgentPermissionMode ToAgent(RemotePermissionMode mode) =>
        mode switch
        {
            RemotePermissionMode.Supervised => AgentPermissionMode.Supervised,
            RemotePermissionMode.AutoAcceptEdits => AgentPermissionMode.AutoAcceptEdits,
            RemotePermissionMode.FullAccess => AgentPermissionMode.FullAccess,
            RemotePermissionMode.Auto => AgentPermissionMode.Auto,
            // A number the enum does not name, which the string enum converter lets through.
            _ => throw new RemoteRpcException(
                RemoteErrorCodes.InvalidParams,
                "permissionMode is not a permission mode."
            ),
        };

    internal static RemotePermissionMode ToRemote(AgentPermissionMode mode) =>
        mode switch
        {
            AgentPermissionMode.Supervised => RemotePermissionMode.Supervised,
            AgentPermissionMode.AutoAcceptEdits => RemotePermissionMode.AutoAcceptEdits,
            AgentPermissionMode.FullAccess => RemotePermissionMode.FullAccess,
            _ => RemotePermissionMode.Auto,
        };

    internal static AgentPermissionDecision ToAgent(RemotePermissionDecision decision) =>
        decision switch
        {
            RemotePermissionDecision.AllowOnce => AgentPermissionDecision.AllowOnce,
            RemotePermissionDecision.AllowAlways => AgentPermissionDecision.AllowAlways,
            RemotePermissionDecision.RejectOnce => AgentPermissionDecision.RejectOnce,
            RemotePermissionDecision.RejectAlways => AgentPermissionDecision.RejectAlways,
            _ => throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "decision is not a permission decision."),
        };
}
