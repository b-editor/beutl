using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class VersionControlSettingsPageViewModel : IDisposable
{
    private readonly CompositeDisposable _disposables = [];

    public VersionControlSettingsPageViewModel(VersionControlConfig config)
    {
        EnableVersionControlForNewProjects = SettingBinding.Bind(config.EnableForNewProjects, _disposables);
        AutoCommitOnSave = SettingBinding.Bind(config.AutoCommitOnSave, _disposables);
        AutoCommitOnClose = SettingBinding.Bind(config.AutoCommitOnClose, _disposables);
        UseLfsWhenAvailable = SettingBinding.Bind(config.UseLfsWhenAvailable, _disposables);

        // No path is the git on the PATH. The text is not set back while typed, so a path keeps its spaces.
        GitExecutablePath = SettingBinding.Bind(
            config.GitExecutablePath,
            static value => value ?? string.Empty,
            static value => string.IsNullOrWhiteSpace(value) ? null : value.Trim(),
            _disposables
        );

        LargeMediaWarningThresholdMb = SettingBinding.Bind(
            config.LargeMediaWarningThresholdMb,
            v => v,
            v => Math.Max(1, v),
            _disposables,
            showHeld: true
        );
    }

    public ReactiveProperty<bool> EnableVersionControlForNewProjects { get; }

    public ReactiveProperty<bool> AutoCommitOnSave { get; }

    public ReactiveProperty<bool> AutoCommitOnClose { get; }

    public ReactiveProperty<string> GitExecutablePath { get; }

    public ReactiveProperty<bool> UseLfsWhenAvailable { get; }

    public ReactiveProperty<int> LargeMediaWarningThresholdMb { get; }

    public void Dispose() => _disposables.Dispose();
}
