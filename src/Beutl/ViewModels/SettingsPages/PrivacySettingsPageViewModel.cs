using System.Reactive.Subjects;
using Beutl.Configuration;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

// How much Beutl sends, in the order of the list. The settings have a switch for each part of Beutl that sends something.
public enum TelemetryLevel
{
    None,
    Usage,
    UsageAndLogs,
}

public sealed class PrivacySettingsPageViewModel : IDisposable
{
    private const int NoLevel = -1;
    private readonly CompositeDisposable _disposables = [];
    private readonly TelemetryConfig _config;
    private readonly Subject<Unit> _written = new();
    private bool _isWriting;

    public PrivacySettingsPageViewModel(TelemetryConfig configuration)
    {
        _config = configuration;
        // A level is written switch by switch, and is shown once all of them are.
        IObservable<Unit> changed = Observable.Merge(
                _config.Beutl_Application.GetObservable(),
                _config.Beutl_PackageManagement.GetObservable(),
                _config.Beutl_Api_Client.GetObservable(),
                _config.Beutl_Logging.GetObservable())
            .Where(_ => !_isWriting)
            .Select(_ => Unit.Default)
            .Merge(_written);

        Level = changed.Select(_ => ReadLevel()).ToReactiveProperty(ReadLevel()).DisposeWith(_disposables);
        Description = changed.Select(_ => Describe())
            .ToReadOnlyReactivePropertySlim(Describe())
            .DisposeWith(_disposables);
        Placeholder = changed.Select(_ => NameOfNoLevel())
            .ToReadOnlyReactivePropertySlim(NameOfNoLevel())
            .DisposeWith(_disposables);

        Level.Where(level => level != NoLevel).Subscribe(level => WriteLevel((TelemetryLevel)level)).DisposeWith(_disposables);
    }

    // The index of the TelemetryLevel in the list, or NoLevel for settings that are none of them: the user has not
    // answered yet, or an earlier version switched on only some of the parts. They stay until the user chooses a level.
    public ReactiveProperty<int> Level { get; }

    // What the list shows for NoLevel.
    public IReadOnlyReactiveProperty<string?> Placeholder { get; }

    // What is sent now.
    public IReadOnlyReactiveProperty<string?> Description { get; }

    private int ReadLevel()
        => (_config.Beutl_Application.Value, _config.Beutl_PackageManagement.Value, _config.Beutl_Api_Client.Value, _config.Beutl_Logging.Value) switch
        {
            (false, false, false, false) => (int)TelemetryLevel.None,
            (true, true, true, false) => (int)TelemetryLevel.Usage,
            (true, true, true, true) => (int)TelemetryLevel.UsageAndLogs,
            _ => NoLevel,
        };

    private void WriteLevel(TelemetryLevel level)
    {
        if ((int)level == ReadLevel()) return;

        bool usage = level >= TelemetryLevel.Usage;
        _isWriting = true;
        try
        {
            _config.Beutl_Application.Value = usage;
            _config.Beutl_PackageManagement.Value = usage;
            _config.Beutl_Api_Client.Value = usage;
            _config.Beutl_Logging.Value = level == TelemetryLevel.UsageAndLogs;
        }
        finally
        {
            _isWriting = false;
        }

        _written.OnNext(Unit.Default);
    }

    private string? NameOfNoLevel()
        => Services.Telemetry.IsConsentConfigured(_config) ? ExportStrings.Custom : SettingsStrings.SettingsScope_NotSet;

    private string? Describe() => (TelemetryLevel)ReadLevel() switch
    {
        TelemetryLevel.Usage => SettingsStrings.Telemetry_Level_Usage_Description,
        TelemetryLevel.UsageAndLogs => SettingsStrings.Telemetry_Level_UsageAndLogs_Description,
        _ => null,
    };

    public void Dispose()
    {
        _disposables.Dispose();
        _written.Dispose();
    }
}
