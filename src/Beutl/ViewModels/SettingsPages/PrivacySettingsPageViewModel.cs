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

        Level = changed.Select(_ => (int)ReadLevel()).ToReactiveProperty((int)ReadLevel()).DisposeWith(_disposables);
        Description = changed.Select(_ => Describe())
            .ToReadOnlyReactivePropertySlim(Describe())
            .DisposeWith(_disposables);

        // The list has no selection while it is built.
        Level.Where(level => level >= 0).Subscribe(level => WriteLevel((TelemetryLevel)level)).DisposeWith(_disposables);
    }

    // The index of the TelemetryLevel in the list.
    public ReactiveProperty<int> Level { get; }

    // What is sent now.
    public IReadOnlyReactiveProperty<string?> Description { get; }

    private TelemetryLevel ReadLevel()
    {
        if (_config.Beutl_Logging.Value == true) return TelemetryLevel.UsageAndLogs;

        return _config.Beutl_Application.Value == true
            || _config.Beutl_PackageManagement.Value == true
            || _config.Beutl_Api_Client.Value == true
                ? TelemetryLevel.Usage
                : TelemetryLevel.None;
    }

    // Settings of an earlier version can have only some of the parts of a level. They stay until the user chooses one.
    private void WriteLevel(TelemetryLevel level)
    {
        if (level == ReadLevel()) return;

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

    private string? Describe() => ReadLevel() switch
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
