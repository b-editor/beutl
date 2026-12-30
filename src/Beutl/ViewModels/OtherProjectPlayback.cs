using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Services.ComputerExports;
using Beutl.Services.OtherComputers;
using FluentIcons.Common;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using Bitmap = Beutl.Media.Bitmap;

namespace Beutl.ViewModels;

// The preview of a project on another computer: its frames, and what plays them. On the UI thread.
internal sealed class OtherProjectPlayback : IAsyncDisposable
{
    // A connection that is there sooner needs no word.
    private static readonly TimeSpan s_quiet = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger = Log.CreateLogger<OtherProjectPlayback>();
    private readonly CompositeDisposable _disposables = [];
    private readonly OtherProjectEditor _editor;
    private readonly OtherProjectPlayer _player;
    private readonly string _computerName;
    private readonly RuntimeComponentManager? _components;
    private readonly Func<Task<bool>>? _installThere;
    private readonly DispatcherTimer _patience;
    // The last frame that the window has not shown yet.
    private Ref<Bitmap>? _arrived;
    private bool _isShowing;
    // The last thing that the user has asked for, which this computer may not be able to do.
    private bool _wantsToPlay;
    // The other computer is asked to install FFmpeg, or has not been able to.
    private bool _isInstallingThere;
    private bool _hasFailedThere;
    private bool _isDisposed;

    // Owns the player. isOpen tells whether the other computer is there, and installThere has it install FFmpeg.
    public OtherProjectPlayback(
        OtherProjectEditor editor, OtherProjectPlayer player, string computerName, IObservable<bool> isOpen, EditorConfig config, RuntimeComponentManager? components,
        Func<Task<bool>>? installThere = null)
    {
        _installThere = installThere;
        _editor = editor;
        _player = player;
        _computerName = computerName;
        _components = components;
        _patience = new DispatcherTimer(s_quiet, DispatcherPriority.Normal, (_, _) => OnStillConnecting()) { IsEnabled = false };
        Frame = new ReactivePropertySlim<Ref<Bitmap>?>().DisposeWith(_disposables);
        Notice = new ReactivePropertySlim<OtherProjectNotice?>().DisposeWith(_disposables);
        IsFrameOnly = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        TimeDisplayFormat = SettingBinding.Bind(config.TimeDisplayFormat, _disposables);
        CurrentTimeText = player.Position.CombineLatest(player.FrameRate, TimeDisplayFormat, TimeDisplayFormatter.Format)
            .ToReadOnlyReactivePropertySlim("").DisposeWith(_disposables);
        EndTimeText = player.Duration.CombineLatest(player.FrameRate, TimeDisplayFormat, TimeDisplayFormatter.Format)
            .ToReadOnlyReactivePropertySlim("").DisposeWith(_disposables);
        LastFrame = player.Duration.CombineLatest(player.FrameRate, (_, _) => player.LastFrame).ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        CurrentTime = new ReactivePropertySlim<MediaTime>().DisposeWith(_disposables);

        player.Position.Subscribe(Show).DisposeWith(_disposables);
        CurrentTime.Skip(1).Where(_ => !_isShowing).Subscribe(Seek).DisposeWith(_disposables);
        player.IsPlaying.Subscribe(editor.ShowPlaying).DisposeWith(_disposables);
        editor.Sought += Seek;

        PlayPause = isOpen.ToReactiveCommandSlim().WithSubscribe(() => _ = PlayPauseAsync()).DisposeWith(_disposables);
        // The playhead moves also while the other computer is away. The frame there shows once it is back.
        Next = new ReactiveCommandSlim().WithSubscribe(() => _ = player.StepAsync(1)).DisposeWith(_disposables);
        Previous = new ReactiveCommandSlim().WithSubscribe(() => _ = player.StepAsync(-1)).DisposeWith(_disposables);
        Start = new ReactiveCommandSlim().WithSubscribe(() => Seek(MediaTime.Zero)).DisposeWith(_disposables);
        End = new ReactiveCommandSlim().WithSubscribe(() => Seek(player.LastFrame)).DisposeWith(_disposables);

        player.Stream.PictureShown += OnPictureShown;
        player.Stream.State.Subscribe(OnStreamChanged).DisposeWith(_disposables);
        if (_components is null) return;

        _components.StatusChanged += OnComponentChanged;
        _components.Installed += OnComponentInstalled;
    }

