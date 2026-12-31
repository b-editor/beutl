using Avalonia.Controls;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Pages;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.ComputerExports;
using Beutl.ViewModels.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.Export;

// A computer in the menu of the field. Detail says that it is not there.
internal sealed record ExportComputerOption(string Name, string? Detail, bool IsSelected, Action Select);

// The computer that exports: this one, or another one of the account, which a scene of another computer leaves no choice of. The other
// one is asked before an export what it lacks for it, and how much it has to be sent.
internal sealed partial class ExportPanelViewModel
{
    private const string ComputerPreference = "Export.Computer";

    // Mostly the other computer answers sooner. What it said last stays until then.
    private static readonly TimeSpan s_answerDelay = TimeSpan.FromMilliseconds(300);
    // How often a computer is asked whether something still stands in the way there.
    private static readonly TimeSpan s_helpInterval = TimeSpan.FromSeconds(3);

    private readonly RemoteControlService? _remote;
    private readonly SerialDisposable _computerChanges;
    // As it was when it was last looked at. Null stands for this computer.
    private RemoteComputer? _computer;
    private (object Key, Task<ComputerExportPackage> Package)? _package;
    private (object Key, Task<SentExportForecast> Forecast)? _forecast;
    private ComputerAnswer? _answer;

    private sealed record ComputerAnswer(IReadOnlyList<ExportNoticeViewModel> Notices, bool CanExport, string Text);

    private SentExports? SentExports => _remote?.SentExports;

    private bool IsExportedHere => _computer is null && _elsewhere is null;

    private ExportComputer? ExportsOn => _computer is { } computer ? new ExportComputer(computer.Key, computer.Name) : null;

    // The field is of no use while there is no other computer.
    public ReactivePropertySlim<bool> HasComputers { get; } = new();

    public ReactivePropertySlim<string> ComputerName { get; } = new(ExportStrings.ThisComputer);

    public string ComputersTip
        => _elsewhere is null ? ExportStrings.ExportOn_Tip : string.Format(ExportStrings.ExportThere_Tip, _elsewhere.Computer.Name);

    private IReadOnlyList<RemoteComputer> ListComputers() => _remote is { IsSignedIn: true, SentExports: not null } ? _remote.Computers.GetComputers() : [];

    private RemoteComputer? FindComputer(RemotePublicKey key) => ListComputers().FirstOrDefault(computer => computer.Key.Equals(key));

    // For the menu of the field.
    public IReadOnlyList<ExportComputerOption> GetComputers()
    {
        if (_elsewhere is not null) return _computer is { } there ? [Describe(there)] : [];

        return [new(ExportStrings.ThisComputer, null, _computer is null, () => SelectComputer(null)), .. ListComputers().Select(Describe)];

        ExportComputerOption Describe(RemoteComputer computer) => new(
            computer.Name, computer.State == RemoteComputerState.Offline ? SettingsStrings.OtherComputers_Offline : null,
            computer.Key.Equals(_computer?.Key), () => SelectComputer(computer));
    }

    public Task ManageComputersAsync(Window owner)
        => _editor.EditorService.CreateSettings is { } create
            ? SettingsDialog.ShowAsync(owner, create, static settings => settings.GoToAccountSettingsPage())
            : Task.CompletedTask;

    // Each time the panel opens it starts with the computer that was chosen last, as long as that one is there.
    private void OpenComputers()
    {
        if (_remote is not { SentExports: not null }) return;

        EventHandler changed = (_, _) => Dispatcher.UIThread.Post(FollowComputers);
        _remote.Computers.Changed += changed;
        _computerChanges.Disposable = Disposable.Create(() => _remote.Computers.Changed -= changed);
        _ = _remote.Computers.RefreshAsync();
        IReadOnlyList<RemoteComputer> computers = ListComputers();
        HasComputers.Value = _elsewhere is not null || computers.Count > 0;
        string last = Preferences.Default.Get(ComputerPreference, "");
        UseComputer(computers.FirstOrDefault(computer => computer is { IsLinked: true, State: RemoteComputerState.Online } && computer.Key.Value == last));
    }

