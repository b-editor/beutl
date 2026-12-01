using Beutl.Editor.Components.AiWorkspaceTab.Services;
using Beutl.Editor.Components.Helpers;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AiWorkspaceTab.ViewModels;

internal sealed partial class AiImageGenerationDialogViewModel
{
    private void OnIdentityChanged()
        => _recovery.SwitchIdentity(_identityOperations, ClearIdentityState);

    private void ClearIdentityState()
    {
        _runningRequest = null;
        IsGenerating.Value = false;
        _chosenAspectRatio = null;
        _chosenBackground = null;
        _chosenSeed = null;
        ClearReferenceImagesCore();
        Prompt.Value = string.Empty;
        Style.Value = string.Empty;
        Composition.Value = string.Empty;
        Exclusions.Value = string.Empty;
        ResultImage.Value?.Dispose();
        ResultImage.Value = null;
        PreviewImage.Value?.Dispose();
        PreviewImage.Value = null;
        Error.Value = null;
        ModelPicker.ReconcileRecoveryModels();
        ApplyModelCapabilities(ModelPicker.Selected.Value?.Model);
        _recovery.Revision.Value++;
    }

    // Looks a pending request's job up by its key and shows the picture it made.
    internal async Task CollectAsync(AiPendingAttempt attempt)
    {
        using IdentityOperationLifetime.Operation? operation = TryEnterIdentityOperation();
        if (operation is null
            || IsGenerating.Value
            || !operation.TryPublish(() =>
            {
                Error.Value = null;
                IsGenerating.Value = true;
            }))
        {
            return;
        }

        _runningRequest = operation;
        try
        {
            await AiImageResults.CollectAsync(attempt, operation, _requestRecoveryContext, _jobs, _jobKinds, _content, _recovery,
                Error, image =>
                {
                    ResultImage.Value?.Dispose();
                    ResultImage.Value = image;
                },
                ex => _logger.LogError(ex, "Failed to recover an AI image."));
        }
        finally
        {
            if (ReferenceEquals(_runningRequest, operation))
                _runningRequest = null;
            operation.TryPublish(() => IsGenerating.Value = false);
        }
    }

    internal void AbandonPendingAttempt(AiPendingAttempt attempt) => _recovery.Abandon(attempt);

    // Only this one request is settled. Retiring the whole run instead would
    // throw away the name of anything else still waiting to be collected.
    private void RetireRequestName(AiRequestName name)
    {
        if (!_requestKey.Retire(name))
            return;
        _recovery.Revision.Value++;
        // Reloads were held back while that name was outstanding, so this is
        // where an operator's change to the model list finally lands.
        _ = RefreshModelsAsync();
    }

    // A name the server never made a job under. Withdrawing it lets the picker
    // move again and puts the balance check back in front of the next attempt.
    private void WithdrawRequestName(AiRequestName name)
    {
        if (_requestKey.WithdrawAfterNoReservation(name))
            _recovery.Revision.Value++;
    }
}