    // The last one that has come. Null before the first.
    public ReactivePropertySlim<Ref<Bitmap>?> Frame { get; }

    // Moving it asks the other computer for the frame there.
    public ReactivePropertySlim<MediaTime> CurrentTime { get; }

    public ReadOnlyReactivePropertySlim<MediaTime> LastFrame { get; }

    public ReactivePropertySlim<Rational> FrameRate => _player.FrameRate;

    public ReadOnlyReactivePropertySlim<string> CurrentTimeText { get; }

    public ReadOnlyReactivePropertySlim<string> EndTimeText { get; }

    public ReactiveProperty<TimeDisplayFormat> TimeDisplayFormat { get; }

    public ReactivePropertySlim<bool> IsPlaying => _player.IsPlaying;

    public ReactivePropertySlim<bool> IsLoopEnabled => _player.IsLoopEnabled;

    // The frame takes the whole tab.
    public ReactivePropertySlim<bool> IsFrameOnly { get; }

    // The size of the window here says nothing to the other computer.
    public RenderScale[] Resolutions { get; } = [RenderScale.Full, RenderScale.Half, RenderScale.Quarter];

    public RenderScale Resolution
    {
        get => _player.Resolution.Value;
        set => _ = _player.SetResolutionAsync(value);
    }

    public ReactiveCommandSlim PlayPause { get; }

    public ReactiveCommandSlim Next { get; }

    public ReactiveCommandSlim Previous { get; }

    public ReactiveCommandSlim Start { get; }

    public ReactiveCommandSlim End { get; }

    // What keeps the scene from playing here.
    public ReactivePropertySlim<OtherProjectNotice?> Notice { get; }

    private RuntimeComponentInstaller? FFmpeg => _components?.Find(ComputerExportServices.FFmpegId);

    private void Seek(MediaTime time) => _ = _player.SeekAsync(time);

    private void Show(MediaTime position)
    {
        _isShowing = true;
        try
        {
            CurrentTime.Value = position;
            _editor.ShowPlayhead(position);
        }
        finally
        {
            _isShowing = false;
        }
    }

    // For a key or a click, which can come while the other computer is away.
    public void TogglePlaying()
    {
        if (PlayPause.CanExecute()) PlayPause.Execute();
    }

    // The view lets the user write a time then.
    public event Action? TimeEditRequested;

    public void RequestTimeEdit() => TimeEditRequested?.Invoke();

    // A time that the user has written.
    public bool TryParseTimecode(string input, out MediaTime target, out GotoTimecodeError error)
    {
        target = MediaTime.Zero;
        Rational rate = FrameRate.Value;
        if (!GotoTimecodeParser.TryParse(input, rate, _player.Position.Value, _editor.Scene.Markers, TimeDisplayFormat.Value, out MediaTime parsed, out error)) return false;

        if (parsed < MediaTime.Zero || parsed > LastFrame.Value)
        {
            error = GotoTimecodeError.OutOfRange;
            return false;
        }

        target = parsed.RoundToFrame(rate, MidpointRounding.AwayFromZero);
        return true;
    }

    private async Task PlayPauseAsync()
    {
        try
        {
            // It can take until after this to find out that FFmpeg is missing.
            _wantsToPlay = !_player.IsPlaying.Value;
            if (_player.Stream.State.Value == OtherProjectStreamState.NeedsFFmpeg)
            {
                ShowNotice();
                // It may have been installed without Beutl.
                if (FFmpeg is { } installer && await installer.FindInstalledAsync() is null || _isDisposed) return;
            }

            await _player.PlayPauseAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not play or pause a project of another computer.");
        }
    }

    // ---- the frames

    private void OnPictureShown(Bitmap picture)
    {
        // Of several that come before the window gets to them, it shows the last one.
        if (Interlocked.Exchange(ref _arrived, Ref<Bitmap>.Create(picture)) is { } skipped) skipped.Dispose();
        else Dispatcher.UIThread.Post(ShowFrame);
    }

    private void ShowFrame()
    {
        Ref<Bitmap>? frame = Interlocked.Exchange(ref _arrived, null);
        if (_isDisposed) frame?.Dispose();
        if (_isDisposed || frame is null) return;

        Ref<Bitmap>? before = Frame.Value;
        Frame.Value = frame;
        before?.Dispose();
    }

    // ---- the connection