    private void CloseComputers()
    {
        _computerChanges.Disposable = null;
        // It can be large, and the scene may be another one the next time.
        _package = null;
        AskAgain();
    }

    private void SelectComputer(RemoteComputer? computer)
    {
        if (_elsewhere is null) Preferences.Default.Set(ComputerPreference, computer?.Key.Value ?? "");
        // Its user allows the link once.
        if (computer is { IsLinked: false, State: RemoteComputerState.Online or RemoteComputerState.Denied or RemoteComputerState.Unreachable })
            _remote!.Computers.Connect(computer);
        UseComputer(computer is null ? null : FindComputer(computer.Key) ?? computer);
        if (computer is not null) CanExport.Value = false;
        Describe();
        Check(atOnce: true);
    }

    private void UseComputer(RemoteComputer? computer)
    {
        AskAgain();
        if (_elsewhere is not null) computer = FindComputer(_elsewhere.Computer.Key);
        _computer = computer;
        ComputerName.Value = computer?.Name ?? _elsewhere?.Computer.Name ?? ExportStrings.ThisComputer;
        Draft.Value?.Computer = ExportsOn;
    }

    private void AskAgain()
    {
        _forecast = null;
        _answer = null;
        _notInstalledThere.Clear();
    }

    // A computer comes or goes, or its user has answered.
    private void FollowComputers()
    {
        if (_isDisposed || !IsOpen.Value) return;

        HasComputers.Value = _elsewhere is not null || ListComputers().Count > 0;
        RemoteComputer? before = _computer;
        if ((_elsewhere?.Computer.Key ?? before?.Key) is not { } key) return;

        RemoteComputer? now = FindComputer(key);
        // It has left the account, or the question for the link was taken back.
        bool isGivenUp = now is null || (now is { IsLinked: false, State: RemoteComputerState.Online } && before?.State
            is RemoteComputerState.Waiting or RemoteComputerState.Confirming or RemoteComputerState.Allowed or RemoteComputerState.Asking);
        if (isGivenUp) UseComputer(null);
        else if ((now!.State, now.IsLinked, now.Name, now.Code) != (before?.State, before?.IsLinked, before?.Name, before?.Code)) UseComputer(now);
        else return;

        Describe();
        Check(atOnce: true);
    }

    // ---- what the other computer says

    private async Task<ComputerAnswer> AskComputerAsync(RemoteComputer computer, OutputViewModel draft, EncodingController controller)
    {
        if (DescribeState(computer) is { } state) return new ComputerAnswer([state], false, "");

        try
        {
            RemoteComputerExportFormat format = ComputerExportFormats.Describe(draft.SelectedEncoder.Value!, controller);
            double? bytes = EstimateBytes(controller);
            if (_elsewhere is { } there)
            {
                var scene = (SceneVersion.Value, _range, format);
                if (_forecast is not { } asked || !asked.Key.Equals(scene))
                    _forecast = asked = (scene, SentExports!.ForecastAsync(computer.Key, there.Describe(_range), format, CancellationToken.None));
                return Describe(computer, await asked.Forecast, FileFormat.Floor, bytes);
            }

            Task<ComputerExportPackage> packing = PackAsync(format);
            if (_forecast is not { } known || !known.Key.Equals((packing, format)))
                _forecast = known = ((packing, format), ForecastAsync(computer.Key, packing, format));
            return Describe(computer, await known.Forecast, (await packing).MinAppVersion, bytes);
        }
        catch (RemoteComputerException ex)
        {
            _logger.LogInformation(ex, "Another computer could not be asked about an export.");
            return new ComputerAnswer([DescribeError(computer, ex)], false, "");
        }
        catch (Exception ex)
        {
            // The export itself says what is wrong.
            _logger.LogWarning(ex, "Another computer did not answer about an export.");
            return new ComputerAnswer([], true, "");
        }
    }

