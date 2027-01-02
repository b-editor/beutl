using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.Components.AgentTab;

// editor is null for a message sent where no editor of the project is open, such as from a phone to a project loaded in
// the background; its turn then sees no scene.
internal sealed class AgentQueuedMessage(
    IEditorContext? editor, AgentProviderDescriptor provider, string text, bool includeSceneContext,
    IReadOnlyList<AgentUserAttachment> attachments, string[] providerSkills, IReadOnlyList<AgentContextMention>? mentions,
    IReadOnlyList<AgentReviewNote>? notes = null)
    : AgentBindable
{
    // The project's thread sessions move it to an open tab's editor when its own tab closes.
    public IEditorContext? Editor { get; set; } = editor;
    public object? Scene { get; private set; } = editor is null ? null : SceneOf(editor);
    // A rename has closed the editor of its scene. It is sent in an editor of that scene only, for as long as the scene is there.
    public bool KeepsScene { get; private set; }
    private string[] _providerSkills = providerSkills;
    public AgentProviderDescriptor Provider { get; private set; } = provider;
    public string Text { get; } = text;
    public string Preview { get; } = text.Split(['\r', '\n'], 2)[0];
    public bool IncludeSceneContext { get; } = includeSceneContext;
    private IReadOnlyList<AgentUserAttachment> _attachments = attachments;
    public IReadOnlyList<AgentAttachedFile> Attachments { get; private set; } =
        attachments.Select(attachment => attachment.ToFile()).ToArray();
    public IReadOnlyList<AgentContextMention>? Mentions { get; private set; } = mentions;
    public IReadOnlyList<AgentReviewNote>? Notes { get; private set; } = notes;
    // When the message is sent by itself: once a usage limit has reset. Until then the queue passes it over.
    public DateTimeOffset? SendAt
    {
        get;
        set
        {
            if (Set(ref field, value))
                Notify(nameof(SendAtLabel));
        }
    }
    // A little longer than that, as the provider's clock and this one differ.
    public bool IsKeptForLater => SendAt is { } time && DateTimeOffset.UtcNow < time.AddSeconds(30);
    // The user has stopped the turn before it, or that has failed. The queue passes it over until the user sends something, and not when
    // the agent goes on by itself.
    public bool IsHeld { get; set; }
    public string? SendAtLabel => SendAt is { } time
        ? string.Format(CultureInfo.CurrentCulture, AgentStrings.QueuedMessageSendAt, AgentUsageFormat.Time(time)) : null;
    // Stands for what the agent does by itself (AgentTurnRequest.IsContinuation), and is no message to show or to queue.
    public bool IsContinuation { get; private init; }

    // The ID that its turn has, when somebody else has chosen it: another computer that sends it, or the one that has started the turn
    // (IAgentRuntime.TurnStartedElsewhere).
    public Guid? TurnId { get; init; }

    // The turn that it was sent for when nothing came back. Another computer can have got it all the same.
    public Guid? SentAs { get; set; }

    public static AgentQueuedMessage Continuation(IEditorContext? editor, AgentProviderDescriptor provider, Guid? turnId = null)
        => new(editor, provider, "", includeSceneContext: false, [], [], null) { IsContinuation = true, TurnId = turnId };

    // One that goes on in scene, whose editor a rename has closed.
    public static AgentQueuedMessage ContinuationIn(object scene, AgentProviderDescriptor provider)
    {
        AgentQueuedMessage continuation = Continuation(null, provider);
        continuation.Scene = scene;
        continuation.KeepScene();
        return continuation;
    }

    public AgentTurnRequest CreateRequest(Guid threadId, Guid turnId) => new(threadId, turnId, Text)
    {
        ProviderSkills = _providerSkills.Length > 0 ? _providerSkills : null,
        Attachments = _attachments.Count > 0 ? _attachments : null,
        IncludeSceneContext = IncludeSceneContext,
        Mentions = Mentions,
        Notes = Notes,
        IsContinuation = IsContinuation
    };

    // What the user has written and not sent: the messages of a queue, and then what is in the composer.
    public static AgentDraft Join(IReadOnlyList<AgentQueuedMessage> messages, AgentDraft? draft)
    {
        AgentReviewNote[] notes = [.. messages.SelectMany(message => message.Notes ?? []).Concat(draft?.Notes ?? []).Distinct()];
        return new AgentDraft(
            string.Join("\n\n", messages.Select(message => message.Text).Append(draft?.Prompt).Where(text => !string.IsNullOrWhiteSpace(text))),
            [.. messages.SelectMany(message => message.Attachments).Concat(draft?.Attachments ?? []).DistinctBy(file => file.Path, AgentThreadSessionHub.PathComparer)],
            messages.Any(message => message.IncludeSceneContext) || draft?.IncludeSceneContext == true,
            [.. messages.SelectMany(message => message.Mentions ?? []).Concat(draft?.Mentions ?? []).Distinct()],
            notes.Length > 0 ? notes : null);
    }

    public void SetProvider(AgentProviderDescriptor descriptor)
    {
        if (Provider.Id != descriptor.Id)
            _providerSkills = [];
        Provider = descriptor;
    }

    // A reload creates a new Scene, so the scene is known by its file while it has one.
    internal static object? SceneOf(IEditorContext editor) => editor.Object is Scene scene ? scene.Uri ?? (object)scene : null;

    // The same scene once its file has moved. map gives the new path of a moved file, or null.
    internal static object? MovedScene(object? scene, Func<string, string?> map)
        => scene is Uri { IsAbsoluteUri: true, IsFile: true } file && map(file.LocalPath) is { } moved ? UriHelper.CreateFromPath(moved) : scene;

    // Follows its scene and the files that it names.
    internal void MoveScene(Func<string, string?> map)
    {
        Scene = MovedScene(Scene, map);
        var moved = new AgentMovedFiles();
        moved.Add(map);
        _attachments = moved.Move(_attachments)!;
        Attachments = [.. _attachments.Select(attachment => attachment.ToFile())];
        Mentions = moved.Move(Mentions);
        Notes = moved.Move(Notes);
    }

    // Its editor has closed with the project, which opens again.
    internal void KeepScene()
    {
        if (Scene is null)
            return;
        KeepsScene = true;
        Editor = null;
    }

    // The scene is gone, so the message goes where any other one would.
    internal void ReleaseScene() => KeepsScene = false;
}
