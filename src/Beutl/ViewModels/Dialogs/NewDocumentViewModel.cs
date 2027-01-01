using Avalonia;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.Dialogs;

// The new project and new scene dialogs ask for the same name, folder and format.
public abstract class NewDocumentViewModel
{
    private static readonly IReadOnlyList<int> s_sampleRates = [44100, 48000, 96000];
    private static readonly ILogger s_logger = Log.CreateLogger<NewDocumentViewModel>();
    private readonly Func<string, bool> _directoryExists;
    // What the disk answered about the name and location it was last asked about; null until it answers about the
    // current ones. It is asked apart, as it can take long on a network drive.
    private readonly ReactivePropertySlim<FolderAnswer?> _answer = new();
    private CancellationTokenSource? _check;
    // The base of the proposed name while the first free one is still looked for; null once one was found, or once the
    // user changed the name.
    private string? _firstNameBase;
    private bool _proposingName;
    private bool _creating;
    // While the folder is tried, which a cancel ends.
    private CancellationTokenSource? _trying;
    private (string Location, string Name, string Text)? _failure;

    private protected NewDocumentViewModel(
        string initialLocation, string baseName, Func<string, bool>? directoryExists = null)
    {
        _directoryExists = directoryExists ?? Directory.Exists;
        _firstNameBase = baseName;
        Location.Value = initialLocation;
        Name.Value = baseName + 1;

        Name.SetValidateNotifyError(ValidateName);
        Location.SetValidateNotifyError(ValidateLocation);
        Size.SetValidateNotifyError(NewDocumentValidation.ValidateSize);
        FrameRate.SetValidateNotifyError(FrameRateText.Validate);
        SampleRate.SetValidateNotifyError(NewDocumentValidation.ValidatePositive);

        // The size editor takes the width and the height apart, while CanCreate reads Size. Each follows the other; the
        // second update of a change sets the value it already has.
        Width.CombineLatest(Height, (width, height) => new PixelSize(width, height))
            .Subscribe(size => Size.Value = size);
        Size.Subscribe(size =>
        {
            Width.Value = size.Width;
            Height.Value = size.Height;
        });

        SizeError = Size.Select(NewDocumentValidation.ValidateSize)
            .ToReadOnlyReactivePropertySlim();
        AspectRatio = Width.CombineLatest(Height, AspectRatioText.Format)
            .ToReadOnlyReactivePropertySlim(string.Empty);
        Destination = Location.CombineLatest(Name, (location, name) => string.Format(
                Strings.CreateNewProject_Destination,
                Path.Combine(location ?? string.Empty, name ?? string.Empty) + Path.DirectorySeparatorChar))
            .ToReadOnlyReactivePropertySlim(string.Empty);

        CanCreate = Name.CombineLatest(Location, Size, FrameRate, SampleRate, HasUnreadableText, _answer,
                (name, location, size, framerate, samplerate, unreadable, answer) =>
                    answer is { Exists: false } && answer.IsAbout(name, location)
                    && !unreadable
                    && NewDocumentValidation.ValidateSize(size) is null
                    && FrameRateText.Parse(framerate) is { Numerator: > 0, Denominator: > 0 }
                    && samplerate > 0)
            .CombineLatest(IsCreating, (can, creating) => can && !creating)
            .ToReadOnlyReactivePropertySlim();
        Create = new AsyncReactiveCommand(CanCreate);

        Name.Skip(1).Subscribe(_ => OnNameChanged());
        Location.Skip(1).Subscribe(_ => Check());
        Check();
    }

    public ReactiveProperty<PixelSize> Size { get; } = new(new PixelSize(1920, 1080));

    /// <summary>Gets the width the size editor shows, which <see cref="Size"/> follows.</summary>
    public ReactiveProperty<int> Width { get; } = new(1920);

    /// <summary>Gets the height the size editor shows, which <see cref="Size"/> follows.</summary>
    public ReactiveProperty<int> Height { get; } = new(1080);

    /// <summary>
    /// Gets what is wrong with the size, or null. The size editor shows only a text that is no number as an error.
    /// </summary>
    public ReadOnlyReactivePropertySlim<string?> SizeError { get; }

    /// <summary>Gets the shape of the frame, such as 16:9.</summary>
    public ReadOnlyReactivePropertySlim<string> AspectRatio { get; }

    // A rate from FrameRates or another, such as 12 or 30000/1001.
    public ReactiveProperty<string> FrameRate { get; } = new("30");

    public IReadOnlyList<string> FrameRates => FrameRateText.Presets;

    public ReactiveProperty<int> SampleRate { get; } = new(44100);

    public IReadOnlyList<int> SampleRates => s_sampleRates;

    // Whether the size or the sample rate shows a text that is no number, and so not the value it has here. The fields set it.
    internal ReactivePropertySlim<bool> HasUnreadableText { get; } = new();

    public ReactiveProperty<SpeakerLayout> ChannelLayout { get; } = new(SpeakerLayout.Stereo);

    public ReactiveProperty<string> Name { get; } = new();

    public ReactiveProperty<string> Location { get; } = new();

    /// <summary>Gets the folder the document is created in, as the dialog shows it under the location.</summary>
    public ReadOnlyReactivePropertySlim<string> Destination { get; }

    public ReadOnlyReactivePropertySlim<bool> CanCreate { get; }

    public AsyncReactiveCommand Create { get; }

    /// <summary>Gets whether the document is being created for so long that the dialog says so.</summary>
    public ReactivePropertySlim<bool> IsCreating { get; } = new();

