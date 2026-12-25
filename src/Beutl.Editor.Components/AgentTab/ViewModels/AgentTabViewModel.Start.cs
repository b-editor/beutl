using Beutl.Agents;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

// The composer of the start screen: a message makes a project, whose Agent tab goes on with it.
internal sealed partial class AgentTabViewModel
{
    // Makes the project and sends the message there. False when there is no project, of which the user was told.
    private readonly Func<AgentProjectStart, CancellationToken, Task<bool>>? _startProject;
    private Task _agentSearch = Task.CompletedTask;
    private Task? _signInCheck;
    private AgentDiagnostic? _signInDiagnostic;

    public bool StartsProject => _startProject is not null;

    // Until the first search on the start screen has ended. The user can write meanwhile, and even send.
    public bool IsLookingForAgents => StartsProject && SelectedProvider is null;

    // From when a message is sent until its project is there.
    public bool IsStarting { get; private set => Set(ref field, value); }

    // Until the user has signed in or closed the notice that says so. Closing it leaves the message to the agent, which may do
    // without, as with an API key.
    private bool NeedsSignIn => StartsProject && Diagnostic?.Issue.Kind == AgentDiagnosticKind.AuthRequired;

    // Each time the start screen comes into sight: what the shell and the CLIs answered is kept, so another search is quick.
    internal Task LookForAgentsAsync() => _agentSearch = RefreshProvidersAsync();

    private Task StartProjectAsync(string text, DateTimeOffset? sendAt) => ManageAsync(async ct =>
    {
        IsStarting = true;
        try
        {
            await _agentSearch.WaitAsync(ct);
            await CheckSignInAsync().WaitAsync(ct);
            if (SelectedProvider is not { IsAvailable: true } provider || NeedsSignIn)
                return;

            string[] files = [.. _attachments.Select(attachment => attachment.Path)];
            var start = new AgentProjectStart(provider.Descriptor, _permissionMode.Mode, EffectiveModel, text,
                [.. _attachments.Select(attachment => attachment.Snapshot())], GetInvokedProviderSkills(text), sendAt);
            // Without a project, the message stays for another try.
            if (!await _startProject!(start, ct))
                return;
            _host.MarkAttachmentsSent(files);
            Prompt = null;
            ClearAttachments();
            await SaveDraftAsync();
        }
        finally
        {
            IsStarting = false;
        }
    });

    // Asks the provider's CLI once, as the user begins to write, so that no project is made for a message the agent cannot take.
    private Task CheckSignInAsync()
        => StartsProject && SelectedProvider is { IsAvailable: true } provider
            ? _signInCheck ??= CheckSignInAsync(provider) : Task.CompletedTask;

    private async Task CheckSignInAsync(AgentProviderChoice provider)
    {
        var ct = _lifetime.Token;
        try
        {
            bool? signedIn = await Task.Run(() => _host.Runtime.CheckProviderAuthenticationAsync(provider.Descriptor, ct), ct);
            if (signedIn != false || _disposed || SelectedProvider != provider)
                return;
            _signInDiagnostic = AgentDiagnosticClassifier.FromFailure("", provider.Descriptor, AgentDiagnosticKind.AuthRequired);
            UpdateDiagnostic();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }
}