    // What stands in the way of an export of a scene over there is put right over there, and nothing tells of it.
    private async Task WaitForHelpAsync(int version, RemoteComputer computer, OutputViewModel draft, EncodingController controller, ComputerAnswer known)
    {
        ComputerAnswer now;
        do
        {
            await Task.Delay(s_helpInterval);
            if (IsOutdated()) return;

            _forecast = null;
            now = await AskComputerAsync(computer, draft, controller);
            if (IsOutdated()) return;
        }
        while (now.CanExport == known.CanExport && now.Notices.Select(Read).SequenceEqual(known.Notices.Select(Read)));

        Check(atOnce: true);

        bool IsOutdated() => version != _checkVersion || _isDisposed || !IsOpen.Value;

        static (string, string?) Read(ExportNoticeViewModel notice) => (notice.Text, notice.Detail);
    }

    // What the export needs of the scene. The settings that change nothing of it leave it alone.
    private Task<ComputerExportPackage> PackAsync(RemoteComputerExportFormat format)
    {
        var key = (SceneVersion.Value, _range, format.Video?.FrameRate, format.Video is null, format.Audio is null);
        if (_package is not { } known || !known.Key.Equals(key))
        {
            SceneSnapshot.SceneCapture scene = SceneSnapshot.Capture(Scene);
            TimeRange? range = _range;
            FontManager fonts = _editor.GetRequiredService<FontManager>();
            string minAppVersion = Scene.FindHierarchicalParent<Project>()?.MinAppVersion ?? FileFormat.Floor;
            _package = known = (key, Task.Run(() => ComputerExportPackage.Create(scene, range, format, fonts, minAppVersion)));
        }

        return known.Package;
    }

    private async Task<SentExportForecast> ForecastAsync(RemotePublicKey computer, Task<ComputerExportPackage> packing, RemoteComputerExportFormat format)
        => await SentExports!.ForecastAsync(computer, await packing, format, CancellationToken.None);

    private ComputerAnswer Describe(RemoteComputer computer, SentExportForecast forecast, string minAppVersion, double? bytes)
    {
        List<ExportNoticeViewModel> notices = [.. forecast.Problems.Select(problem => DescribeProblem(computer, problem, minAppVersion))];
        if (Draft.Value is { Loudness.Value: not null, Controller.Value.IsAudioEnabled: true } && !forecast.SetsLoudness)
        {
            notices.Add(new ExportNoticeViewModel(Text(ExportStrings.Computer_NoLoudness, computer))
            {
                Detail = string.Format(ExportStrings.Computer_Update, computer.Name, BeutlApplication.Version),
            });
        }

        double needed = forecast.ToSend + (bytes ?? 0);
        if (needed > forecast.FreeSpace)
        {
            notices.Add(new ExportNoticeViewModel(Text(ExportStrings.Computer_NoSpace, computer))
            {
                Detail = string.Format(ExportStrings.Computer_NoSpace_Detail, ExportFormat.Size(needed), ExportFormat.Size(forecast.FreeSpace)),
            });
        }

        string text = _elsewhere is not null ? bytes is { } video ? DescribeWay(video, ExportStrings.ToReceive, ExportStrings.ToReceiveWithTime, isAbout: true) : ""
            : !forecast.HasFiles ? ""
            : forecast.ToSend == 0 ? ExportStrings.NothingToSend
            : DescribeWay(forecast.ToSend, ExportStrings.ToSend, ExportStrings.ToSendWithTime, isAbout: false);
        return new ComputerAnswer(notices, notices.Count == 0, text);

        // How much goes from one computer to the other, and how long that takes where the speed is known.
        string DescribeWay(double size, string alone, string withTime, bool isAbout)
        {
            string amount = isAbout ? ExportFormat.About(ExportFormat.Size(size)) : ExportFormat.Size(size);
            return forecast.Speed is > 0 and var speed
                ? string.Format(withTime, amount, ExportFormat.About(ExportFormat.Time(TimeSpan.FromSeconds(size / speed))))
                : string.Format(alone, amount);
        }
    }