    private void OnStreamChanged(OtherProjectStreamState state)
    {
        if (state == OtherProjectStreamState.Connecting) _patience.Start();
        else _patience.Stop();
        if (state == OtherProjectStreamState.Connected) _hasFailedThere = false;
        // Another try after a failure says so at once.
        ShowNotice(isPatient: Notice.Value is null);
    }

    private void OnStillConnecting()
    {
        _patience.Stop();
        ShowNotice(isPatient: false);
    }

    private void ShowNotice(bool isPatient = true) => Notice.Value = _player.Stream.State.Value switch
    {
        OtherProjectStreamState.Connecting when !isPatient => new OtherProjectNotice(string.Format(SyncStrings.Stream_Connecting, _computerName), Icon.ArrowSync),
        // Nobody needs it to look at the project.
        OtherProjectStreamState.NeedsFFmpeg when _wantsToPlay && FFmpeg is { } installer => new OtherProjectNotice(
            SyncStrings.Stream_NeedsFFmpeg, Icon.Warning, ActionText: installer.IsRunning ? ExportStrings.Installing : ExportStrings.Install,
            Action: () => InstallFFmpeg(installer)),
        OtherProjectStreamState.NeedsFFmpeg when _wantsToPlay => new OtherProjectNotice(SyncStrings.Stream_NeedsFFmpeg, Icon.Warning),
        OtherProjectStreamState.NeedsFFmpegThere when _installThere is not null => new OtherProjectNotice(
            string.Format(_hasFailedThere ? ExportStrings.Computer_FFmpegNotInstalled : ExportStrings.Computer_NoFFmpeg, _computerName), Icon.Warning,
            ActionText: _isInstallingThere ? ExportStrings.Installing : _hasFailedThere ? ExportStrings.Retry : ExportStrings.Install, Action: InstallThere),
        OtherProjectStreamState.Failed or OtherProjectStreamState.FailedThere or OtherProjectStreamState.NeedsFFmpegThere => new OtherProjectNotice(
            string.Format(SyncStrings.Stream_Failed, _computerName), Icon.Warning, ActionText: ExportStrings.Retry, Action: _player.Stream.Connect),
        _ => null,
    };

    private async void InstallFFmpeg(RuntimeComponentInstaller installer)
    {
        if (installer.IsRunning) return;

        try
        {
            Task installing = installer.InstallAsync(reinstall: false, CancellationToken.None);
            ShowNotice();
            await installing;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FFmpeg could not be installed to play a project of another computer.");
        }

        if (!_isDisposed) ShowNotice();
    }

    private async void InstallThere()
    {
        if (_isInstallingThere) return;

        (_isInstallingThere, _hasFailedThere) = (true, false);
        ShowNotice();
        try
        {
            _hasFailedThere = !await _installThere!();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Another computer could not be asked to install FFmpeg.");
            _hasFailedThere = true;
        }

        _isInstallingThere = false;
        if (_isDisposed || _player.Stream.State.Value != OtherProjectStreamState.NeedsFFmpegThere) return;

        if (_hasFailedThere) ShowNotice();
        else _player.Stream.Connect();
    }

    // Whoever has asked for it.
    private void OnComponentChanged(RuntimeComponentInstaller installer) => WhenFFmpegIsMissing(installer, () => ShowNotice());

    private void OnComponentInstalled(RuntimeComponentInstaller installer) => WhenFFmpegIsMissing(installer, _player.Stream.Connect);

    private void WhenFFmpegIsMissing(RuntimeComponentInstaller installer, Action action)
    {
        if (installer.Component.Id != ComputerExportServices.FFmpegId) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_isDisposed && _player.Stream.State.Value == OtherProjectStreamState.NeedsFFmpeg) action();
        });
    }

    // Before the session.
    public async ValueTask DisposeAsync()
    {
        if (_isDisposed) return;

        _isDisposed = true;
        _patience.Stop();
        _editor.Sought -= Seek;
        if (_components is not null)
        {
            _components.StatusChanged -= OnComponentChanged;
            _components.Installed -= OnComponentInstalled;
        }

        await _player.DisposeAsync();
        _player.Stream.PictureShown -= OnPictureShown;
        Interlocked.Exchange(ref _arrived, null)?.Dispose();
        Ref<Bitmap>? frame = Frame.Value;
        Frame.Value = null;
        frame?.Dispose();
        _disposables.Dispose();
    }
}