    // Finds out whether the folder can be made, and throws where it cannot.
    internal Action<string> TryFolder { get; init; } = NewDocumentValidation.TryFolder;

    // How long it takes before the dialog says so.
    internal TimeSpan QuietTime { get; init; } = TimeSpan.FromSeconds(0.3);

    // Completes once the running check has been applied, for a test to wait for.
    internal Task Checking { get; private set; } = Task.CompletedTask;

    // Raised after the first free name has replaced the proposed one, with the one it replaced.
    internal event Action<string>? ProposedNameReplaced;

    // Creates the document, unless it cannot be or the dialog is doing so already. Enter reaches a dialog with its button
    // disabled too, and once more while it closes. The files are written on the UI thread, so a network drive that does not
    // answer is found out before, apart from it. Nothing is created after a cancel, or where the location says what is wrong.
    internal async Task<bool> TryCreateAsync()
    {
        if (_creating || !CanCreate.Value)
            return false;

        _creating = true;
        (string location, string name) = (Location.Value, Name.Value);
        string folder = Path.Combine(location, name);
        _failure = null;
        Location.ForceValidate();
        using var trying = new CancellationTokenSource();
        _trying = trying;
        try
        {
            Task answer = NewDocumentValidation.AskDiskAsync(() => { TryFolder(folder); return true; }, trying.Token);
            if (await Task.WhenAny(answer, Task.Delay(QuietTime, trying.Token)) != answer && !trying.IsCancellationRequested)
                IsCreating.Value = true;
            // Yields even when the answer is already there, as a dialog that is still handling the click does not close.
            await answer.ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.ContinueOnCapturedContext);
            // It can have been canceled after the disk had answered.
            trying.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (trying.IsCancellationRequested)
        {
            return StopCreating();
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Failed to create a folder in {Location}.", location);
            _failure = (location, name, NewDocumentValidation.DescribeFolderFailure(ex, folder));
            StopCreating();
            Location.ForceValidate();
            return false;
        }

        StopCreating();
        // They can have been changed while it was not yet said that they are in use.
        if (!CanCreate.Value || Location.Value != location || Name.Value != name)
            return false;

        _creating = true;
        Create.Execute();
        return true;

        bool StopCreating()
        {
            _trying = null;
            return _creating = IsCreating.Value = false;
        }
    }

    // Whether a document was being created, which then goes back to what was filled in.
    internal bool CancelCreation()
    {
        if (_trying is not { } trying)
            return false;

        trying.Cancel();
        return true;
    }

    public void SwapSize()
    {
        (Width.Value, Height.Value) = (Height.Value, Width.Value);
    }

    // The name itself, then whether the disk has found a folder that has it already.
    private string? ValidateName(string name)
        => NewDocumentValidation.ValidateName(name)
           ?? (_answer.Value is { Exists: true } answer && answer.IsAbout(name, Location.Value)
               ? MessageStrings.AlreadyExists
               : null);

    // What was wrong with it when the document was last created there.
    private string? ValidateLocation(string location)
        => _failure is { } failure && failure.Location == location && failure.Name == Name.Value ? failure.Text : null;

    private void OnNameChanged()
    {
        // The name the dialog proposes has its answer already.
        if (_proposingName)
            return;

        // The name is the user's from now on, even once it reads as the proposed one again.
        _firstNameBase = null;
        Check();
    }

    // Asks about the current name and location, or, while the first name is still looked for, for the first free one
    // there. The answer to an earlier question is then dropped.
    private void Check()
    {
        _check?.Cancel();
        _answer.Value = null;
        Name.ForceValidate();
        Location.ForceValidate();

        // A binding can leave either null, and there is then no folder to ask about.
        if (Name.Value is not { } name || Location.Value is not { } location)
        {
            Checking = Task.CompletedTask;
            return;
        }

        _check = new CancellationTokenSource();
        Checking = CheckAsync(name, location, _firstNameBase, _check.Token);
    }

    private async Task CheckAsync(
        string name, string location, string? firstNameBase, CancellationToken cancellationToken)
    {
        FolderAnswer answer;
        try
        {
            // Yields even when the answer is already there, so it never arrives in the middle of a change.
            answer = await NewDocumentValidation.AskDiskAsync(
                    () => firstNameBase is null
                        ? new FolderAnswer(name, location, _directoryExists(Path.Combine(location, name)))
                        : new FolderAnswer(
                            NewDocumentValidation.UniqueName(
                                location, firstNameBase, _directoryExists, cancellationToken),
                            location, Exists: false),
                    cancellationToken)
                .ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // Directory.Exists answers false when it cannot tell, and creating then says why it fails.
            s_logger.LogWarning(ex, "Failed to look for a folder in {Location}.", location);
            answer = new FolderAnswer(name, location, Exists: false);
        }

        // A later change overtook the question.
        if (cancellationToken.IsCancellationRequested)
            return;

        if (firstNameBase is not null)
        {
            Propose(answer);
        }
        else
        {
            _answer.Value = answer;
            Name.ForceValidate();
        }
    }

    // The first free name replaces the proposed one. The disk has just said no folder has it, so it is not asked again.
    private void Propose(FolderAnswer answer)
    {
        string replaced = Name.Value;
        _firstNameBase = null;
        _answer.Value = answer;
        _proposingName = true;
        try
        {
            Name.Value = answer.Name;
        }
        finally
        {
            _proposingName = false;
        }

        if (replaced != answer.Name)
            ProposedNameReplaced?.Invoke(replaced);
    }

    private sealed record FolderAnswer(string Name, string Location, bool Exists)
    {
        public bool IsAbout(string? name, string? location) => Name == name && Location == location;
    }
}