    private ExportNoticeViewModel DescribeProblem(RemoteComputer computer, RemoteComputerExportProblem problem, string minAppVersion)
    {
        ComputerExportServices services = SentExports!.Services;
        if (problem.Kind == RemoteComputerExportProblemKind.Component) return DescribeFFmpeg(computer);
        if (ComputerExportText.FindExtensions(problem, services.FindExtension) is { Length: > 0 } extensions) return DescribeExtensions(computer, extensions);

        return new ExportNoticeViewModel(ComputerExportText.Describe(problem, computer.Name, services.FindExtension))
        {
            Detail = problem.Kind switch
            {
                RemoteComputerExportProblemKind.Outdated => string.Format(ExportStrings.Computer_Update, computer.Name, minAppVersion),
                RemoteComputerExportProblemKind.Types => string.Format(ExportStrings.Computer_Update, computer.Name, BeutlApplication.Version),
                _ => null,
            },
        };
    }

    // Null when it can be asked.
    private ExportNoticeViewModel? DescribeState(RemoteComputer computer)
    {
        RemoteComputers computers = _remote!.Computers;
        return computer switch
        {
            { State: RemoteComputerState.Waiting } => new ExportNoticeViewModel(Text(ExportStrings.Computer_Waiting, computer), Strings.Cancel, () =>
            {
                computers.Cancel(computer);
                SelectComputer(null);
            }, isWarning: false)
            {
                // The key is there once the other computer has answered.
                Detail = computer.Code is { } code ? string.Format(ExportStrings.Computer_Waiting_Detail, computer.Name, code)
                    : Text(SettingsStrings.OtherComputers_WaitingDetails, computer),
            },
            { State: RemoteComputerState.Confirming } => new ExportNoticeViewModel(
                Text(ExportStrings.Computer_Confirm, computer), SettingsStrings.OtherComputers_Connect, () => computers.Allow(computer), isWarning: false)
            {
                Detail = string.Format(ExportStrings.Computer_Confirm_Detail, computer.Name, computer.Code),
            },
            { State: RemoteComputerState.Asking } => new ExportNoticeViewModel(
                Text(SettingsStrings.OtherComputers_RequestTitle, computer), SettingsStrings.RemoteControl_Allow, () => computers.Allow(computer), isWarning: false)
            {
                Detail = string.Format(SettingsStrings.OtherComputers_RequestMessage, computer.Code),
            },
            { State: RemoteComputerState.Allowed } => new ExportNoticeViewModel(Text(ExportStrings.Computer_Allowed, computer), isWarning: false),
            { State: RemoteComputerState.Denied } => ConnectAgain(ExportStrings.Computer_Denied),
            { State: RemoteComputerState.Unreachable } => ConnectAgain(ExportStrings.Computer_NoAnswer),
            { State: RemoteComputerState.Outdated } => TooOld(computer),
            { State: RemoteComputerState.Offline } => new ExportNoticeViewModel(Text(ExportStrings.Computer_Offline, computer))
            {
                Detail = ExportStrings.Computer_Offline_Detail,
            },
            { IsLinked: false } => new ExportNoticeViewModel(
                Text(ExportStrings.Computer_Unlinked, computer), SettingsStrings.OtherComputers_Connect, () => computers.Connect(computer)),
            _ => null,
        };

        ExportNoticeViewModel ConnectAgain(string text)
            => new(Text(text, computer), SettingsStrings.OtherComputers_ConnectAgain, () => computers.Connect(computer));
    }

    private ExportNoticeViewModel DescribeError(RemoteComputer computer, RemoteComputerException error) => error.Error switch
    {
        RemoteComputerError.Unsupported => TooOld(computer),
        // The relay still has it, as after it lost its network.
        RemoteComputerError.Offline => new ExportNoticeViewModel(Text(ExportStrings.Computer_NoAnswer, computer), ExportStrings.Retry, Retry),
        _ => new ExportNoticeViewModel(ComputerExportText.Describe(error, computer.Name), ExportStrings.Retry, Retry)
        {
            Detail = error.Error == RemoteComputerError.NoDirectConnection ? ExportStrings.Computer_NotReached_Detail : null,
        },
    };

    private static ExportNoticeViewModel TooOld(RemoteComputer computer) => new(Text(ExportStrings.Computer_TooOld, computer))
    {
        Detail = string.Format(ExportStrings.Computer_Update, computer.Name, BeutlApplication.Version),
    };

    private void Retry()
    {
        AskAgain();
        Check(atOnce: true);
    }

    private static string Text(string format, RemoteComputer computer) => string.Format(format, computer.Name);
}
