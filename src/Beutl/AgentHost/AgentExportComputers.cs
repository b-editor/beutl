using Avalonia.Threading;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.Api.Services;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Media.Encoding;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Services.ComputerExports;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentHost;

// Has the user's other computers export for agents, as the export panel does. Such an export is listed with the running ones, goes
// on without its project, and also after Beutl was started again. closing is canceled when the host ends, before its jobs are: the
// agent hears no more then, and the export goes on.
internal sealed class AgentExportComputers(EditorService editors, CancellationToken closing) : IExportComputers
{
    // The list of the account's computers is known mostly. Beutl Web may not answer, and those that are online are known without it.
    private static readonly TimeSpan s_refreshLimit = TimeSpan.FromSeconds(5);

    private RemoteControlService? Remote => editors.AppServices.GetService<RemoteControlService>();

    public async Task<IReadOnlyList<ExportComputerOption>> ListAsync(CancellationToken cancellationToken)
    {
        if (Remote is not { IsSignedIn: true, SentExports: not null } remote) return [];

        await remote.Computers.RefreshAsync().WaitAsync(s_refreshLimit, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        cancellationToken.ThrowIfCancellationRequested();
        return [.. remote.Computers.GetComputers().Select(computer => new ExportComputerOption(computer.Name, IsReady(computer), DescribeState(computer)))];
    }

    private static bool IsReady(RemoteComputer computer) => computer is { IsLinked: true, State: RemoteComputerState.Online };

    private static string DescribeState(RemoteComputer computer) => computer switch
    {
        { State: RemoteComputerState.Offline } => "offline",
        { State: RemoteComputerState.Outdated } => "outdated",
        { IsLinked: true } => "online",
        _ => "not_linked",
    };

    public async Task<ComputerExportResult> ExportAsync(
        ComputerExportRequest request, Action<string, double> onProgress, CancellationToken cancellationToken)
    {
        (SentExports exports, RemoteComputer computer) = Find(request.Computer);
        ControllableEncodingExtension encoder = FindEncoder(request.Encoder);
        EncodingController controller = encoder.CreateController(request.OutputPath);
        if (request.Video is { } video) EncoderSettingsJson.Populate(controller.VideoSettings, video);
        if (request.Audio is { } audio) EncoderSettingsJson.Populate(controller.AudioSettings, audio);
        var settings = new ComputerExportSettings(
            Path.GetFileName(request.OutputPath), ComputerExportFormats.Describe(encoder, controller), request.Video, request.Audio, request.Fit,
            request.Supersampling, SizeLimit: null, request.Loudness);

        onProgress("checking", 0);
        await CheckAsync(exports, computer, request, settings, cancellationToken).ConfigureAwait(false);

        SentExport export = exports.Start(new SentExportRequest(
            Guid.NewGuid(), new Beutl.Services.ComputerExports.ExportComputer(computer.Key, computer.Name), request.OutputPath, request.SceneId,
            new SceneToSend(request.Scene, request.Range, request.Fonts, request.MinAppVersion), settings)
        {
            AgentThreadId = AgentTurnHistoryTracker.RequestTurn?.ThreadId,
            IsByAgent = true,
            KeepsExistingFiles = request.KeepsExistingFiles,
        });
        // As every other subscriber of a running export, on the UI thread.
        IDisposable progress = await Dispatcher.UIThread.InvokeAsync(
            () => export.Progress.Subscribe(now => onProgress(DescribeStep(now), now.Ratio ?? 0)));
        using CancellationTokenRegistration stop = cancellationToken.Register(() =>
        {
            if (!closing.IsCancellationRequested) export.Stop();
        });
        try
        {
            (string file, _) = await export.Completion.WaitAsync(closing).ConfigureAwait(false);
            return new ComputerExportResult(file, export.FileCount);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !closing.IsCancellationRequested && export.WasStopped)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.StoppedByUser, "The user stopped this export in Beutl.", request.OutputPath, "Do not start it again unless the user asks for it."));
        }
        catch (SentExportException ex)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.RenderingUnavailable, ex.Detail is { } detail ? $"{ex.Message} {detail}" : ex.Message, request.Computer));
        }
        finally
        {
            Dispatcher.UIThread.Post(progress.Dispose);
        }
    }

    private static string DescribeStep(OutputProgress progress) => progress.Elsewhere?.Step switch
    {
        OutputStep.Sending => "sending",
        OutputStep.Waiting => "waiting",
        OutputStep.Exporting => "encoding",
        OutputStep.Receiving => "receiving",
        _ => "preparing",
    };

    private (SentExports, RemoteComputer) Find(string name)
    {
        IReadOnlyList<RemoteComputer> computers = Remote is { IsSignedIn: true, SentExports: not null } remote ? remote.Computers.GetComputers() : [];
        if (computers.FirstOrDefault(computer => string.Equals(computer.Name, name, StringComparison.OrdinalIgnoreCase)) is not { } found)
        {
            throw ReconcileException.Rejected(
                $"There is no computer '{name}'.", "computer",
                computers.Count > 0 ? $"There are: {string.Join(", ", computers.Select(computer => computer.Name))}."
                    : "The user has to sign in to the same account in Beutl on both computers.");
        }

        if (IsReady(found)) return (Remote!.SentExports!, found);

        throw ReconcileException.Rejected(
            $"'{found.Name}' cannot export now: {DescribeState(found)}.", "computer",
            found.State switch
            {
                RemoteComputerState.Offline => "Beutl has to run on it.",
                RemoteComputerState.Outdated => "It needs a newer version of Beutl.",
                _ => "The user has to connect it once, under the other computers in Beutl's account settings, and confirm it there too.",
            });
    }

    // The editor's own encoder, by whose type the other computer knows it.
    private ControllableEncodingExtension FindEncoder(ControllableEncodingExtension encoder)
        => editors.ExtensionProvider.GetExtensions<ControllableEncodingExtension>().FirstOrDefault(
            own => encoder is FFmpegHeadlessEncodingExtension ? own is FFmpegControlledEncodingExtension : own.GetType() == encoder.GetType()) ?? encoder;

    // The panel asks before it exports too. What the other computer lacks is told at once, and not once everything is sent.
    private static async Task CheckAsync(
        SentExports exports, RemoteComputer computer, ComputerExportRequest request, ComputerExportSettings settings, CancellationToken cancellationToken)
    {
        SentExportForecast forecast;
        try
        {
            // It takes over what it gets, so it gets a copy.
            var scene = new Beutl.Editor.SceneSnapshot.PackedCapture(request.Scene);
            ComputerExportPackage package = await Task.Run(
                () => ComputerExportPackage.Create(scene.Unpack(), request.Range, settings.Format, request.Fonts, request.MinAppVersion), cancellationToken).ConfigureAwait(false);
            forecast = await exports.ForecastAsync(computer.Key, package, settings.Format, cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteComputerException ex)
        {
            throw new ReconcileException(new ToolError(ErrorCode.RenderingUnavailable, ComputerExportText.Describe(ex, computer.Name), "computer"));
        }

        List<string> problems = [.. forecast.Problems.Select(problem => ComputerExportText.Describe(problem, computer.Name, exports.Services.FindExtension))];
        if (settings.Loudness is not null && settings.Format.Audio is not null && !forecast.SetsLoudness)
            problems.Add(string.Format(ExportStrings.Computer_NoLoudness, computer.Name));
        if (forecast.ToSend > forecast.FreeSpace)
            problems.Add(string.Format(ExportStrings.Computer_NoSpace, computer.Name));
        if (problems.Count == 0) return;

        throw new ReconcileException(new ToolError(
            ErrorCode.RenderingUnavailable, string.Join(" ", problems), "computer",
            "The export panel can install what is missing there, when the user chooses that computer in it."));
    }
}
