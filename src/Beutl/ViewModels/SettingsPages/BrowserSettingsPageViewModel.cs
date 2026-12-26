using System.ComponentModel;
using Avalonia.Threading;
using Beutl.Editor.Components.WebBrowserTab;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class BrowserSettingsPageViewModel : IDisposable, INotifyPropertyChanged
{
    private readonly BrowserProfile _profile;
    private bool _updating;
    private bool _disposed;
    private readonly CompositeDisposable _subscriptions = [];
    private readonly Func<Func<Task>?> _getClearCookies;
    private bool _canClearCookies;
    private readonly CancellationTokenSource _lifetime = new();

    // The profile's filter lists as the box last took them.
    private string[] _shownListUrls;

    public BrowserSettingsPageViewModel()
        : this(BrowserProfile.Default, BrowserWebViewRegistry.CreateCookieClearAction) { }

    internal BrowserSettingsPageViewModel(BrowserProfile profile, Func<Func<Task>?> getClearCookies)
    {
        _profile = profile;
        _getClearCookies = getClearCookies;
        SelectedEngineIndex = new((int)profile.Engine);
        SuggestionsEnabled = new(profile.SuggestionsEnabled);
        RecordDownloads = new(profile.RecordDownloads);
        BlockAds = new(profile.BlockAds);
        _shownListUrls = profile.AdBlockListUrls;
        FilterListUrls = new(string.Join(Environment.NewLine, _shownListUrls));
        Feedback.Value = profile.Error;
        _subscriptions.Add(SelectedEngineIndex.Skip(1).Subscribe(_ => Save()));
        _subscriptions.Add(SuggestionsEnabled.Skip(1).Subscribe(_ => Save()));
        _subscriptions.Add(RecordDownloads.Skip(1).Subscribe(_ => Save()));
        _subscriptions.Add(BlockAds.Skip(1).Subscribe(_ => Save()));
        profile.SettingsChanged += Reload;
        AgentsAllowed = new(profile.AgentsAllowed || BrowserAgentPermissions.IsAllowedOnce);
        _subscriptions.Add(AgentsAllowed.Skip(1).Subscribe(SaveAgentsAllowed));
        profile.AgentsAllowedChanged += ReloadAgentsAllowed;
        BrowserAgentPermissions.OnceChanged += ReloadAgentsAllowed;
        profile.AdBlockFilters.Changed += OnFiltersChanged;
        RefreshFilterStatus();
        BrowserWebViewRegistry.Changed += RefreshCookieAvailability;
        RefreshCookieAvailability();
        if (profile.BlockAds)
            _ = LoadFiltersAsync();
    }

    public string[] Engines { get; } = ["Google", "Bing"];
    public ReactivePropertySlim<int> SelectedEngineIndex { get; }
    public ReactivePropertySlim<bool> SuggestionsEnabled { get; }
    public ReactivePropertySlim<bool> RecordDownloads { get; }
    public ReactivePropertySlim<bool> BlockAds { get; }
    public ReactivePropertySlim<string> FilterListUrls { get; }
    public ReactivePropertySlim<bool> IsUpdatingFilters { get; } = new();
    public ReactivePropertySlim<string?> FilterStatus { get; } = new();
    public ReactivePropertySlim<string?> FilterFeedback { get; } = new();
    public ReactivePropertySlim<bool> CookieDeletionConfirmed { get; } = new();
    public ReactivePropertySlim<bool> IsClearingCookies { get; } = new();
    public ReactivePropertySlim<string?> Feedback { get; } = new();
    public ReactivePropertySlim<bool> AgentsAllowed { get; }
    public bool CanClearCookies => _canClearCookies;
    public event PropertyChangedEventHandler? PropertyChanged;

    private void RefreshCookieAvailability()
    {
        if (!_disposed)
            UpdateCookieAvailability(_getClearCookies() != null);
    }

    private void UpdateCookieAvailability(bool available)
    {
        if (_canClearCookies == available)
            return;
        _canClearCookies = available;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanClearCookies)));
    }

    private void Save()
    {
        if (_updating || SelectedEngineIndex.Value is < 0 or > 1)
            return;
        bool saved = _profile.UpdateSettings(
            (BrowserSearchEngine)SelectedEngineIndex.Value,
            SuggestionsEnabled.Value,
            RecordDownloads.Value,
            BlockAds.Value
        );
        if (!saved)
            Reload();
        Feedback.Value = saved ? null : string.Format(Strings.BrowserStorageError, _profile.Error);
        if (saved && BlockAds.Value)
            _ = LoadFiltersAsync();
    }

    private void Reload()
    {
        _updating = true;
        try
        {
            SelectedEngineIndex.Value = (int)_profile.Engine;
            SuggestionsEnabled.Value = _profile.SuggestionsEnabled;
            RecordDownloads.Value = _profile.RecordDownloads;
            BlockAds.Value = _profile.BlockAds;
            // Only when the lists themselves changed, as when settings sync brought them: a switch above must not
            // take back what is being typed in the box.
            if (!_profile.AdBlockListUrls.SequenceEqual(_shownListUrls))
            {
                _shownListUrls = _profile.AdBlockListUrls;
                FilterListUrls.Value = string.Join(Environment.NewLine, _shownListUrls);
            }
        }
        finally
        {
            _updating = false;
        }
    }

    private void OnFiltersChanged() => Dispatcher.UIThread.Post(RefreshFilterStatus);

    private void RefreshFilterStatus()
    {
        if (_disposed)
            return;
        var store = _profile.AdBlockFilters;
        FilterStatus.Value = store.Current is { } rules
            ? string.Format(
                Strings.BrowserAdBlockFilterStatus,
                rules.SupportedCount,
                rules.UnsupportedCount,
                store.UpdatedAt?.ToLocalTime().ToString("g")
            )
            : Strings.BrowserAdBlockNotDownloaded;
    }

    public async Task UpdateFiltersAsync()
    {
        if (_disposed || IsUpdatingFilters.Value)
            return;
        IsUpdatingFilters.Value = true;
        FilterFeedback.Value = Strings.BrowserAdBlockLoading;
        Task<BrowserAdBlockRules>? request = null;
        try
        {
            string[] urls = BrowserAdBlockFilterStore.ParseUrls(FilterListUrls.Value);
            if (!_profile.UpdateAdBlockListUrls(urls))
            {
                FilterFeedback.Value = string.Format(Strings.BrowserStorageError, _profile.Error);
                return;
            }
            request = _profile.AdBlockFilters.UpdateAsync(urls, _lifetime.Token);
            await request;
            if (!_disposed && !_profile.AdBlockFilters.IsSuperseded(request))
            {
                FilterListUrls.Value = string.Join(Environment.NewLine, urls);
                RefreshFilterStatus();
                FilterFeedback.Value = Strings.BrowserAdBlockUpdated;
            }
            else
                ClearSupersededFilterFeedback();
        }
        catch (OperationCanceledException) when (IsAbandonedRequest(request))
        {
            ClearSupersededFilterFeedback();
        }
        catch (Exception ex)
        {
            if (!_disposed)
                FilterFeedback.Value = string.Format(Strings.BrowserAdBlockUpdateFailed, ex.Message);
        }
        finally
        {
            if (!_disposed)
                IsUpdatingFilters.Value = false;
        }
    }

    // Cancelled because the page went away or a newer filter request replaced this one.
    private bool IsAbandonedRequest(Task<BrowserAdBlockRules>? request)
    {
        return _disposed || (request != null && _profile.AdBlockFilters.IsSuperseded(request));
    }

    private async Task LoadFiltersAsync()
    {
        if (_disposed || IsUpdatingFilters.Value)
            return;
        IsUpdatingFilters.Value = true;
        FilterStatus.Value = Strings.BrowserAdBlockLoading;
        Task<BrowserAdBlockRules>? request = null;
        try
        {
            request = _profile.AdBlockFilters.GetAsync(_profile.AdBlockListUrls);
            await request;
            if (!_disposed)
                RefreshFilterStatus();
        }
        catch (OperationCanceledException) when (IsAbandonedRequest(request))
        {
            ClearSupersededFilterFeedback();
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                RefreshFilterStatus();
                FilterFeedback.Value = string.Format(Strings.BrowserAdBlockUpdateFailed, ex.Message);
            }
        }
        finally
        {
            if (!_disposed)
                IsUpdatingFilters.Value = false;
        }
    }

    private void ClearSupersededFilterFeedback()
    {
        if (_disposed)
            return;
        RefreshFilterStatus();
        FilterFeedback.Value = null;
    }

    // On for what is allowed until Beutl closes as well, so that the switch can take that back.
    private void ReloadAgentsAllowed()
    {
        if (_updating)
            return;
        _updating = true;
        try
        {
            AgentsAllowed.Value = _profile.AgentsAllowed || BrowserAgentPermissions.IsAllowedOnce;
        }
        finally
        {
            _updating = false;
        }
    }

    private void SaveAgentsAllowed(bool allowed)
    {
        if (_updating)
            return;
        bool saved;
        _updating = true;
        try
        {
            saved = _profile.SetAgentsAllowed(allowed);
            // The switch is the user's latest word: what was allowed once, and that an agent was stopped, end with it.
            if (saved)
                BrowserAgentPermissions.Reset();
            // Off holds until Beutl closes even when it cannot be saved.
            else if (!allowed)
                BrowserAgentPermissions.Suspend();
        }
        finally
        {
            _updating = false;
        }

        ReloadAgentsAllowed();
        Feedback.Value = saved ? null : string.Format(Strings.BrowserStorageError, _profile.Error);
    }

    public void ClearHistory()
    {
        Feedback.Value = _profile.ClearHistory()
            ? Strings.BrowserHistoryCleared
            : string.Format(Strings.BrowserStorageError, _profile.Error);
    }

    public async Task ClearCookiesAsync()
    {
        if (_disposed || IsClearingCookies.Value)
            return;
        Func<Task>? clearCookies = _getClearCookies();
        UpdateCookieAvailability(clearCookies != null);
        if (clearCookies == null)
        {
            Feedback.Value = Strings.BrowserCookiesUnsupported;
            return;
        }
        if (!CookieDeletionConfirmed.Value)
        {
            Feedback.Value = Strings.BrowserCookieWarning;
            return;
        }
        IsClearingCookies.Value = true;
        try
        {
            await clearCookies();
            if (_disposed)
                return;
            Feedback.Value = Strings.BrowserCookiesCleared;
            CookieDeletionConfirmed.Value = false;
        }
        catch (Exception ex)
        {
            if (!_disposed)
                Feedback.Value = ex.Message;
        }
        finally
        {
            if (!_disposed)
                IsClearingCookies.Value = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _profile.AdBlockFilters.Changed -= OnFiltersChanged;
        BrowserWebViewRegistry.Changed -= RefreshCookieAvailability;
        _profile.SettingsChanged -= Reload;
        _profile.AgentsAllowedChanged -= ReloadAgentsAllowed;
        BrowserAgentPermissions.OnceChanged -= ReloadAgentsAllowed;
        _subscriptions.Dispose();
        AgentsAllowed.Dispose();
        SelectedEngineIndex.Dispose();
        SuggestionsEnabled.Dispose();
        RecordDownloads.Dispose();
        BlockAds.Dispose();
        FilterListUrls.Dispose();
        IsUpdatingFilters.Dispose();
        FilterStatus.Dispose();
        FilterFeedback.Dispose();
        CookieDeletionConfirmed.Dispose();
        IsClearingCookies.Dispose();
        Feedback.Dispose();
    }
}
