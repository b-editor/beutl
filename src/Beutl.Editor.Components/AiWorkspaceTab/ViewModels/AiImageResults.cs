using Beutl.Api.Services;
using Beutl.Editor.Components.AiWorkspaceTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Services;
using Reactive.Bindings;

namespace Beutl.Editor.Components.AiWorkspaceTab.ViewModels;

// What the image generation and image edit dialogs do once the service has made a picture: collect one that a
// pending request left, or show one that was just paid for.
internal static class AiImageResults
{
    // Looks a pending request's job up by its key and shows the picture it made; the caller marks the dialog busy.
    public static async Task CollectAsync(AiPendingAttempt attempt, IdentityOperationLifetime.Operation operation,
        AiRequestRecoveryContext context, IAiJobClient jobs, IAiJobKindRegistry jobKinds, IAuthenticatedContentService content,
        AiRecoveryState recovery, ReactivePropertySlim<string?> error, Action<Ref<Bitmap>> show, Action<Exception> logFailure)
    {
        try
        {
            using var account = new AiAccountJobScope(context);
            using CancellationTokenSource cancellation = account.Link(operation.CancellationToken);
            CancellationToken requestToken = cancellation.Token;
            (AiPendingJobState state, AiJob? job) = await AiPendingJobLookup.FindAsync(
                jobs, jobKinds, context, attempt, account, requestToken);
            switch (state)
            {
                case AiPendingJobState.Succeeded:
                    if (job!.ContentUri is not { } contentUri)
                    {
                        operation.TryPublish(() => error.Value = Strings.AiResultUnavailable);
                        break;
                    }

                    Ref<Bitmap> image = await account.SendAsync(
                        token => AiImageResultDownload.DownloadBitmapAsync(content, contentUri, token),
                        requestToken);
                    if (account.AccountChanged || !operation.TryPublish(() => show(image)))
                    {
                        image.Dispose();
                    }
                    else if (!account.AccountChanged)
                    {
                        recovery.TrySettle(attempt);
                    }
                    break;
                case AiPendingJobState.Running:
                    operation.TryPublish(() => error.Value = Strings.AiRequestInProgress);
                    break;
                default:
                    recovery.TrySettle(attempt);
                    operation.TryPublish(() => error.Value = AiPendingJobLookup.MessageFor(state, job));
                    break;
            }
        }
        catch (Exception ex) when (AiRequestFailure.Classify(ex) is { } failure)
        {
            operation.TryPublish(() => error.Value = failure.Message);
        }
        catch (OperationCanceledException) when (operation.CancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logFailure(ex);
            operation.TryPublish(() => error.Value = Strings.AiUnexpectedError);
        }
    }

    // The picture is paid for: a failed fetch keeps the request's name (the way back to it); showing it retires the name.
    public static async Task ReceiveAsync(Uri contentUri, IdentityOperationLifetime.Operation operation,
        AiAccountJobScope account, IAuthenticatedContentService content, Action<Ref<Bitmap>> show, Action retireName,
        CancellationToken cancellationToken)
    {
        Ref<Bitmap> image = await account.SendAsync(
            token => AiImageResultDownload.DownloadBitmapAsync(content, contentUri, token),
            cancellationToken);
        bool published = false;
        try
        {
            using (account.Enter(cancellationToken))
            {
                published = operation.TryPublish(() => show(image));
            }
            if (published && !account.AccountChanged)
                retireName();
        }
        finally
        {
            if (!published)
                image.Dispose();
        }
    }
}
